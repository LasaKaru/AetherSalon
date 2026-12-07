using System.Collections.ObjectModel;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AetherSalon.Desktop.ViewModels;

public sealed partial class DenominationRow : ObservableObject
{
    private readonly Action _changed;
    public DenominationRow(decimal value, Action changed) { Value = value; _changed = changed; }
    public decimal Value { get; }
    public string Label => Value >= 1 ? Formatting.Money(Value).Replace(".00", "") : Formatting.Money(Value);
    public bool IsCoin => Value < 1;
    [ObservableProperty] private int _count;
    public decimal Subtotal => Value * Count;
    partial void OnCountChanged(int value) { OnPropertyChanged(nameof(Subtotal)); _changed(); }
}

/// <summary>End-of-day cash up: tender totals, denomination count, variance, plus petty-cash expenses and close history.</summary>
public sealed partial class CashUpViewModel : PageViewModel
{
    private readonly DailyCloseService _close;

    public CashUpViewModel(UiContext ui, DailyCloseService close) : base(ui) => _close = close;

    public override string Title => "Cash up";
    public override string Subtitle => Summary is null ? "" : IsClosed ? $"{Summary.Date:dddd d MMM} · closed" : $"{Summary.Date:dddd d MMM} · open";

    public IReadOnlyList<string> Tabs { get; } = new[] { "Close day", "Expenses", "History" };
    public ObservableCollection<DenominationRow> Denominations { get; } = new();
    public ObservableCollection<TenderTotal> Tenders { get; } = new();
    public ObservableCollection<Expense> Expenses { get; } = new();
    public ObservableCollection<DailyClose> History { get; } = new();

    [ObservableProperty] private string _tab = "Close day";
    [ObservableProperty] private DateTime _date = DateTime.Today;
    [ObservableProperty] private DailyCloseSummary? _summary;
    [ObservableProperty] private decimal _openingFloat;
    [ObservableProperty] private decimal _cashDrops;
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private DateTime _expenseFrom = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    [ObservableProperty] private DateTime _expenseTo = DateTime.Today;

    public bool IsClosed => Summary?.ExistingClose is not null;
    public bool CanClose => Can(Permissions.For(Permissions.Modules.CashUp, Permissions.Actions.Create)) && !IsClosed;
    public bool CanAddExpense => Can(Permissions.For(Permissions.Modules.Expenses, Permissions.Actions.Create));
    public decimal Expected => OpeningFloat + (Summary?.CashSales ?? 0) - (Summary?.CashExpenses ?? 0) - CashDrops;
    public decimal Counted => Denominations.Sum(d => d.Subtotal);
    public decimal Variance => Counted - Expected;
    public string VarianceText => Variance == 0 ? "Balanced" : Variance > 0 ? $"Over by {Formatting.Money(Variance)}" : $"Short by {Formatting.Money(-Variance)}";
    /// <summary>"ok", "minor" or "major" — drives the variance colour.</summary>
    public string VarianceLevel => Math.Abs(Variance) == 0 ? "ok" : Math.Abs(Variance) <= 5 ? "minor" : "major";
    public decimal ExpenseTotal => Expenses.Sum(e => e.Amount);
    public bool HasOpenTickets => Summary?.OpenTickets > 0;

    protected override async Task LoadAsync()
    {
        if (Denominations.Count == 0)
            foreach (var d in Ui.Settings.Current.CashDenominations.OrderByDescending(x => x))
                Denominations.Add(new DenominationRow(d, Recalc));
        await LoadDayAsync();
        await LoadExpensesAsync();
        var history = await _close.HistoryAsync();
        History.Clear();
        foreach (var h in history) History.Add(h);
    }

    partial void OnDateChanged(DateTime value) => _ = RunAsync(LoadDayAsync);
    partial void OnOpeningFloatChanged(decimal value) => Recalc();
    partial void OnCashDropsChanged(decimal value) => Recalc();
    partial void OnExpenseFromChanged(DateTime value) => _ = RunAsync(LoadExpensesAsync);
    partial void OnExpenseToChanged(DateTime value) => _ = RunAsync(LoadExpensesAsync);

    private async Task LoadDayAsync()
    {
        Summary = await _close.PrepareAsync(Date);
        Tenders.Clear();
        foreach (var t in Summary.Tenders) Tenders.Add(t);
        _openingFloat = Summary.OpeningFloat;
        OnPropertyChanged(nameof(OpeningFloat));
        if (Summary.ExistingClose is { } c)
        {
            _cashDrops = c.CashDrops;
            Notes = c.Notes;
            var counts = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(c.DenominationsJson) ?? new();
            foreach (var d in Denominations)
                d.Count = counts.TryGetValue(d.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), out var n) ? n : 0;
        }
        else
        {
            _cashDrops = 0;
            Notes = "";
            foreach (var d in Denominations) d.Count = 0;
        }
        OnPropertyChanged(nameof(CashDrops));
        foreach (var n in new[] { nameof(IsClosed), nameof(CanClose), nameof(HasOpenTickets), nameof(Subtitle) }) OnPropertyChanged(n);
        Recalc();
    }

    private async Task LoadExpensesAsync()
    {
        var list = await _close.GetExpensesAsync(ExpenseFrom.Date, ExpenseTo.Date.AddDays(1));
        Expenses.Clear();
        foreach (var e in list) Expenses.Add(e);
        OnPropertyChanged(nameof(ExpenseTotal));
    }

    private void Recalc()
    {
        foreach (var n in new[] { nameof(Expected), nameof(Counted), nameof(Variance), nameof(VarianceText), nameof(VarianceLevel) }) OnPropertyChanged(n);
    }

    [RelayCommand] private void PreviousDay() => Date = Date.AddDays(-1);
    [RelayCommand] private void NextDay() { if (Date < DateTime.Today) Date = Date.AddDays(1); }
    [RelayCommand] private void ClearCount() { foreach (var d in Denominations) d.Count = 0; }

    [RelayCommand]
    private async Task CloseDay()
    {
        if (Summary is null || IsClosed) return;
        if (HasOpenTickets && !await Ui.Dialogs.ConfirmAsync("Open tickets", $"{Summary.OpenTickets} tickets are still open or part-paid. Close the day anyway?", "Close anyway")) return;
        if (Variance != 0 && string.IsNullOrWhiteSpace(Notes))
        {
            var why = await Ui.Dialogs.PromptAsync("Explain the variance", $"The drawer is {VarianceText.ToLowerInvariant()}. Add a note for the manager.", "", "e.g. Change given wrong on a cash sale");
            if (why is null) return;
            Notes = why;
        }
        Summary.OpeningFloat = OpeningFloat;
        var counts = Denominations.Where(d => d.Count > 0).ToDictionary(d => d.Value, d => d.Count);
        await RunAsync(async () =>
        {
            var close = await _close.CloseAsync(Summary, counts, CashDrops, Notes.Trim());
            await LoadAsync();
            Ui.Toasts.Success(close.Variance == 0 ? "Day closed — drawer balanced 🎉" : $"Day closed · variance {Formatting.Money(close.Variance)}");
        });
    }

    [RelayCommand] private Task AddExpense() => EditExpenseAsync(new Expense { Date = DateTime.Today });
    [RelayCommand] private Task EditExpense(Expense? e) => e is null ? Task.CompletedTask : EditExpenseAsync(e);

    private async Task EditExpenseAsync(Expense e)
    {
        var editor = new ExpenseEditorViewModel(Ui, _close, e);
        if (await Ui.Dialogs.ShowAsync(editor)) await RunAsync(async () => { await LoadExpensesAsync(); await LoadDayAsync(); });
    }

    [RelayCommand]
    private async Task DeleteExpense(Expense? e)
    {
        if (e is null) return;
        if (!await Ui.Dialogs.ConfirmAsync("Delete expense", $"Delete “{e.Description}” ({Formatting.Money(e.Amount)})?", "Delete", danger: true)) return;
        await RunAsync(async () => { await _close.DeleteExpenseAsync(e.Id); await LoadExpensesAsync(); await LoadDayAsync(); }, "Expense deleted");
    }
}

public sealed partial class ExpenseEditorViewModel : ServiceDialogViewModel
{
    private readonly DailyCloseService _close;
    private readonly Expense _source;

    public ExpenseEditorViewModel(UiContext ui, DailyCloseService close, Expense source) : base(ui)
    {
        _close = close;
        _source = source;
        Title = source.Amount == 0 ? "Add expense" : "Edit expense";
        ExpenseDate = source.Date; Category = source.Category; Description = source.Description; Amount = source.Amount;
        PaidWith = source.PaidWith; Reference = source.Reference;
    }

    public override double DialogWidth => 540;
    public IReadOnlyList<string> Categories { get; } = new[] { "General", "Supplies", "Cleaning", "Refreshments", "Laundry", "Maintenance", "Marketing", "Utilities", "Rent", "Wages", "Petty cash" };
    public IReadOnlyList<PaymentMethod> Methods { get; } = new[] { PaymentMethod.Cash, PaymentMethod.Card, PaymentMethod.BankTransfer };

    [ObservableProperty] private DateTime _expenseDate;
    [ObservableProperty] private string _category = "General";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private decimal _amount;
    [ObservableProperty] private PaymentMethod _paidWith = PaymentMethod.Cash;
    [ObservableProperty] private string _reference = "";

    [RelayCommand]
    private async Task Save()
    {
        if (string.IsNullOrWhiteSpace(Description)) { Ui.Toasts.Warning("Describe the expense."); return; }
        var e = new Expense
        {
            Id = _source.Id, Date = ExpenseDate, Category = string.IsNullOrWhiteSpace(Category) ? "General" : Category.Trim(), Description = Description.Trim(),
            Amount = Amount, PaidWith = PaidWith, Reference = Reference.Trim(), StaffId = _source.StaffId
        };
        await RunAsync(async () => { await _close.SaveExpenseAsync(e); Ui.Toasts.Success("Expense saved"); Close(true); });
    }
}
