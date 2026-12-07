using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Walk-in flow: seat now with whoever is free soonest, or add to the live waitlist with an ETA.</summary>
public sealed partial class WalkInViewModel : ServiceDialogViewModel
{
    private readonly AppointmentService _appointments;
    private readonly CatalogService _catalog;
    private readonly WaitlistService _waitlist;
    private CancellationTokenSource? _cts;

    public WalkInViewModel(UiContext ui, AppointmentService appointments, CatalogService catalog, WaitlistService waitlist, ClientPickerViewModel picker) : base(ui)
    {
        _appointments = appointments;
        _catalog = catalog;
        _waitlist = waitlist;
        Client = picker;
        Title = "Walk-in";
        Client.SelectionChanged += (_, _) => RefreshEstimate();
    }

    public override double DialogWidth => 620;
    public ClientPickerViewModel Client { get; }
    public List<Service> Services { get; private set; } = new();
    public List<Staff> StaffOptions { get; private set; } = new();

    [ObservableProperty] private Service? _service;
    [ObservableProperty] private Staff? _staffMember;
    [ObservableProperty] private string _guestName = "";
    [ObservableProperty] private string _guestPhone = "";
    [ObservableProperty] private string _estimate = "";
    [ObservableProperty] private bool _canSeatNow;

    public async Task InitializeAsync()
    {
        Services = (await _catalog.GetServicesAsync()).Where(s => !s.IsAddOn).OrderBy(s => s.Name).ToList();
        StaffOptions = await _appointments.GetBookableStaffAsync();
        StaffOptions.Insert(0, new Staff { Id = Guid.Empty, DisplayName = "Anyone available" });
        OnPropertyChanged(nameof(Services));
        OnPropertyChanged(nameof(StaffOptions));
        StaffMember = StaffOptions[0];
    }

    partial void OnServiceChanged(Service? value) => RefreshEstimate();
    partial void OnStaffMemberChanged(Staff? value) => RefreshEstimate();

    private void RefreshEstimate()
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _ = EstimateAsync(cts.Token);
    }

    private async Task EstimateAsync(CancellationToken ct)
    {
        if (Service is null) { Estimate = "Choose a service to see the wait."; return; }
        try
        {
            var staffId = StaffMember?.Id is { } id && id != Guid.Empty ? id : (Guid?)null;
            var slot = await _appointments.FindEarliestAsync(Service.Id, DateTime.Now, staffId, ct);
            if (ct.IsCancellationRequested) return;
            if (slot is null) { Estimate = "Fully booked for today — add them to the waitlist."; CanSeatNow = false; return; }
            var wait = slot.Start - DateTime.Now;
            Estimate = wait.TotalMinutes <= 5 ? $"{slot.StaffName} can start right now." : $"{slot.StaffName} is free at {slot.Start:h:mm tt} (about {Formatting.Relative(wait)}).";
            CanSeatNow = true;
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task SeatNow()
    {
        if (Service is null) { Ui.Toasts.Warning("Choose a service."); return; }
        var staffId = StaffMember?.Id is { } id && id != Guid.Empty ? id : (Guid?)null;
        await RunAsync(async () =>
        {
            var r = await _appointments.CreateWalkInAsync(Client.Selected?.Id, GuestName, Service.Id, staffId);
            Ui.Toasts.Success($"Walk-in checked in for {r.Appointment!.Start:h:mm tt}");
            Close(true);
        });
    }

    [RelayCommand]
    private async Task AddToWaitlist()
    {
        if (Client.Selected is null && string.IsNullOrWhiteSpace(GuestName)) { Ui.Toasts.Warning("Enter a name."); return; }
        await RunAsync(async () =>
        {
            await _waitlist.AddAsync(new WaitlistEntry
            {
                ClientId = Client.Selected?.Id,
                Name = Client.Selected?.FullName ?? GuestName.Trim(),
                Phone = Client.Selected?.Phone ?? GuestPhone.Trim(),
                ServiceId = Service?.Id,
                PreferredStaffId = StaffMember?.Id is { } id && id != Guid.Empty ? id : null,
                RequestedDate = DateTime.Today
            });
            Ui.Toasts.Success("Added to the waitlist");
            Close(true);
        });
    }
}
