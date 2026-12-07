using System.Collections.ObjectModel;
using System.Windows;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Desktop.Services;

public enum ToastKind { Success, Info, Warning, Error }

public sealed class Toast
{
    public required string Message { get; init; }
    public ToastKind Kind { get; init; }
    public string Glyph => Kind switch
    {
        ToastKind.Success => "",
        ToastKind.Warning => "",
        ToastKind.Error => "",
        _ => ""
    };
    public string ResourceKey => Kind switch
    {
        ToastKind.Success => "App.Success",
        ToastKind.Warning => "App.Warning",
        ToastKind.Error => "App.Danger",
        _ => "Brand"
    };
}

/// <summary>Non-blocking notifications stacked in the bottom-right corner.</summary>
public sealed class ToastService
{
    public ObservableCollection<Toast> Items { get; } = new();

    public void Show(string message, ToastKind kind = ToastKind.Info)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null) return;
        d.Invoke(() =>
        {
            var t = new Toast { Message = message, Kind = kind };
            Items.Add(t);
            while (Items.Count > 4) Items.RemoveAt(0);
            _ = RemoveLater(t, kind == ToastKind.Error ? 6000 : 3500);
        });
    }

    public void Success(string m) => Show(m, ToastKind.Success);
    public void Info(string m) => Show(m, ToastKind.Info);
    public void Warning(string m) => Show(m, ToastKind.Warning);
    public void Error(string m) => Show(m, ToastKind.Error);

    private async Task RemoveLater(Toast t, int ms)
    {
        await Task.Delay(ms);
        System.Windows.Application.Current?.Dispatcher.Invoke(() => Items.Remove(t));
    }
}

/// <summary>Base for modal dialogs rendered in the shell overlay (no OS windows, so it animates and themes).</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private bool _isBusy;

    public virtual double DialogWidth => 520;
    public Task<bool> Completion => _tcs.Task;
    internal Action<DialogViewModel>? OnClosed { get; set; }

    public void Close(bool result)
    {
        if (_tcs.TrySetResult(result)) OnClosed?.Invoke(this);
    }

    [RelayCommand]
    protected virtual void Cancel() => Close(false);
}

public sealed partial class ConfirmDialogViewModel : DialogViewModel
{
    public string Message { get; init; } = "";
    public string ConfirmText { get; init; } = "Confirm";
    public string CancelText { get; init; } = "Cancel";
    public bool IsDanger { get; init; }
    public bool ShowCancel { get; init; } = true;
    public override double DialogWidth => 440;

    [RelayCommand] private void Confirm() => Close(true);
}

public sealed partial class PromptDialogViewModel : DialogViewModel
{
    public string Message { get; init; } = "";
    public string Hint { get; init; } = "";
    public bool IsSecret { get; init; }
    [ObservableProperty] private string _value = "";
    public override double DialogWidth => 440;

    [RelayCommand] private void Confirm() => Close(true);
}

public sealed partial class DialogService : ObservableObject
{
    private readonly Stack<DialogViewModel> _stack = new();

    [ObservableProperty] private DialogViewModel? _current;

    public Task<bool> ShowAsync(DialogViewModel vm)
    {
        vm.OnClosed = closed =>
        {
            if (_stack.Count > 0 && ReferenceEquals(_stack.Peek(), closed)) _stack.Pop();
            Current = _stack.Count > 0 ? _stack.Peek() : null;
        };
        _stack.Push(vm);
        Current = vm;
        return vm.Completion;
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Confirm", bool danger = false) =>
        ShowAsync(new ConfirmDialogViewModel { Title = title, Message = message, ConfirmText = confirmText, IsDanger = danger });

    public Task AlertAsync(string title, string message) =>
        ShowAsync(new ConfirmDialogViewModel { Title = title, Message = message, ConfirmText = "OK", ShowCancel = false });

    public async Task<string?> PromptAsync(string title, string message, string initial = "", string hint = "", bool secret = false)
    {
        var vm = new PromptDialogViewModel { Title = title, Message = message, Hint = hint, IsSecret = secret, Value = initial };
        return await ShowAsync(vm) ? vm.Value : null;
    }

    public void CloseAll()
    {
        while (_stack.Count > 0) _stack.Peek().Close(false);
    }
}

public interface INavigator
{
    Task NavigateAsync(Type pageType, object? parameter = null);
}

public static class NavigatorExtensions
{
    public static Task NavigateAsync<T>(this INavigator nav, object? parameter = null) => nav.NavigateAsync(typeof(T), parameter);
}

/// <summary>Everything a page needs from the UI layer, injected as one object.</summary>
public sealed class UiContext
{
    private readonly IServiceProvider _sp;

    public UiContext(IServiceProvider sp, ToastService toasts, DialogService dialogs, ISessionContext session, ISettingsService settings,
        IClock clock, ThemeService theme, ILogger<UiContext> log)
    {
        _sp = sp;
        Toasts = toasts;
        Dialogs = dialogs;
        Session = session;
        Settings = settings;
        Clock = clock;
        Theme = theme;
        Log = log;
    }

    public ToastService Toasts { get; }
    public DialogService Dialogs { get; }
    public ISessionContext Session { get; }
    public ISettingsService Settings { get; }
    public IClock Clock { get; }
    public ThemeService Theme { get; }
    public ILogger Log { get; }
    public INavigator Navigator => (INavigator)_sp.GetService(typeof(INavigator))!;
    public IServiceProvider Services => _sp;

    public T Get<T>() where T : notnull => (T)_sp.GetService(typeof(T))!;
}
