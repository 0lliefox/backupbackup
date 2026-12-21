using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BackupBackup.App.Windows;
using BackupBackup.Core.Alerts;

namespace BackupBackup.App.Views;

/// <summary>Lets a helper's phone be told about problems. Off unless a code is entered.</summary>
internal sealed partial class SupportPanel : UserControl
{
    private readonly AppController _controller;

    public SupportPanel(AppController controller)
    {
        _controller = controller;
        InitializeComponent();
        Code.Text = controller.SupportCodeText ?? "";
        ShowTest();
    }

    /// <summary>Saves the code if it's usable. Returns false, and says why, if it isn't.</summary>
    public bool TrySave()
    {
        var code = Code.Text.Trim();
        if (code.Length > 0 && !SupportCode.IsValid(code))
        {
            Say("Use at least 16 letters and numbers with no spaces, so nobody can guess it.");
            return false;
        }

        if (code != (_controller.SupportCodeText ?? ""))
        {
            _controller.SaveSettings(s => s with { ProtectedSupportCode = code.Length == 0 ? null : Computer.Protect(Encoding.UTF8.GetBytes(code)) });
            Result.Visibility = Visibility.Collapsed;
        }

        ShowTest();
        return true;
    }

    private void OnLeft(object sender, KeyboardFocusChangedEventArgs e) => TrySave();

    private void OnMake(object sender, RoutedEventArgs e)
    {
        Code.Text = SupportCode.Create();
        if (TrySave())
        {
            Say("Install the free ntfy app on the helper's phone, and subscribe to this code as a topic. Then send a test message.");
        }
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (!TrySave())
        {
            return;
        }

        Test.IsEnabled = false;
        Say("Sending…");
        var sent = await _controller.SendTestAlertAsync();
        Say(sent ? "Sent. It should arrive on the phone in a moment." : "Couldn't send it. Check the internet is working, then try again.");
        Test.IsEnabled = true;
    }

    private void ShowTest() => Test.Visibility = _controller.SupportCodeText is null ? Visibility.Collapsed : Visibility.Visible;

    private void Say(string text)
    {
        Result.Text = text;
        Result.Visibility = Visibility.Visible;
    }
}
