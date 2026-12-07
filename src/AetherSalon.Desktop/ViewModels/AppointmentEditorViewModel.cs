using System.Collections.ObjectModel;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

public sealed partial class AppointmentLineViewModel : ObservableObject
{
    private readonly AppointmentEditorViewModel _owner;

    public AppointmentLineViewModel(AppointmentEditorViewModel owner) => _owner = owner;

    public IReadOnlyList<Service> Services => _owner.ServiceChoices;
    public IReadOnlyList<Staff> Staff => _owner.StaffChoices;

    [ObservableProperty] private Service? _service;
    [ObservableProperty] private Staff? _staffMember;
    [ObservableProperty] private decimal _price;
    [ObservableProperty] private int _duration = 30;
    /// <summary>Explicit start (kept for existing bookings, e.g. a service placed during processing time).</summary>
    public DateTime? Start { get; set; }

    public string ProcessingNote => Service is { ProcessingMinutes: > 0 } s ? $"includes {s.ProcessingMinutes} min processing — stylist free" : "";

    partial void OnServiceChanged(Service? value)
    {
        if (value is null) return;
        ApplyDefaults();
        OnPropertyChanged(nameof(ProcessingNote));
        _owner.LineChanged();
    }

    partial void OnStaffMemberChanged(Staff? value)
    {
        ApplyDefaults();
        _owner.LineChanged();
    }

    partial void OnPriceChanged(decimal value) => _owner.LineChanged();
    partial void OnDurationChanged(int value) => _owner.LineChanged();

    private void ApplyDefaults()
    {
        if (Service is null) return;
        var ov = StaffMember?.ServiceOverrides.FirstOrDefault(o => o.ServiceId == Service.Id);
        Price = ov?.Price ?? Service.Price;
        Duration = ov?.DurationMinutes ?? Service.DurationMinutes;
    }

    [RelayCommand] private void Remove() => _owner.RemoveLine(this);
}

/// <summary>Book / edit an appointment: client, multiple services and stylists, deposit, repeat, live conflict check.</summary>
public sealed partial class AppointmentEditorViewModel : ServiceDialogViewModel
{
    private readonly AppointmentService _appointments;
    private readonly CatalogService _catalog;
    private CancellationTokenSource? _conflictCts;
    private bool _initializing;
    private DateTime _originalStart;

    public AppointmentEditorViewModel(UiContext ui, AppointmentService appointments, CatalogService catalog, ClientPickerViewModel picker) : base(ui)
    {
        _appointments = appointments;
        _catalog = catalog;
        Client = picker;
        Client.SelectionChanged += (_, _) => OnClientChanged();
    }

    public override double DialogWidth => 860;

    public ClientPickerViewModel Client { get; }
    public List<Service> ServiceChoices { get; private set; } = new();
    public List<Staff> StaffChoices { get; private set; } = new();
    public ObservableCollection<AppointmentLineViewModel> Lines { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<DateTime> TimeChoices { get; } = new();
    public IReadOnlyList<AppointmentSource> Sources { get; } = Enum.GetValues<AppointmentSource>();
    public IReadOnlyList<PaymentMethod> DepositMethods { get; } = new[] { PaymentMethod.Card, PaymentMethod.Cash, PaymentMethod.MobileWallet, PaymentMethod.BankTransfer };

    [ObservableProperty] private Guid? _appointmentId;
    [ObservableProperty] private AppointmentStatus _status = AppointmentStatus.Booked;
    [ObservableProperty] private DateTime _date = DateTime.Today;
    [ObservableProperty] private DateTime? _time;
    [ObservableProperty] private string _guestName = "";
    [ObservableProperty] private string _guestPhone = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private AppointmentSource _source = AppointmentSource.Phone;
    [ObservableProperty] private decimal _depositAmount;
    [ObservableProperty] private decimal _depositPaid;
    [ObservableProperty] private PaymentMethod _depositMethod = PaymentMethod.Card;
    [ObservableProperty] private int _repeatEveryWeeks;
    [ObservableProperty] private int _repeatOccurrences = 6;
    [ObservableProperty] private bool _sendConfirmation = true;
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private Guid? _ticketId;
    [ObservableProperty] private string _cancellationReason = "";

    public bool IsNew => AppointmentId is null;
    public bool CanDelete => !IsNew && TicketId is null && Ui.Session.Has(Permissions.For(Permissions.Modules.Calendar, Permissions.Actions.Delete));
    public bool CanCheckout => !IsNew && Status is not (AppointmentStatus.Cancelled or AppointmentStatus.NoShow) && Ui.Session.Has(Permissions.For(Permissions.Modules.Checkout, Permissions.Actions.View));
    public decimal Total => Lines.Sum(l => l.Price);
    public int TotalMinutes => Lines.Sum(l => l.Duration);
    public string Summary => $"{Formatting.Duration(TotalMinutes)} · {Formatting.Money(Total)}" + (Time is { } t ? $" · ends {t.AddMinutes(TotalMinutes):h:mm tt}" : "");
    public IReadOnlyList<AppointmentStatus> NextStatuses => IsNew ? Array.Empty<AppointmentStatus>() : AppointmentService.NextStatuses(Status);
    public bool HasWarnings => Warnings.Count > 0;
    public int[] RepeatChoices { get; } = { 0, 1, 2, 3, 4, 5, 6, 8, 10, 12 };

    /// <summary>Set when the user chose "Checkout" — the calendar opens the till after the dialog closes.</summary>
    public Guid? CheckoutAppointmentId { get; private set; }

    public async Task<bool> InitializeAsync(Guid? id, DateTime? start, Guid? staffId)
    {
        _initializing = true;
        try
        {
            ServiceChoices = (await _catalog.GetServicesAsync()).OrderBy(s => s.Category?.SortOrder).ThenBy(s => s.SortOrder).ThenBy(s => s.Name).ToList();
            StaffChoices = await _appointments.GetBookableStaffAsync();

            if (id is { } existingId)
            {
                var a = await _appointments.GetAsync(existingId);
                if (a is null) { Ui.Toasts.Warning("That appointment no longer exists."); return false; }
                AppointmentId = a.Id;
                Title = a.ClientDisplayName;
                Status = a.Status;
                Date = a.Start.Date;
                _originalStart = a.Start;
                BuildTimes();
                Time = TimeChoices.FirstOrDefault(t => t == a.Start) is var match && match != default ? match : AddTime(a.Start);
                GuestName = a.GuestName;
                GuestPhone = a.GuestPhone;
                Notes = a.Notes;
                Source = a.Source;
                DepositAmount = a.DepositAmount;
                DepositPaid = a.DepositPaid;
                DepositMethod = a.DepositMethod ?? PaymentMethod.Card;
                TicketId = a.TicketId;
                CancellationReason = a.CancellationReason;
                IsLocked = a.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow;
                SendConfirmation = false;
                if (a.Client is not null) Client.SetClient(a.Client);
                foreach (var item in a.Items.OrderBy(i => i.SortOrder))
                {
                    var line = new AppointmentLineViewModel(this) { Start = item.Start };
                    line.Service = ServiceChoices.FirstOrDefault(s => s.Id == item.ServiceId) ?? item.Service;
                    line.StaffMember = StaffChoices.FirstOrDefault(s => s.Id == item.StaffId) ?? item.Staff;
                    line.Price = item.Price;
                    line.Duration = item.DurationMinutes;
                    Lines.Add(line);
                }
            }
            else
            {
                Title = "New appointment";
                var when = start ?? DateTime.Now;
                Date = when.Date;
                _originalStart = when;
                BuildTimes();
                Time = TimeChoices.FirstOrDefault(t => t >= when) is var first && first != default ? first : TimeChoices.LastOrDefault();
                var line = new AppointmentLineViewModel(this);
                line.StaffMember = StaffChoices.FirstOrDefault(s => s.Id == staffId) ?? StaffChoices.FirstOrDefault();
                Lines.Add(line);
            }
        }
        finally
        {
            _initializing = false;
        }
        NotifyTotals();
        return true;
    }

    private void BuildTimes()
    {
        var selected = Time;
        TimeChoices.Clear();
        var step = Math.Max(5, Ui.Settings.Current.CalendarSlotMinutes);
        for (var m = 6 * 60; m <= 22 * 60; m += step) TimeChoices.Add(Date.Date.AddMinutes(m));
        if (selected is { } s) Time = AddTime(Date.Date + s.TimeOfDay);
    }

    private DateTime AddTime(DateTime t)
    {
        if (!TimeChoices.Contains(t))
        {
            var idx = TimeChoices.TakeWhile(x => x < t).Count();
            TimeChoices.Insert(idx, t);
        }
        return t;
    }

    partial void OnDateChanged(DateTime value)
    {
        if (_initializing) return;
        BuildTimes();
        QueueConflictCheck();
    }

    partial void OnTimeChanged(DateTime? value)
    {
        NotifyTotals();
        if (!_initializing) QueueConflictCheck();
    }

    private void OnClientChanged()
    {
        if (_initializing || Client.Selected is not { } c) return;
        // Pre-select the client's favourite stylist on a fresh booking.
        if (IsNew && c.PreferredStaffId is { } pref && Lines.Count == 1 && Lines[0].Service is null)
            Lines[0].StaffMember = StaffChoices.FirstOrDefault(s => s.Id == pref) ?? Lines[0].StaffMember;
        QueueConflictCheck();
    }

    internal void LineChanged()
    {
        if (_initializing) return;
        NotifyTotals();
        QueueConflictCheck();
    }

    internal void RemoveLine(AppointmentLineViewModel line)
    {
        Lines.Remove(line);
        LineChanged();
    }

    private void NotifyTotals()
    {
        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(TotalMinutes));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanCheckout));
        OnPropertyChanged(nameof(NextStatuses));
    }

    [RelayCommand]
    private void AddLine()
    {
        var line = new AppointmentLineViewModel(this) { StaffMember = Lines.LastOrDefault()?.StaffMember ?? StaffChoices.FirstOrDefault() };
        Lines.Add(line);
    }

    private AppointmentDraft BuildDraft(bool overrideWarnings)
    {
        var start = Time ?? Date.Date.AddHours(9);
        var delta = start - _originalStart;
        return new AppointmentDraft
        {
            Id = AppointmentId,
            ClientId = Client.Selected?.Id,
            GuestName = Client.Selected is null ? GuestName.Trim() : "",
            GuestPhone = Client.Selected is null ? GuestPhone.Trim() : "",
            Start = start,
            Source = Source,
            Status = Status,
            Notes = Notes.Trim(),
            DepositAmount = DepositAmount,
            DepositPaid = DepositPaid,
            DepositMethod = DepositPaid > 0 ? DepositMethod : null,
            RepeatEveryWeeks = IsNew ? RepeatEveryWeeks : 0,
            RepeatOccurrences = RepeatOccurrences,
            OverrideWarnings = overrideWarnings,
            SendConfirmation = SendConfirmation,
            Items = Lines.Where(l => l.Service is not null && l.StaffMember is not null).Select(l => new AppointmentItemDraft
            {
                ServiceId = l.Service!.Id,
                StaffId = l.StaffMember!.Id,
                Price = l.Price,
                DurationMinutes = l.Duration,
                Start = l.Start?.Add(delta)
            }).ToList()
        };
    }

    private void QueueConflictCheck()
    {
        _conflictCts?.Cancel();
        var cts = _conflictCts = new CancellationTokenSource();
        _ = CheckConflictsAsync(cts.Token);
    }

    private async Task CheckConflictsAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
            var draft = BuildDraft(false);
            if (draft.Items.Count == 0) { Warnings.Clear(); OnPropertyChanged(nameof(HasWarnings)); return; }
            var conflicts = await _appointments.PreviewConflictsAsync(draft, ct);
            if (ct.IsCancellationRequested) return;
            Warnings.Clear();
            foreach (var c in conflicts.Select(c => c.Message).Distinct()) Warnings.Add(c);
            OnPropertyChanged(nameof(HasWarnings));
        }
        catch (OperationCanceledException) { }
        catch { /* preview is advisory only */ }
    }

    [RelayCommand]
    private async Task FindNextFree()
    {
        var first = Lines.FirstOrDefault(l => l.Service is not null);
        if (first?.Service is null) { Ui.Toasts.Info("Pick a service first."); return; }
        await RunAsync(async () =>
        {
            var from = Date.Date == DateTime.Today ? DateTime.Now : Date.Date;
            AvailableSlot? slot = null;
            for (var i = 0; i < 14 && slot is null; i++)
                slot = await _appointments.FindEarliestAsync(first.Service.Id, i == 0 ? from : from.Date.AddDays(i), first.StaffMember?.Id);
            if (slot is null) { Ui.Toasts.Warning("No free slot in the next two weeks."); return; }
            Date = slot.Start.Date;
            BuildTimes();
            Time = AddTime(slot.Start);
            first.StaffMember = StaffChoices.FirstOrDefault(s => s.Id == slot.StaffId) ?? first.StaffMember;
            Ui.Toasts.Success($"Next free: {slot.Start:ddd d MMM, h:mm tt} with {slot.StaffName}");
        });
    }

    [RelayCommand]
    private async Task Save()
    {
        if (Lines.All(l => l.Service is null)) { Ui.Toasts.Warning("Add at least one service."); return; }
        if (Client.Selected is null && string.IsNullOrWhiteSpace(GuestName)) { Ui.Toasts.Warning("Choose a client or enter a guest name."); return; }

        await RunAsync(async () =>
        {
            var result = await _appointments.SaveAsync(BuildDraft(false));
            if (!result.Saved && result.Warnings.Count > 0)
            {
                var msg = string.Join("\n", result.Warnings.Select(w => "• " + w.Message).Distinct());
                if (!await Ui.Dialogs.ConfirmAsync("Possible clash", msg + "\n\nBook anyway?", "Book anyway")) return;
                result = await _appointments.SaveAsync(BuildDraft(true));
                if (!result.Saved) { Ui.Toasts.Warning("Double-booking is turned off for this salon."); return; }
            }
            if (!result.Saved) return;
            var who = result.Appointment?.ClientDisplayName ?? "Client";
            Ui.Toasts.Success(result.CreatedOccurrences > 1
                ? $"{who} booked — {result.CreatedOccurrences} repeating visits created"
                : IsNew ? $"{who} booked for {result.Appointment!.Start:ddd h:mm tt}" : "Appointment updated");
            Close(true);
        });
    }

    [RelayCommand]
    private async Task SetStatus(AppointmentStatus status)
    {
        if (AppointmentId is not { } id) return;
        string? reason = null;
        if (status == AppointmentStatus.Cancelled)
        {
            reason = await Ui.Dialogs.PromptAsync("Cancel appointment", "Reason for cancelling?", "", "e.g. Client unwell");
            if (reason is null) return;
        }
        await RunAsync(async () =>
        {
            var a = await _appointments.SetStatusAsync(id, status, reason);
            Status = a.Status;
            IsLocked = a.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow;
            NotifyTotals();
            Ui.Toasts.Success($"Marked {Converters.HumanizeConverter.Humanize(status.ToString()).ToLowerInvariant()}");
            if (status is AppointmentStatus.Cancelled or AppointmentStatus.NoShow) Close(true);
        });
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (AppointmentId is not { } id) return;
        if (!await Ui.Dialogs.ConfirmAsync("Delete appointment", "Delete this appointment permanently? Use Cancel instead to keep history.", "Delete", danger: true)) return;
        if (await RunAsync(() => _appointments.DeleteAsync(id))) Close(true);
    }

    [RelayCommand]
    private void Checkout()
    {
        CheckoutAppointmentId = AppointmentId;
        Close(true);
    }
}
