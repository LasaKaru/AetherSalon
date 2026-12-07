using System.Net.Http.Json;
using System.Text.Json;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Infrastructure.Sync;

public sealed record SyncChange(string EntityType, Guid EntityId, SyncOperation Operation, string PayloadJson, long Version, DateTime ChangedAtUtc, string Origin);

public sealed record SyncPullResponse(IReadOnlyList<SyncChange> Changes, string Cursor);

/// <summary>Transport to head office. Swap for gRPC/SignalR/etc. without touching the rest.</summary>
public interface ISyncTransport
{
    Task PushAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct);
    Task<SyncPullResponse> PullAsync(string? cursor, CancellationToken ct);
}

public sealed class HttpSyncTransport : ISyncTransport
{
    private readonly HttpClient _http;
    private readonly ISettingsService _settings;

    public HttpSyncTransport(HttpClient http, ISettingsService settings)
    {
        _http = http;
        _settings = settings;
    }

    private Uri Endpoint(string path) => new(new Uri(_settings.Current.SyncEndpoint.TrimEnd('/') + "/"), path);

    public async Task PushAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(Endpoint("sync/push"), changes, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<SyncPullResponse> PullAsync(string? cursor, CancellationToken ct) =>
        await _http.GetFromJsonAsync<SyncPullResponse>(Endpoint($"sync/pull?cursor={Uri.EscapeDataString(cursor ?? "")}&origin={Uri.EscapeDataString(Environment.MachineName)}"), ct)
        ?? new SyncPullResponse(Array.Empty<SyncChange>(), cursor ?? "");
}

public enum SyncState { Disabled, Idle, Syncing, Offline, Error }

public interface ISyncStatus
{
    SyncState State { get; }
    DateTime? LastSyncUtc { get; }
    int PendingChanges { get; }
    string? LastError { get; }
    event EventHandler? Changed;
    Task SyncNowAsync(CancellationToken ct = default);
}

/// <summary>
/// Offline-first replication. The local database is always the source of truth for the till; the
/// outbox is pushed when the network is available and remote changes are merged last-writer-wins
/// on (Version, UpdatedAtUtc). The salon keeps trading through any outage.
/// </summary>
public sealed class SyncService : BackgroundService, ISyncStatus
{
    private const int BatchSize = 200;
    private readonly AppDbContextFactory _factory;
    private readonly ISyncTransport _transport;
    private readonly ISettingsService _settings;
    private readonly ILogger<SyncService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SyncService(AppDbContextFactory factory, ISyncTransport transport, ISettingsService settings, ILogger<SyncService> log)
    {
        _factory = factory;
        _transport = transport;
        _settings = settings;
        _log = log;
    }

    public SyncState State { get; private set; } = SyncState.Disabled;
    public DateTime? LastSyncUtc { get; private set; }
    public int PendingChanges { get; private set; }
    public string? LastError { get; private set; }
    public event EventHandler? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SyncNowAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Sync cycle failed"); }

            var delay = Math.Clamp(_settings.Current.SyncIntervalSeconds, 15, 3600);
            try { await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        await using (var db = _factory.CreateConcrete())
            PendingChanges = await db.SyncOutbox.CountAsync(o => o.SentAtUtc == null, ct);

        if (!_settings.Current.SyncEnabled || string.IsNullOrWhiteSpace(_settings.Current.SyncEndpoint))
        {
            Set(SyncState.Disabled);
            return;
        }

        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            Set(SyncState.Syncing);
            await PushAsync(ct);
            await PullAsync(ct);
            LastSyncUtc = DateTime.UtcNow;
            LastError = null;
            Set(SyncState.Idle);
        }
        catch (HttpRequestException ex)
        {
            LastError = ex.Message;
            Set(SyncState.Offline);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            Set(SyncState.Error);
            _log.LogError(ex, "Sync failed");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PushAsync(CancellationToken ct)
    {
        while (true)
        {
            await using var db = _factory.CreateConcrete();
            var batch = await db.SyncOutbox.Where(o => o.SentAtUtc == null).OrderBy(o => o.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) break;
            var changes = batch.Select(o => new SyncChange(o.EntityType, o.EntityId, o.Operation, o.PayloadJson, o.EntityVersion, o.CreatedAtUtc, Environment.MachineName)).ToList();
            try
            {
                await _transport.PushAsync(changes, ct);
                foreach (var o in batch) o.SentAtUtc = DateTime.UtcNow;
            }
            catch
            {
                foreach (var o in batch) o.Attempts++;
                db.JournalChanges = false;
                await db.SaveChangesAsync(ct);
                throw;
            }
            db.JournalChanges = false;
            await db.SaveChangesAsync(ct);
            PendingChanges = Math.Max(0, PendingChanges - batch.Count);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task PullAsync(CancellationToken ct)
    {
        string? cursor;
        await using (var db = _factory.CreateConcrete())
            cursor = (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "__SyncCursor", ct))?.Value;

        var response = await _transport.PullAsync(cursor, ct);
        if (response.Changes.Count > 0)
        {
            await using var db = _factory.CreateConcrete();
            db.JournalChanges = false;
            await ApplyChangesAsync(db, response.Changes, ct);
        }

        await using (var db = _factory.CreateConcrete())
        {
            db.JournalChanges = false;
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == "__SyncCursor", ct);
            if (row is null) db.Settings.Add(new AppSetting { Key = "__SyncCursor", Value = response.Cursor });
            else row.Value = response.Cursor;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Last-writer-wins merge of remote changes. Public for testing.</summary>
    public static async Task<int> ApplyChangesAsync(AppDbContext db, IEnumerable<SyncChange> changes, CancellationToken ct)
    {
        var applied = 0;
        var entityTypes = db.Model.GetEntityTypes().Where(t => typeof(Entity).IsAssignableFrom(t.ClrType))
            .ToDictionary(t => t.ClrType.Name, t => t);

        foreach (var change in changes.Where(c => c.Origin != Environment.MachineName))
        {
            if (!entityTypes.TryGetValue(change.EntityType, out var et)) continue;
            var existing = (Entity?)await db.FindAsync(et.ClrType, new object[] { change.EntityId }, ct);

            if (change.Operation == SyncOperation.Delete)
            {
                if (existing is not null) { existing.IsDeleted = true; applied++; }
                continue;
            }

            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(change.PayloadJson) ?? new();
            if (existing is not null && (existing.Version > change.Version ||
                existing.Version == change.Version && existing.UpdatedAtUtc >= change.ChangedAtUtc))
                continue; // local copy is newer

            var target = existing ?? (Entity)Activator.CreateInstance(et.ClrType)!;
            var entry = db.Entry(target);
            foreach (var prop in et.GetProperties())
            {
                if (!values.TryGetValue(prop.Name, out var json)) continue;
                var providerType = prop.GetValueConverter()?.ProviderClrType ?? prop.ClrType;
                var raw = json.ValueKind == JsonValueKind.Null ? null : json.Deserialize(providerType);
                var value = prop.GetValueConverter() is { } conv && raw is not null ? conv.ConvertFromProvider(raw) : raw;
                entry.Property(prop.Name).CurrentValue = value;
            }
            if (existing is null) db.Add(target);
            applied++;
        }
        await db.SaveChangesAsync(ct);
        return applied;
    }

    private void Set(SyncState state)
    {
        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
