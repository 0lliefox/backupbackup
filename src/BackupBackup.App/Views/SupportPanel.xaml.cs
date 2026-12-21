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
            Say("Now scan the code below with the helper's phone, then send a test message.");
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

    private void ShowTest()
    {
        var code = _controller.SupportCodeText;
        Test.Visibility = code is null ? Visibility.Collapsed : Visibility.Visible;
        QrArea.Visibility = code is null ? Visibility.Collapsed : Visibility.Visible;
        if (code is not null)
        {
            Qr.Source = Picture(SupportCode.QrCode(code));
        }
    }

    /// <summary>One pixel per square, with a quiet border. The image is scaled up without blurring.</summary>
    private static System.Windows.Media.Imaging.BitmapSource Picture(bool[,] squares)
    {
        const int Border = 4;
        var size = squares.GetLength(0) + Border * 2;
        var pixels = new byte[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (row, column) = (y - Border, x - Border);
                var dark = row >= 0 && column >= 0 && row < size - Border * 2 && column < size - Border * 2 && squares[row, column];
                pixels[y * size + x] = dark ? (byte)0 : (byte)255;
            }
        }

        var picture = System.Windows.Media.Imaging.BitmapSource.Create(size, size, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, pixels, size);
        picture.Freeze();
        return picture;
    }

    private void Say(string text)
    {
        Result.Text = text;
        Result.Visibility = Visibility.Visible;
    }
}
