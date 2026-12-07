using System.Collections.ObjectModel;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Shared-till sign in: tap your name, then your 4–8 digit PIN (or Windows Hello).</summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly IBiometricAuthenticator _biometric;
    private readonly ISettingsService _settings;

    public LoginViewModel(AuthService auth, IBiometricAuthenticator biometric, ISettingsService settings)
    {
        _auth = auth;
        _biometric = biometric;
        _settings = settings;
    }

    public event EventHandler? SignedIn;

    public ObservableCollection<LoginTile> Tiles { get; } = new();
    public string BusinessName => _settings.Current.BusinessName;
    public string Tagline => _settings.Current.Tagline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private LoginTile? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Dots))]
    private string _pin = "";

    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _biometricAvailable;
    [ObservableProperty] private int _shakeCounter;
    [ObservableProperty] private DateTime _now = DateTime.Now;

    public bool HasSelection => Selected is not null;
    public string Dots => new string('●', Pin.Length) + new string('○', Math.Max(0, 4 - Pin.Length));

    public async Task LoadAsync()
    {
        Selected = null;
        Pin = "";
        Error = "";
        Now = DateTime.Now;
        OnPropertyChanged(nameof(BusinessName));
        OnPropertyChanged(nameof(Tagline));
        Tiles.Clear();
        foreach (var t in await _auth.GetLoginTilesAsync()) Tiles.Add(t);
        BiometricAvailable = await _biometric.IsAvailableAsync();
    }

    [RelayCommand]
    private void Select(LoginTile? tile)
    {
        Selected = tile;
        Pin = "";
        Error = "";
    }

    [RelayCommand]
    private void Back() => Select(null);

    [RelayCommand]
    private void Digit(string d)
    {
        if (IsBusy || Pin.Length >= 8) return;
        Error = "";
        Pin += d;
    }

    [RelayCommand]
    private void Backspace()
    {
        if (Pin.Length > 0) Pin = Pin[..^1];
    }

    [RelayCommand]
    private void Clear() => Pin = "";

    [RelayCommand]
    private Task Submit() => TrySignInAsync();

    private async Task TrySignInAsync()
    {
        if (Selected is null || Pin.Length < 4) return;
        IsBusy = true;
        try
        {
            var result = await _auth.LoginWithPinAsync(Selected.StaffId, Pin);
            if (result.Success) { SignedIn?.Invoke(this, EventArgs.Empty); return; }
            Error = result.Error ?? "Sign in failed.";
            Pin = "";
            ShakeCounter++;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task Biometric()
    {
        if (Selected is null) return;
        IsBusy = true;
        try
        {
            var result = await _auth.LoginWithBiometricAsync(Selected.StaffId);
            if (result.Success) SignedIn?.Invoke(this, EventArgs.Empty);
            else { Error = result.Error ?? ""; ShakeCounter++; }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
