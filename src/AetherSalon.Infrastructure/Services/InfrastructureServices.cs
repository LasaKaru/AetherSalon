using System.Net.Http.Json;
using AetherSalon.Application.Abstractions;
using AetherSalon.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Infrastructure.Services;

public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _root;

    public LocalFileStorage(string? root = null)
    {
        // Configuration turns a JSON null ("Media": { "Root": null }) into "", so treat blank as "use the default".
        _root = !string.IsNullOrWhiteSpace(root) ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherSalon", "media");
        Directory.CreateDirectory(_root);
    }

    public async Task<string> SaveAsync(string sourcePath, string folder, CancellationToken ct = default)
    {
        var relative = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..28] + Path.GetExtension(sourcePath).ToLowerInvariant());
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await using var src = File.OpenRead(sourcePath);
        await using var dst = File.Create(full);
        await src.CopyToAsync(dst, ct);
        return relative.Replace('\\', '/');
    }

    public string GetFullPath(string storedPath) =>
        Path.IsPathRooted(storedPath) ? storedPath : Path.Combine(_root, storedPath.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>Default sender: writes messages to the log so the app works out of the box without a provider.</summary>
public sealed class LoggingMessageSender : IMessageSender
{
    private readonly ILogger<LoggingMessageSender> _log;
    public LoggingMessageSender(ILogger<LoggingMessageSender> log, MessageChannel channel = MessageChannel.Sms)
    {
        _log = log;
        Channel = channel;
    }

    public MessageChannel Channel { get; }

    public Task<(bool Ok, string? Error)> SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        _log.LogInformation("[{Channel}] → {To}: {Body}", Channel, to, body);
        return Task.FromResult<(bool, string?)>((true, null));
    }
}

public sealed class MessagingOptions
{
    /// <summary>
    /// Optional webhook gateway (e.g. a small Azure Function / n8n flow in front of Twilio,
    /// WhatsApp Cloud API or SendGrid). Receives JSON {channel,to,subject,body}.
    /// </summary>
    public string WebhookUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
}

public sealed class WebhookMessageSender : IMessageSender
{
    private readonly HttpClient _http;
    private readonly MessagingOptions _options;

    public WebhookMessageSender(HttpClient http, MessagingOptions options, MessageChannel channel)
    {
        _http = http;
        _options = options;
        Channel = channel;
    }

    public MessageChannel Channel { get; }

    public async Task<(bool Ok, string? Error)> SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _options.WebhookUrl)
        {
            Content = JsonContent.Create(new { channel = Channel.ToString(), to, subject, body })
        };
        if (!string.IsNullOrEmpty(_options.ApiKey)) req.Headers.Add("X-Api-Key", _options.ApiKey);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode ? (true, null) : (false, $"Gateway returned {(int)resp.StatusCode}");
    }
}
