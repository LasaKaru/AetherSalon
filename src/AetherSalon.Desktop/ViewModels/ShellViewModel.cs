using System.Collections.ObjectModel;
using System.Windows.Threading;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Security;
using AetherSalon.Infrastructure.Sync;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace AetherSalon.Desktop.ViewModels;

public sealed partial class NavItem : ObservableObject
{
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public required Type PageType { get; init; }
    public required string Permission { get; init; }
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private int _badge;
}

/// <summary>Application frame: navigation rail filtered by role, top bar, dialogs, toasts and the lock screen.</summary>
public sealed partial class ShellViewModel : ObservableObject, INavigator
{
    private readonly IServiceProvider _sp;
    private readonly ISessionContext _session;
    private readonly ISettingsService _settings;
    private readonly ISyncStatus _sync;
    private readonly AuthService _auth;
    private readonly Dictionary<Type, PageViewModel> _pages = new();
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private DateTime _lastActivity = DateTime.Now;

    private static readonly (string Title, string Icon, Type Page, string Permission)[] AllNav =
    {
        ("Home", "", typeof(DashboardViewModel), Permissions.For(Permissions.Modules.Dashboard, Permissions.Actions.View)),
        ("Calendar", "", typeof(CalendarViewModel), Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.View)),
        ("Checkout", "", typeof(CheckoutViewModel), Permissions.For(Permissions.Modules.Checkout, Permissions.Actions.View)),
        ("Clients", "", typeof(ClientsViewModel), Permissions.For(Permissions.Modules.Clients, Permissions.Actions.View)),
        ("Staff", "", typeof(StaffViewModel), Permissions.For(Permissions.Modules.Staff, Permissions.Actions.View)),
        ("Services", "", typeof(ServicesViewModel), Permissions.For(Permissions.Modules.Services, Permissions.Actions.View)),
        ("Inventory", "", typeof(InventoryViewModel), Permissions.For(Permissions.Modules.Inventory, Permissions.Actions.View)),
        ("Purchasing", "", typeof(PurchasingViewModel), Permissions.For(Permissions.Modules.Purchasing, Permissions.Actions.View)),
        ("Marketing", "", typeof(MarketingViewModel), Permissions.For(Permissions.Modules.Marketing, Permissions.Actions.View)),
        ("Reports", "", typeof(ReportsViewModel), Permissions.For(Permissions.Modules.Reports, Permissions.Actions.View)),
        ("Cash up", "", typeof(CashUpViewModel), Permissions.For(Permissions.Modules.CashUp, Permissions.Actions.View)),
        ("Settings", "", typeof(SettingsViewModel), Permissions.For(Permissions.Modules.Settings, Permissions.Actions.View)),
    };

    public ShellViewModel(IServiceProvider sp, ISessionContext session, ISettingsService settings, ISyncStatus sync, AuthService auth,
        ToastService toasts, DialogService dialogs, ThemeService theme, LoginViewModel login)
    {
        _sp = sp;
        _session = session;
        _settings = settings;
        _sync = sync;
        _auth = auth;
        Toasts = toasts;
        Dialogs = dialogs;
        Theme = theme;
        Login = login;
        Login.SignedIn += async (_, _) => await OnSignedInAsync();

        theme.Changed += (_, _) => { OnPropertyChanged(nameof(UiScale)); OnPropertyChanged(nameof(IsDark)); };
        settings.Changed += (_, s) => App.Current.Dispatcher.Invoke(() => { BusinessName = s.BusinessName; Formatting.Settings = s; });
        sync.Changed += (_, _) => App.Current.Dispatcher.BeginInvoke(UpdateSync);
        _clockTimer.Tick += (_, _) => Now = DateTime.Now;
        _clockTimer.Start();
        _idleTimer.Tick += (_, _) => CheckIdle();
        BusinessName = settings.Current.BusinessName;
        UpdateSync();
    }

    public ToastService Toasts { get; }
    public DialogService Dialogs { get; }
    public ThemeService Theme { get; }
    public LoginViewModel Login { get; }
    public ObservableCollection<NavItem> NavItems { get; } = new();

    public double UiScale => Theme.UiScale;
    public bool IsDark => Theme.IsDark;

    [ObservableProperty] private bool _isLocked = true;
    [ObservableProperty] private PageViewModel? _currentPage;
    [ObservableProperty] private DateTime _now = DateTime.Now;
    [ObservableProperty] private string _businessName = "";
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _userRole = "";
    [ObservableProperty] private string _userInitials = "";
    [ObservableProperty] private string _userColor = "#8B6FD6";
    [ObservableProperty] private string _syncText = "Offline mode";
    [ObservableProperty] private string _syncGlyph = "";
    [ObservableProperty] private string _syncBrush = "App.TextMuted";

    /// <summary>Auto-lock after this many minutes without input (0 = never). Shared tills lock quickly.</summary>
    public int AutoLockMinutes { get; set; } = 10;

    public async Task StartAsync() => await Login.LoadAsync();

    private async Task OnSignedInAsync()
    {
        _pages.Clear();
        NavItems.Clear();
        foreach (var (title, icon, page, perm) in AllNav)
            if (_session.Has(perm)) NavItems.Add(new NavItem { Title = title, Icon = icon, PageType = page, Permission = perm });

        var s = _session.CurrentStaff!;
        UserName = s.FullName;
        UserRole = _session.CurrentRole?.Name ?? "";
        UserInitials = s.Initials;
        UserColor = s.Color;
        IsLocked = false;
        _lastActivity = DateTime.Now;
        _idleTimer.Start();
        Toasts.Success($"Welcome back, {s.FirstName}");

        var home = NavItems.FirstOrDefault(n => n.PageType == typeof(DashboardViewModel)) ?? NavItems.FirstOrDefault();
        if (home is not null) await NavigateAsync(home.PageType);
    }

    public void RegisterActivity() => _lastActivity = DateTime.Now;

    private void CheckIdle()
    {
        if (IsLocked || AutoLockMinutes <= 0 || Dialogs.Current is not null) return;
        if (CurrentPage is CheckoutViewModel { HasLines: true }) return; // never lock mid-sale
        if ((DateTime.Now - _lastActivity).TotalMinutes >= AutoLockMinutes) Lock();
    }

    public async Task NavigateAsync(Type pageType, object? parameter = null)
    {
        var item = NavItems.FirstOrDefault(n => n.PageType == pageType);
        if (item is null) { Toasts.Warning("You don't have access to that area."); return; }

        if (!_pages.TryGetValue(pageType, out var page))
        {
            page = (PageViewModel)_sp.GetRequiredService(pageType);
            _pages[pageType] = page;
        }
        foreach (var n in NavItems) n.IsActive = n == item;
        if (CurrentPage is not null && CurrentPage != page) CurrentPage.OnNavigatedFrom();
        CurrentPage = page;
        await page.OnNavigatedToAsync(parameter);
    }

    [RelayCommand]
    private Task Navigate(NavItem? item) => item is null ? Task.CompletedTask : NavigateAsync(item.PageType);

    [RelayCommand]
    private void Lock()
    {
        Dialogs.CloseAll();
        _auth.Logout();
        _idleTimer.Stop();
        IsLocked = true;
        CurrentPage?.OnNavigatedFrom();
        CurrentPage = null;
        _pages.Clear();
        _ = Login.LoadAsync();
    }

    [RelayCommand]
    private async Task ToggleTheme()
    {
        var s = _settings.Current;
        s.Theme = Theme.IsDark ? "Light" : "Dark";
        Theme.Apply(s);
        await _settings.SaveAsync(s);
    }

    [RelayCommand]
    private async Task SyncNow()
    {
        if (_sync.State == SyncState.Disabled) { Toasts.Info("Cloud sync is off. Everything is saved on this device. Enable it in Settings → Sync."); return; }
        await _sync.SyncNowAsync();
    }

    private void UpdateSync()
    {
        (SyncText, SyncGlyph, SyncBrush) = _sync.State switch
        {
            SyncState.Idle => ($"Synced{(_sync.LastSyncUtc is { } t ? " " + t.ToLocalTime().ToString("h:mm tt") : "")}", "", "App.Success"),
            SyncState.Syncing => ("Syncing…", "", "Brand"),
            SyncState.Offline => ($"Offline · {_sync.PendingChanges} pending", "", "App.Warning"),
            SyncState.Error => ("Sync error", "", "App.Danger"),
            _ => ("Local mode", "", "App.TextMuted")
        };
    }
}
