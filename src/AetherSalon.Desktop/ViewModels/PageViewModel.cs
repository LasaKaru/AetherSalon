using AetherSalon.Application.Abstractions;
using AetherSalon.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace AetherSalon.Desktop.ViewModels;

/// <summary>Base for every navigable page: busy state, error handling and permission helpers.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    protected PageViewModel(UiContext ui) => Ui = ui;

    protected UiContext Ui { get; }

    public abstract string Title { get; }
    public virtual string Subtitle => "";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasLoaded;

    public bool Can(string permission) => Ui.Session.Has(permission);

    /// <summary>Called each time the page is shown. Parameter is whatever the caller navigated with.</summary>
    public virtual Task OnNavigatedToAsync(object? parameter) => RunAsync(LoadAsync);

    protected virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Called when the user leaves the page (navigates elsewhere or locks the till).</summary>
    public virtual void OnNavigatedFrom() { }

    /// <summary>Runs work with a busy indicator and turns business-rule failures into friendly toasts.</summary>
    protected async Task<bool> RunAsync(Func<Task> work, string? success = null)
    {
        IsBusy = true;
        try
        {
            await work();
            HasLoaded = true;
            if (success is not null) Ui.Toasts.Success(success);
            return true;
        }
        catch (BusinessRuleException ex)
        {
            Ui.Toasts.Warning(ex.Message);
        }
        catch (Exception ex)
        {
            Ui.Log.LogError(ex, "Operation failed on {Page}", GetType().Name);
            Ui.Toasts.Error("Something went wrong: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
        return false;
    }
}

/// <summary>Base for dialogs that need services and the same friendly error handling.</summary>
public abstract partial class ServiceDialogViewModel : DialogViewModel
{
    protected ServiceDialogViewModel(UiContext ui) => Ui = ui;

    protected UiContext Ui { get; }

    protected async Task<bool> RunAsync(Func<Task> work)
    {
        IsBusy = true;
        try
        {
            await work();
            return true;
        }
        catch (BusinessRuleException ex)
        {
            Ui.Toasts.Warning(ex.Message);
        }
        catch (Exception ex)
        {
            Ui.Log.LogError(ex, "Dialog operation failed");
            Ui.Toasts.Error("Something went wrong: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
        return false;
    }
}
