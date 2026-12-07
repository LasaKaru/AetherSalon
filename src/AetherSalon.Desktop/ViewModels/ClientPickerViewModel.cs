using System.Collections.ObjectModel;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Reusable "find or create client" control used by booking, walk-ins and checkout.</summary>
public sealed partial class ClientPickerViewModel : ObservableObject
{
    private readonly ClientService _clients;
    private readonly UiContext _ui;
    private CancellationTokenSource? _debounce;

    public ClientPickerViewModel(ClientService clients, UiContext ui)
    {
        _clients = clients;
        _ui = ui;
    }

    public event EventHandler? SelectionChanged;

    public ObservableCollection<Client> Results { get; } = new();

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private bool _isCreating;
    [ObservableProperty] private string _newFirstName = "";
    [ObservableProperty] private string _newLastName = "";
    [ObservableProperty] private string _newPhone = "";
    [ObservableProperty] private string _newEmail = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClient), nameof(Alert))]
    private Client? _selected;

    public bool HasClient => Selected is not null;
    public bool ShowResults => !HasClient && !IsCreating && Results.Count > 0;
    public string Alert => Selected is null ? "" : string.Join(" · ", new[] { Selected.Allergies, Selected.Notes }.Where(s => !string.IsNullOrWhiteSpace(s)));

    partial void OnQueryChanged(string value)
    {
        _debounce?.Cancel();
        var cts = _debounce = new CancellationTokenSource();
        _ = SearchSoonAsync(value, cts.Token);
    }

    private async Task SearchSoonAsync(string q, CancellationToken ct)
    {
        try
        {
            await Task.Delay(180, ct);
            var list = string.IsNullOrWhiteSpace(q) ? new List<Client>() : await _clients.SearchAsync(q, 8, ct);
            if (ct.IsCancellationRequested) return;
            Results.Clear();
            foreach (var c in list) Results.Add(c);
            OnPropertyChanged(nameof(ShowResults));
        }
        catch (OperationCanceledException) { }
    }

    public void SetClient(Client? client)
    {
        Selected = client;
        IsCreating = false;
        Results.Clear();
        OnPropertyChanged(nameof(ShowResults));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand] private void Pick(Client? c) => SetClient(c);

    [RelayCommand]
    private void Clear()
    {
        Query = "";
        SetClient(null);
    }

    [RelayCommand]
    private void StartCreate()
    {
        var parts = Query.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var digits = Query.Count(char.IsDigit) >= 6;
        NewFirstName = digits ? "" : parts.ElementAtOrDefault(0) ?? "";
        NewLastName = digits ? "" : parts.ElementAtOrDefault(1) ?? "";
        NewPhone = digits ? Query.Trim() : "";
        NewEmail = "";
        IsCreating = true;
        OnPropertyChanged(nameof(ShowResults));
    }

    [RelayCommand]
    private void CancelCreate()
    {
        IsCreating = false;
        OnPropertyChanged(nameof(ShowResults));
    }

    [RelayCommand]
    private async Task Create()
    {
        try
        {
            var c = await _clients.SaveAsync(new Client { FirstName = NewFirstName.Trim(), LastName = NewLastName.Trim(), Phone = NewPhone.Trim(), Email = NewEmail.Trim() });
            _ui.Toasts.Success($"{c.FullName} added to clients");
            SetClient(c);
        }
        catch (AetherSalon.Application.Abstractions.BusinessRuleException ex)
        {
            _ui.Toasts.Warning(ex.Message);
        }
    }
}
