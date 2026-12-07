using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>A client in the left-hand list, with the segment worked out once.</summary>
public sealed record ClientListItem(Client Client, string Segment)
{
    public string LastVisitText => Client.LastVisit is { } d ? "Last visit " + Formatting.Relative(DateTime.Now - d) + " ago" : "No visits yet";
}

/// <summary>A photo with its thumbnail decoded off the file so the file is never locked.</summary>
public sealed class PhotoItem
{
    public PhotoItem(ClientPhoto photo, string fullPath)
    {
        Photo = photo;
        FullPath = fullPath;
        Image = Load(fullPath, 360);
    }

    public ClientPhoto Photo { get; }
    public string FullPath { get; }
    public ImageSource? Image { get; }
    public string KindText => Photo.Kind.ToString();
    public bool IsMissing => Image is null;

    public static ImageSource? Load(string path, int width)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = width;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}

/// <summary>Client CRM: searchable list on the left, full profile with history, colour cards, photos, notes and wallet on the right.</summary>
public sealed partial class ClientsViewModel : PageViewModel
{
    private readonly ClientService _clients;
    private readonly IFileStorage _files;
    private readonly DispatcherTimer _debounce;
    private Guid? _pendingOpen;

    public ClientsViewModel(UiContext ui, ClientService clients, IFileStorage files) : base(ui)
    {
        _clients = clients;
        _files = files;
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await SearchAsync(); };
    }

    public override string Title => "Clients";
    public override string Subtitle => $"{Results.Count} shown";

    public IReadOnlyList<string> Segments { get; } = new[] { "All", "VIP", "Active", "At risk", "Lapsed", "New" };
    public IReadOnlyList<string> Tabs { get; } = new[] { "Overview", "History", "Colour", "Photos", "Notes", "Wallet" };

    public ObservableCollection<ClientListItem> Results { get; } = new();
    private List<ClientListItem> _all = new();

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _segment = "All";
    [ObservableProperty] private ClientListItem? _selected;
    [ObservableProperty] private ClientProfile? _profile;
    [ObservableProperty] private bool _isLoadingProfile;
    [ObservableProperty] private string _tab = "Overview";
    [ObservableProperty] private string _newNote = "";
    [ObservableProperty] private bool _newNoteIsAlert;

    public ObservableCollection<PhotoItem> Photos { get; } = new();

    public bool HasProfile => Profile is not null;
    public Client? Client => Profile?.Client;
    public string ProfileAlerts => Profile is null ? "" : string.Join("  ·  ",
        new[] { Profile.Client.Allergies.Length > 0 ? "Allergies: " + Profile.Client.Allergies : "" }
            .Concat(Profile.Notes.Where(n => n.IsAlert).Select(n => n.Text)).Where(s => s.Length > 0));
    public bool HasAlerts => ProfileAlerts.Length > 0;
    public IEnumerable<string> TagList => (Client?.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public string AverageGapText => Profile?.AverageDaysBetweenVisits is { } d ? $"every {d} days" : "—";
    public string FavouritesText => Profile is null || Profile.FavouriteServices.Count == 0 ? "—" : string.Join(", ", Profile.FavouriteServices.Select(f => $"{f.Name} ×{f.Count}"));
    public string MembershipText => Profile?.Membership is { } m ? $"{m.Plan?.Name} · renews {m.NextBillingDate:d MMM}" + (m.CreditsRemaining > 0 ? $" · {m.CreditsRemaining} credits" : "") : "No membership";
    public string HouseholdText => Profile is null || Profile.Household.Count == 0 ? "Not linked" : string.Join(", ", Profile.Household.Select(h => h.FullName));

    public bool CanEdit => Can(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Edit));
    public bool CanCreate => Can(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Create));
    public bool CanDelete => Can(Permissions.For(Permissions.Modules.Clients, Permissions.Actions.Delete));
    public bool CanAdjustLoyalty => Can(Permissions.For(Permissions.Modules.Marketing, Permissions.Actions.Edit));

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is Guid id) _pendingOpen = id;
        await base.OnNavigatedToAsync(parameter);
    }

    protected override async Task LoadAsync()
    {
        await SearchAsync();
        if (_pendingOpen is { } id)
        {
            _pendingOpen = null;
            var match = Results.FirstOrDefault(r => r.Client.Id == id);
            if (match is null)
            {
                Query = "";
                await OpenProfileAsync(id);
            }
            else Selected = match;
        }
        else if (Selected is null && Results.Count > 0) Selected = Results[0];
    }

    partial void OnQueryChanged(string value) { _debounce.Stop(); _debounce.Start(); }
    partial void OnSegmentChanged(string value) => ApplySegment();
    partial void OnSelectedChanged(ClientListItem? value)
    {
        if (value is not null) _ = OpenProfileAsync(value.Client.Id);
    }

    private async Task SearchAsync()
    {
        var list = await _clients.SearchAsync(Query, 300);
        var today = DateTime.Today;
        _all = list.Select(c => new ClientListItem(c, ClientService.Segment(c, today))).ToList();
        _searched = true;
        ApplySegment();
    }

    private void ApplySegment()
    {
        var keep = Selected?.Client.Id;
        Results.Clear();
        foreach (var r in _all.Where(r => Segment == "All" || r.Segment == Segment)) Results.Add(r);
        if (keep is { } k && Results.FirstOrDefault(r => r.Client.Id == k) is { } again && !ReferenceEquals(again, Selected))
        {
            _selected = again;
            OnPropertyChanged(nameof(Selected));
        }
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(ShowEmpty));
    }

    public bool ShowEmpty => _searched && Results.Count == 0;
    private bool _searched;

    private async Task OpenProfileAsync(Guid id)
    {
        IsLoadingProfile = true;
        try
        {
            var p = await _clients.GetProfileAsync(id);
            Profile = p;
            Photos.Clear();
            if (p is not null)
                foreach (var ph in p.Photos) Photos.Add(new PhotoItem(ph, _files.GetFullPath(ph.FilePath)));
        }
        catch (Exception ex) { Ui.Toasts.Error("Couldn't open the profile: " + ex.Message); }
        finally { IsLoadingProfile = false; }
    }

    partial void OnProfileChanged(ClientProfile? value)
    {
        foreach (var n in new[] { nameof(HasProfile), nameof(Client), nameof(ProfileAlerts), nameof(HasAlerts), nameof(TagList), nameof(AverageGapText),
                     nameof(FavouritesText), nameof(MembershipText), nameof(HouseholdText) })
            OnPropertyChanged(n);
    }

    private Task ReloadProfileAsync() => Client is { } c ? OpenProfileAsync(c.Id) : Task.CompletedTask;

    // ───────────── Commands ─────────────

    [RelayCommand]
    private async Task NewClient()
    {
        var editor = new ClientEditorViewModel(Ui, _clients, new Client());
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor) && editor.Saved is { } saved)
        {
            Query = "";
            await SearchAsync();
            Selected = Results.FirstOrDefault(r => r.Client.Id == saved.Id);
            if (Selected is null) await OpenProfileAsync(saved.Id);
        }
    }

    [RelayCommand]
    private async Task EditClient()
    {
        if (Client is null) return;
        var editor = new ClientEditorViewModel(Ui, _clients, Client);
        await editor.InitializeAsync();
        if (await Ui.Dialogs.ShowAsync(editor))
        {
            await SearchAsync();
            await ReloadProfileAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteClient()
    {
        if (Client is not { } c) return;
        if (!await Ui.Dialogs.ConfirmAsync("Archive client", $"Archive {c.FullName}? Their history stays in reports but they'll no longer appear in searches.", "Archive", danger: true)) return;
        await RunAsync(async () =>
        {
            await _clients.DeleteAsync(c.Id);
            Profile = null;
            Selected = null;
            await SearchAsync();
        }, "Client archived");
    }

    [RelayCommand] private Task Book() => Client is { } c ? Ui.Navigator.NavigateAsync<CalendarViewModel>(c) : Task.CompletedTask;
    [RelayCommand] private Task Sell() => Client is { } c ? Ui.Navigator.NavigateAsync<CheckoutViewModel>(new CheckoutRequest(null, null, c.Id)) : Task.CompletedTask;
    [RelayCommand] private Task OpenAppointment(Appointment? a) => a is null ? Task.CompletedTask : Ui.Navigator.NavigateAsync<CalendarViewModel>(a.Id);

    [RelayCommand]
    private Task OpenVisit(VisitHistoryRow? row) => row switch
    {
        { TicketId: { } t } => Ui.Navigator.NavigateAsync<CheckoutViewModel>(new CheckoutRequest(null, t, null)),
        { AppointmentId: { } a } => Ui.Navigator.NavigateAsync<CalendarViewModel>(a),
        _ => Task.CompletedTask
    };

    [RelayCommand]
    private async Task AddNote()
    {
        if (Client is null || string.IsNullOrWhiteSpace(NewNote)) return;
        await RunAsync(async () =>
        {
            await _clients.AddNoteAsync(Client.Id, NewNote, NewNoteIsAlert);
            NewNote = "";
            NewNoteIsAlert = false;
            await ReloadProfileAsync();
        }, "Note added");
    }

    [RelayCommand]
    private async Task AddFormula() => await EditFormulaAsync(null);

    [RelayCommand]
    private async Task CopyFormula(ColorFormula? source)
    {
        if (source is null) return;
        var copy = new ColorFormula
        {
            Title = source.Title, Developer = source.Developer, ProcessingMinutes = source.ProcessingMinutes, Technique = source.Technique,
            Components = source.Components.Select(c => new ColorFormulaComponent { Shade = c.Shade, Amount = c.Amount, Unit = c.Unit, ProductId = c.ProductId }).ToList()
        };
        await EditFormulaAsync(copy);
    }

    [RelayCommand] private Task EditFormula(ColorFormula? f) => f is null ? Task.CompletedTask : EditFormulaAsync(f);

    private async Task EditFormulaAsync(ColorFormula? formula)
    {
        if (Client is null) return;
        var editor = new FormulaEditorViewModel(Ui, _clients, Client.Id, formula);
        if (await Ui.Dialogs.ShowAsync(editor)) await ReloadProfileAsync();
    }

    [RelayCommand]
    private async Task AddPhoto(string? kind)
    {
        if (Client is null) return;
        var dlg = new OpenFileDialog { Title = "Choose photos", Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.heic;*.webp|All files|*.*", Multiselect = true };
        if (dlg.ShowDialog() != true) return;
        var photoKind = Enum.TryParse<PhotoKind>(kind, out var k) ? k : PhotoKind.After;
        var caption = await Ui.Dialogs.PromptAsync("Caption", "Optional caption for the photo(s).", "", "e.g. Balayage, toned 9V") ?? "";
        await RunAsync(async () =>
        {
            Guid? pair = null;
            foreach (var file in dlg.FileNames)
            {
                var saved = await _clients.AddPhotoAsync(Client.Id, file, photoKind, caption, pair);
                // Two files picked as Before → second becomes the paired After.
                if (photoKind == PhotoKind.Before && dlg.FileNames.Length == 2) { pair = saved.Id; photoKind = PhotoKind.After; }
            }
            await ReloadProfileAsync();
        }, dlg.FileNames.Length == 1 ? "Photo added" : $"{dlg.FileNames.Length} photos added");
    }

    [RelayCommand]
    private async Task DeletePhoto(PhotoItem? item)
    {
        if (item is null) return;
        if (!await Ui.Dialogs.ConfirmAsync("Remove photo", "Remove this photo from the client's gallery?", "Remove", danger: true)) return;
        await RunAsync(async () => { await _clients.DeletePhotoAsync(item.Photo.Id); await ReloadProfileAsync(); });
    }

    [RelayCommand] private void ViewPhoto(PhotoItem? item) { if (item is not null && !item.IsMissing) Formatting.OpenExternal(item.FullPath); }

    [RelayCommand]
    private async Task LinkHousehold()
    {
        if (Client is null) return;
        var picker = Ui.Get<ClientPickerViewModel>();
        var dialog = new PickClientDialogViewModel(picker, "Link household", $"Pick a family member to link with {Client.FirstName}. They'll be easy to book together.");
        if (!await Ui.Dialogs.ShowAsync(dialog) || picker.Selected is not { } other) return;
        if (other.Id == Client.Id) { Ui.Toasts.Warning("Pick someone else."); return; }
        await RunAsync(async () => { await _clients.LinkHouseholdAsync(Client.Id, other.Id); await ReloadProfileAsync(); }, "Household linked");
    }

    [RelayCommand]
    private async Task AdjustPoints()
    {
        if (Client is null) return;
        var text = await Ui.Dialogs.PromptAsync("Adjust loyalty points", $"{Client.FirstName} has {Client.LoyaltyPoints} points. Enter points to add (or a negative number to remove).", "", "e.g. 100 or -50");
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!int.TryParse(text.Trim(), out var pts) || pts == 0) { Ui.Toasts.Warning("Enter a whole number of points."); return; }
        var reason = await Ui.Dialogs.PromptAsync("Reason", "Why are you adjusting the balance?", "", "e.g. Birthday bonus") ?? "";
        await RunAsync(async () => { await _clients.AdjustLoyaltyAsync(Client.Id, pts, reason); await ReloadProfileAsync(); await SearchAsync(); }, "Points updated");
    }
}

/// <summary>Create / edit a client's details.</summary>
public sealed partial class ClientEditorViewModel : ServiceDialogViewModel
{
    private readonly ClientService _clients;
    private readonly Client _source;

    public ClientEditorViewModel(UiContext ui, ClientService clients, Client source) : base(ui)
    {
        _clients = clients;
        _source = source;
        IsNew = source.FirstName.Length == 0 && source.VisitCount == 0 && source.LastVisit is null;
        Title = IsNew ? "New client" : "Edit " + source.FullName;
        FirstName = source.FirstName; LastName = source.LastName; Phone = source.Phone; Email = source.Email;
        Birthday = source.Birthday; Gender = source.Gender; Allergies = source.Allergies; Preferences = source.Preferences;
        Notes = source.Notes; Tags = source.Tags; ReferralSource = source.ReferralSource; MarketingOptIn = source.MarketingOptIn;
        Channel = source.PreferredChannel;
    }

    public override double DialogWidth => 680;
    public bool IsNew { get; }
    public Client? Saved { get; private set; }
    public List<Staff> StaffOptions { get; private set; } = new();
    public Array Genders { get; } = Enum.GetValues(typeof(Gender));
    public Array Channels { get; } = Enum.GetValues(typeof(MessageChannel));
    public IReadOnlyList<string> ReferralChoices { get; } = new[] { "", "Walk-in", "Instagram", "Google", "Friend referral", "Facebook", "TikTok", "Returning", "Other" };

    [ObservableProperty] private string _firstName = "";
    [ObservableProperty] private string _lastName = "";
    [ObservableProperty] private string _phone = "";
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private DateTime? _birthday;
    [ObservableProperty] private Gender _gender;
    [ObservableProperty] private Staff? _preferredStaff;
    [ObservableProperty] private string _allergies = "";
    [ObservableProperty] private string _preferences = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _tags = "";
    [ObservableProperty] private string _referralSource = "";
    [ObservableProperty] private bool _marketingOptIn = true;
    [ObservableProperty] private MessageChannel _channel = MessageChannel.WhatsApp;

    public async Task InitializeAsync()
    {
        var staff = await Ui.Get<StaffService>().ListAsync();
        StaffOptions = staff.Where(s => s.IsBookable).ToList();
        StaffOptions.Insert(0, new Staff { Id = Guid.Empty, DisplayName = "No preference" });
        OnPropertyChanged(nameof(StaffOptions));
        PreferredStaff = StaffOptions.FirstOrDefault(s => s.Id == _source.PreferredStaffId) ?? StaffOptions[0];
    }

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(FirstName)) { Ui.Toasts.Warning("First name is required."); return; }
        var c = new Client
        {
            Id = _source.Id, FirstName = FirstName.Trim(), LastName = LastName.Trim(), Phone = Phone.Trim(), Email = Email.Trim(),
            Birthday = Birthday, Gender = Gender, PreferredStaffId = PreferredStaff?.Id is { } id && id != Guid.Empty ? id : null,
            Allergies = Allergies.Trim(), Preferences = Preferences.Trim(), Notes = Notes.Trim(), Tags = Tags.Trim(),
            ReferralSource = ReferralSource ?? "", MarketingOptIn = MarketingOptIn, PreferredChannel = Channel,
            HouseholdId = _source.HouseholdId, PhotoPath = _source.PhotoPath
        };
        await RunAsync(async () =>
        {
            Saved = await _clients.SaveAsync(c);
            Ui.Toasts.Success(IsNew ? $"{c.FullName} added" : "Client updated");
            Close(true);
        });
    }
}

/// <summary>Editable row in the colour formula editor.</summary>
public sealed partial class FormulaComponentRow : ObservableObject
{
    [ObservableProperty] private string _shade = "";
    [ObservableProperty] private decimal _amount;
    [ObservableProperty] private string _unit = "g";
}

/// <summary>Technical colour card editor.</summary>
public sealed partial class FormulaEditorViewModel : ServiceDialogViewModel
{
    private readonly ClientService _clients;
    private readonly Guid _clientId;
    private readonly ColorFormula? _existing;

    public FormulaEditorViewModel(UiContext ui, ClientService clients, Guid clientId, ColorFormula? existing) : base(ui)
    {
        _clients = clients;
        _clientId = clientId;
        _existing = existing is { ClientId: var cid } && cid == clientId ? existing : null;
        Title = _existing is null ? "New colour formula" : "Edit colour formula";
        var src = existing ?? new ColorFormula();
        FormulaTitle = src.Title; Developer = src.Developer; ProcessingMinutes = src.ProcessingMinutes;
        Technique = src.Technique; Result = src.Result; Date = _existing?.Date ?? DateTime.Today;
        foreach (var c in src.Components) Components.Add(new FormulaComponentRow { Shade = c.Shade, Amount = c.Amount, Unit = c.Unit });
        if (Components.Count == 0) Components.Add(new FormulaComponentRow());
    }

    public override double DialogWidth => 640;
    public IReadOnlyList<string> Units { get; } = new[] { "g", "ml", "oz", "parts" };
    public IReadOnlyList<string> Developers { get; } = new[] { "", "10 vol (3%)", "20 vol (6%)", "30 vol (9%)", "40 vol (12%)", "Activator" };
    public ObservableCollection<FormulaComponentRow> Components { get; } = new();

    [ObservableProperty] private string _formulaTitle = "Colour";
    [ObservableProperty] private string _developer = "";
    [ObservableProperty] private int _processingMinutes;
    [ObservableProperty] private string _technique = "";
    [ObservableProperty] private string _result = "";
    [ObservableProperty] private DateTime _date = DateTime.Today;

    [RelayCommand] private void AddComponent() => Components.Add(new FormulaComponentRow());
    [RelayCommand] private void RemoveComponent(FormulaComponentRow? row) { if (row is not null) Components.Remove(row); }

    [RelayCommand]
    private async Task Save()
    {
        var parts = Components.Where(c => !string.IsNullOrWhiteSpace(c.Shade)).ToList();
        if (parts.Count == 0) { Ui.Toasts.Warning("Add at least one shade."); return; }
        var f = new ColorFormula
        {
            Id = _existing?.Id ?? Guid.NewGuid(), ClientId = _clientId, Title = string.IsNullOrWhiteSpace(FormulaTitle) ? "Colour" : FormulaTitle.Trim(),
            Developer = Developer ?? "", ProcessingMinutes = ProcessingMinutes, Technique = Technique.Trim(), Result = Result.Trim(), Date = Date,
            StaffId = _existing?.StaffId, StaffName = _existing?.StaffName ?? "",
            Components = parts.Select(p => new ColorFormulaComponent { Shade = p.Shade.Trim(), Amount = p.Amount, Unit = p.Unit }).ToList()
        };
        await RunAsync(async () =>
        {
            await _clients.SaveFormulaAsync(f);
            Ui.Toasts.Success("Formula saved");
            Close(true);
        });
    }
}

/// <summary>Small dialog wrapping the client picker (household linking, gift card recipients…).</summary>
public sealed partial class PickClientDialogViewModel : DialogViewModel
{
    public PickClientDialogViewModel(ClientPickerViewModel picker, string title, string message)
    {
        Picker = picker;
        Title = title;
        Message = message;
        Picker.SelectionChanged += (_, _) => OnPropertyChanged(nameof(CanConfirm));
    }

    public ClientPickerViewModel Picker { get; }
    public string Message { get; }
    public bool CanConfirm => Picker.Selected is not null;

    [RelayCommand] private void Confirm() { if (Picker.Selected is not null) Close(true); }
}
