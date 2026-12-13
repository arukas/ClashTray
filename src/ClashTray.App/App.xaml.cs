using System.Diagnostics.CodeAnalysis;
using ClashTray.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClashTray.App;

public partial class App : Application, IAsyncDisposable
{
    private readonly SingleInstanceCoordinator _instanceCoordinator;
    private DispatcherQueue? _dispatcherQueue;
    private MainWindow? _mainWindow;
    private TrayIconService? _trayIcon;
    private readonly ClashTrayRuntime _runtime;
    private readonly ShutdownCoordinator _shutdownCoordinator;
    internal DesktopErrorReporter Errors { get; }
#if DEBUG
    private readonly string? _smokeDirectory;
#endif
    private bool _disposed;
    private RuntimeShutdownResult? _shutdownResult;

    internal App(SingleInstanceCoordinator instanceCoordinator, string? smokeDirectory = null)
    {
        _instanceCoordinator = instanceCoordinator;
#if DEBUG
        _smokeDirectory = smokeDirectory;
        AppPaths? runtimePaths = smokeDirectory is null
            ? null
            : new AppPaths(
                Path.Combine(smokeDirectory, "user"),
                Path.Combine(smokeDirectory, "service"));
        _runtime = runtimePaths is null
            ? ClashTrayRuntimeFactory.CreateProduction()
            : ClashTrayRuntimeFactory.CreateIsolated(runtimePaths, SmokeSubscriptionHandler.Instance);
#else
        _runtime = ClashTrayRuntimeFactory.CreateProduction();
#endif
        _shutdownCoordinator = new ShutdownCoordinator(
            DispatchUiActionAsync,
            () => _mainWindow?.AllowClose(),
            DisposeForQuitAsync,
            () =>
            {
                _mainWindow?.Close();
                Environment.Exit(_shutdownResult?.IsFullyClean == true ? 0 : 2);
            });
        Errors = new DesktopErrorReporter(() => smokeDirectory is null && _runtime.Settings.ErrorReportingEnabled);
        _runtime.SubscriptionFailed += OnSubscriptionFailed;
        AppDomain.CurrentDomain.UnhandledException += OnProcessFailure;
        UnhandledException += (_, e) =>
        {
            Errors.Capture(e.Exception, DesktopOperation.Unhandled);
            BoundedDiagnosticWriter.TryWriteException(GetDiagnosticDirectory(), e.Exception);
        };

        // Set the Windows App SDK language override after the Application object
        // exists but before InitializeComponent loads MRT resources.
        LocalizationService.ApplyStartupLanguage(
#if DEBUG
            smokeDirectory is null
                ? new AppPaths()
                : new AppPaths(
                    Path.Combine(smokeDirectory, "user"),
                    Path.Combine(smokeDirectory, "service")),
            forceChineseForDiagnostics: smokeDirectory is not null);
#else
            new AppPaths(),
            forceChineseForDiagnostics: false);
#endif

        InitializeComponent();
    }

    private void OnSubscriptionFailed(object? sender, Exception exception) =>
        Errors.Capture(exception, DesktopOperation.Subscription);

    private void OnProcessFailure(object sender, System.UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception exception) { Errors.Capture(exception, DesktopOperation.Unhandled); }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _instanceCoordinator.ActivationRequested += OnActivationRequested;
        _runtime.AppSnapshotChanged += OnAppSnapshotChanged;

        _mainWindow = new MainWindow(this);
        _mainWindow.Activate();
        _mainWindow.HidePanel();
        _trayIcon = new TrayIconService(_mainWindow, OnTrayInteraction, _mainWindow.HandleDeactivation);
#if DEBUG
        if (_smokeDirectory is null)
        {
            _trayIcon.Install();
        }
#else
        _trayIcon.Install();
#endif

        _mainWindow.Initialize(_trayIcon, _runtime);
#if DEBUG
        if (_smokeDirectory is null)
        {
            _ = InitializeRuntimeAsync();
            _mainWindow.StartCoreUpdateCheck();
        }
        else
        {
            _ = RunSmokeTestAsync();
        }
#else
        _ = InitializeRuntimeAsync();
        _mainWindow.StartCoreUpdateCheck();
#endif
    }

#if DEBUG
    private async Task RunSmokeTestAsync()
    {
        try
        {
            await _mainWindow!.CaptureSmokeTestAsync(_smokeDirectory!);
            await RequestQuitAsync();
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(Path.Combine(_smokeDirectory!, "failure.log"), exception.ToString());
            Environment.Exit(1);
        }
    }
#endif

    private Task DispatchUiActionAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        DispatcherQueue? dispatcher = _dispatcherQueue;
        if (dispatcher is null)
        {
            return Task.FromException(new ShutdownUiDispatcherRejectedException());
        }

        if (dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }))
        {
            completion.TrySetException(new ShutdownUiDispatcherRejectedException());
        }

        return completion.Task;
    }
    public Task RequestQuitAsync() => _shutdownCoordinator.RequestQuitAsync();

    internal async Task RequestQuitEnsuringExitAsync()
    {
        try
        {
            await _shutdownCoordinator.RequestQuitAsync();
        }
        catch (Exception exception)
        {
            // The quit pipeline failed before reaching the exit action (for example
            // the dispatcher is already gone). An explicit quit must never leave the
            // process running: rerun the idempotent cleanup, then exit directly.
            BoundedDiagnosticWriter.TryWriteException(GetDiagnosticDirectory(), exception);
            await DisposeForQuitAsync();
            Environment.Exit(_shutdownResult?.IsFullyClean == true ? 0 : 2);
        }
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "The DEBUG build reads the instance smoke-test directory; Release uses the shared log directory.")]
    private string GetDiagnosticDirectory()
    {
#if DEBUG
        return _smokeDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClashTray",
                "logs");
#else
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClashTray",
            "logs");
#endif
    }

    private async Task DisposeForQuitAsync()
    {
        try
        {
            await DisposeAsync();
        }
        catch (Exception)
        {
            // An explicit quit must still complete when cleanup fails; the
            // runtime has already logged the individual cleanup failures.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _instanceCoordinator.ActivationRequested -= OnActivationRequested;
        _runtime.AppSnapshotChanged -= OnAppSnapshotChanged;
        _runtime.SubscriptionFailed -= OnSubscriptionFailed;
        AppDomain.CurrentDomain.UnhandledException -= OnProcessFailure;
        await Errors.DisposeAsync();

        lock (_snapshotDispatchGate)
        {
            _pendingAppSnapshot = null;
            _snapshotDispatchScheduled = false;
        }

        _trayIcon?.Dispose();
        _shutdownResult = await _runtime.ShutdownAsync();
        await _runtime.DisposeAsync();
        _instanceCoordinator.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task InitializeRuntimeAsync()
    {
        try
        {
            await _runtime.InitializeAsync();
        }
        catch (Exception exception)
        {
            ShowCommandError(exception);
        }
    }
}
