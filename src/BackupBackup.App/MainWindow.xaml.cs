using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BackupBackup.App.Views;
using BackupBackup.App.Windows;

namespace BackupBackup.App;

/// <summary>Holds whichever page is showing, asks questions on top of it, and won't let a backup be cut off by accident.</summary>
internal sealed partial class MainWindow : Window
{
    private const int QueryEndSession = 0x11;
    private const int EndSession = 0x16;
    private const int DeviceChange = 0x219;
    private const int CaptionColour = 35;
    private const int CaptionTextColour = 36;

    private readonly AppController _controller;
    private readonly HomeView _home;
    private readonly DispatcherTimer _settle;
    private TaskCompletionSource<string?>? _answer;
    private Question? _question;
    private IInputElement? _focusBefore;

    public MainWindow(AppController controller)
    {
        _controller = controller;
        InitializeComponent();

        // Small laptops with large text have less room than the usual size.
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        _home = new HomeView(controller);
        _home.GetFilesBack += () => controller.ShowRecovery();
        controller.Ask = AskAsync;
        controller.OpenSettings = ShowSettings;
        controller.ShowRecovery = () => Show(new RecoverView(controller, ShowHome));
        controller.StateChanged += OnStateChanged;
        controller.StopQuestionOutdated += () => Answer(null);

        // Windows sends a burst of messages when a drive arrives, so wait for them to settle.
        _settle = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) =>
        {
            _settle!.Stop();
            controller.LookForDrives();
        }, Dispatcher) { IsEnabled = false };

        if (controller.Settings.IsSetUp)
        {
            ShowHome();
        }
        else
        {
            ShowSetup();
        }
    }

    public bool ReallyClose { get; set; }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public bool IsAsking => _answer is not null;

    public void ShowHome()
    {
        if (!_controller.Settings.IsSetUp && _controller.Activity == Activity.None)
        {
            ShowSetup();
            return;
        }

        Page.Content = _home;
        _home.Refresh();
        Tint();
    }

    public void BringForward()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();

        // Windows can refuse to bring a window forward by itself, so nudge it to the top once.
        Topmost = true;
        Topmost = false;
    }

    /// <summary>Shows a question over the page and waits for an answer. Returns null if it was closed without one.</summary>
    public Task<string?> AskAsync(Question question)
    {
        _answer?.TrySetResult(null);
        _question = question;
        var answer = _answer = new TaskCompletionSource<string?>();
        if (Overlay.Visibility != Visibility.Visible)
        {
            _focusBefore = Keyboard.FocusedElement;
        }

        QuestionTitle.Text = question.Title;
        QuestionDetail.Text = question.Detail;
        QuestionSafe.Content = question.AskForPassword ? question.Other : question.Safe;
        QuestionOther.Content = question.AskForPassword ? question.Safe : question.Other;
        QuestionOther.Visibility = question.Other is null ? Visibility.Collapsed : Visibility.Visible;
        QuestionPassword.Visibility = question.AskForPassword ? Visibility.Visible : Visibility.Collapsed;
        QuestionPassword.Clear();
        Page.IsEnabled = false;
        Overlay.Visibility = Visibility.Visible;
        BringForward();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => (question.AskForPassword ? (UIElement)QuestionPassword : QuestionSafe).Focus());
        return answer.Task;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(Handle).AddHook(OnMessage);
        Tint();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!ReallyClose)
        {
            // Closing the window leaves the app running, so it can notice when the drive is plugged in.
            e.Cancel = true;
            if (_controller.Activity != Activity.None || !_controller.Settings.IsSetUp)
            {
                // A window can't be brought forward while it's being closed, so ask once this is over.
                Dispatcher.BeginInvoke(AskAboutClosing);
            }
            else
            {
                Answer(null);
                Hide();
            }
        }

        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (IsAsking && e.Key == Key.Escape)
        {
            AnswerWithSafe();
            e.Handled = true;
        }
        else if (IsAsking && e.Key == Key.Enter && QuestionPassword.IsKeyboardFocused)
        {
            AnswerSafe(this, new RoutedEventArgs());
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    private void ShowSettings() => Show(new SettingsView(
        _controller,
        ShowHome,
        () => Show(new ChangeDriveView(_controller, ShowSettings, ShowHome)),
        drive => Show(new DriveFilesView(_controller, drive, ShowSettings))));

    private void ShowSetup() => Show(new SetupView(_controller, ShowHome));

    private void Show(UIElement page)
    {
        (Page.Content as IDisposable)?.Dispose();
        Page.Content = page;
        Tint();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => page.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
    }

    private void OnStateChanged()
    {
        // Work in progress always shows on the main page.
        if (_controller.Activity != Activity.None && Page.Content != _home)
        {
            (Page.Content as IDisposable)?.Dispose();
            Page.Content = _home;
        }

        _home.Refresh();
        Tint();
    }

    private async void AskAboutClosing()
    {
        if (IsAsking)
        {
            return;
        }

        if (_controller.Activity != Activity.None)
        {
            await _controller.ConfirmStopAsync();
        }
        else if (!_controller.Settings.IsSetUp && await AskAsync(new Question("Leave setup?", "Nothing is being backed up yet. You can finish setting up by opening Backup Backup again.", "Carry on with setup", "Leave")) == "Leave")
        {
            ReallyClose = true;
            Application.Current.Shutdown();
        }
    }

    /// <summary>For passwords the main button is the one that uses what was typed.</summary>
    private void AnswerSafe(object sender, RoutedEventArgs e) => Answer(_question?.AskForPassword == true ? QuestionPassword.Password : _question?.Safe);

    private void AnswerOther(object sender, RoutedEventArgs e) => Answer(_question?.AskForPassword == true ? _question.Safe : _question?.Other);

    private void AnswerWithSafe() => Answer(_question?.Safe);

    private void Answer(string? answer)
    {
        if (_answer is not { } waiting)
        {
            return;
        }

        _answer = null;
        _question = null;
        QuestionPassword.Clear();
        Overlay.Visibility = Visibility.Collapsed;
        Page.IsEnabled = true;
        _focusBefore?.Focus();
        waiting.TrySetResult(answer);
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case DeviceChange:
                _settle.Stop();
                _settle.Start();
                break;
            case QueryEndSession when _controller.Activity != Activity.None:
                // Windows shows this reason and lets the person choose to wait or shut down anyway.
                Computer.BlockShutdown(window, _controller.Activity == Activity.Recovering ? "Still getting your files back" : "Still saving your files");
                handled = true;
                return 0;
            case EndSession when wParam != 0:
                ReallyClose = true;
                _controller.StopAndWait(TimeSpan.FromSeconds(4));
                break;
            case EndSession:
                Computer.AllowShutdown(window);
                break;
        }

        return 0;
    }

    /// <summary>On Windows 11 the title bar takes the window's colour too. Windows 10 ignores this.</summary>
    private void Tint()
    {
        if (Handle == 0 || SystemParameters.HighContrast)
        {
            return;
        }

        var (back, text) = Page.Content == _home ? (_home.Colour, _home.TextColour) : (Colors.White, Color.FromRgb(6, 50, 63));
        SetCaption(CaptionColour, back);
        SetCaption(CaptionTextColour, text);
    }

    private void SetCaption(int attribute, Color colour)
    {
        var value = colour.R | (colour.G << 8) | (colour.B << 16);
        _ = DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
