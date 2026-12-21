using System.Windows;
using System.Windows.Threading;
using BackupBackup.App.Windows;

namespace BackupBackup.App;

/// <summary>Joins the window, the notification area icon and the controller together.</summary>
internal sealed class App : Application
{
    private readonly bool _inBackground;
    private readonly EventWaitHandle _showSignal;
    private AppController _controller = null!;
    private MainWindow _window = null!;
    private TrayIcon? _tray;

    public App(bool inBackground, EventWaitHandle showSignal)
    {
        _inBackground = inBackground;
        _showSignal = showSignal;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Theme.xaml") });
        DispatcherUnhandledException += OnError;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (SystemParameters.HighContrast)
        {
            UseHighContrast();
        }

        _controller = new AppController();
        _window = new MainWindow(_controller);
        MainWindow = _window;
        _controller.IsWindowOpen = () => _window.IsVisible;
        _controller.Attention += _window.BringForward;
        _controller.HideRequested += () => _window.Hide();
        _tray = new TrayIcon(_window.BringForward, () => QuitAsync().Forget());
        _controller.Notice += _tray.Notify;
        _controller.StatusChanged += _tray.Show;
        _tray.Show(_controller.Status);

        ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(_window.BringForward), null, Timeout.Infinite, executeOnlyOnce: false);
        if (!_inBackground || !_controller.Settings.IsSetUp)
        {
            _window.BringForward();
        }

        _controller.Start();
        Computer.StartWithWindows(_controller.Settings.StartWithWindows);
        Computer.RestartAfterCrash();

        // Still running after a while means this version starts properly.
        var healthy = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        healthy.Tick += (_, _) =>
        {
            healthy.Stop();
            Updater.StartedWell();
        };
        healthy.Start();

        // Windows only registers the icon after it has appeared, so this waits a moment.
        if (!_controller.Settings.TrayIconShown)
        {
            var show = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            var tries = 0;
            show.Tick += (_, _) =>
            {
                if (Computer.ShowTrayIcon() || ++tries >= 6)
                {
                    show.Stop();
                    _controller.SaveSettings(s => s with { TrayIconShown = true });
                }
            };
            show.Start();
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // The main window handles this, because it can ask Windows to wait for a backup.
        e.Cancel = _controller.Activity != Activity.None;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        Updater.StartedWell();
        base.OnExit(e);
    }

    private void UseHighContrast()
    {
        void Set(string name, System.Windows.Media.Color colour) => Resources[name] = new System.Windows.Media.SolidColorBrush(colour);
        Set("Paper", SystemColors.WindowColor);
        Set("Ink", SystemColors.WindowTextColor);
        Set("Line", SystemColors.WindowTextColor);
        Set("Blue", SystemColors.HighlightColor);
        Set("BlueDark", SystemColors.HotTrackColor);
        Set("GreenPale", SystemColors.WindowColor);
        Set("Warning", SystemColors.WindowTextColor);
    }

    private async Task QuitAsync()
    {
        _window.BringForward();
        if (_controller.Activity != Activity.None && !await _controller.ConfirmStopAsync())
        {
            return;
        }

        if (_controller.Settings.IsSetUp && await _controller.Ask(new Question("Close Backup Backup completely?",
            "It won't notice when you plug in your backup drive until the PC is restarted or you open it again.", "Keep it running", "Close completely")) != "Close completely")
        {
            return;
        }

        _controller.StopAndWait(TimeSpan.FromSeconds(30));
        _window.ReallyClose = true;
        Shutdown();
    }

    /// <summary>Keeps going after an unexpected error on screen, and says so plainly.</summary>
    private async void OnError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Log.Write("Unexpected error", e.Exception);
        try
        {
            if (_controller is null || _window is null || !_window.IsLoaded)
            {
                throw new InvalidOperationException("The app couldn't start.", e.Exception);
            }

            await _controller.ShowUnexpectedErrorAsync(e.Exception);
        }
        catch (Exception error)
        {
            Log.Write("Couldn't recover from the error", error);
            Environment.FailFast("Backup Backup couldn't carry on.", error);
        }
    }
}
