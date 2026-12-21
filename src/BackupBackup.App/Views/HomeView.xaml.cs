using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Engine;

namespace BackupBackup.App.Views;

/// <summary>The main page: one message, one main button, and a colour that says how things stand.</summary>
internal sealed partial class HomeView : UserControl
{
    private const int FilesShownPerProblem = 5;
    private readonly AppController _controller;
    private HomeState? _shown;

    public HomeView(AppController controller)
    {
        _controller = controller;
        InitializeComponent();
        SizeChanged += (_, _) => SetFill(animate: false);
    }

    public event Action? GetFilesBack;

    public Color Colour { get; private set; }

    public Color TextColour { get; private set; }

    public void Refresh()
    {
        var state = _controller.State;
        if (state == _shown)
        {
            return;
        }

        var before = _shown;
        _shown = state;
        if (before?.Look != state.Look)
        {
            SetColours(state.Look);
        }

        TitleText.Text = state.Title;
        DetailText.Text = state.Detail;
        SetButton(Primary, state.Primary);
        SetButton(Secondary, state.Secondary);
        Links.Visibility = _controller.Activity == Activity.None && _controller.Settings.IsSetUp ? Visibility.Visible : Visibility.Hidden;

        // The filling window is the progress bar, unless someone has turned animations off or needs high contrast.
        Bar.Visibility = state.Fraction is not null && (SystemParameters.HighContrast || !SystemParameters.ClientAreaAnimation) ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = state.Fraction ?? 0;
        SetFill(animate: before?.Fraction is not null);
        if (before is null || !ReferenceEquals(before.Problems, state.Problems))
        {
            ShowProblems(state.Problems);
        }

        if (before?.Title != state.Title && Primary.IsVisible)
        {
            Primary.Focus();
        }
    }

    private static void SetButton(Button button, HomeButton? content)
    {
        button.Visibility = content is null ? Visibility.Collapsed : Visibility.Visible;
        button.Content = content?.Text;
    }

    private void SetColours(Look look)
    {
        if (SystemParameters.HighContrast)
        {
            Root.Background = SystemColors.WindowBrush;
            Fill.Fill = Brushes.Transparent;
            Set("HomeText", SystemColors.WindowTextColor);
            Set("HomeButton", SystemColors.HighlightColor);
            Set("HomeButtonText", SystemColors.HighlightTextColor);
            return;
        }

        Color Named(string name) => ((SolidColorBrush)Application.Current.FindResource(name)).Color;
        Colour = Named(look switch
        {
            Look.Ready => "Blue",
            Look.Done => "Green",
            Look.Attention => "Yellow",
            _ => "GreenPale",
        });
        var ready = look == Look.Ready;
        TextColour = Named(ready ? "Paper" : "Ink");
        Root.Background = new SolidColorBrush(Colour);
        Fill.Fill = (Brush)Application.Current.FindResource("Green");
        Set("HomeText", TextColour);
        Set("HomeButton", Named(ready ? "Paper" : "Blue"));
        Set("HomeButtonText", Named(ready ? "BlueDark" : "Paper"));

        static void Set(string name, Color colour) => Application.Current.Resources[name] = new SolidColorBrush(colour);
    }

    private void SetFill(bool animate)
    {
        var width = Bar.Visibility == Visibility.Visible ? 0 : (_shown?.Fraction ?? 0) * ActualWidth;
        if (animate && _shown?.Fraction is not null)
        {
            Fill.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(400)));
        }
        else
        {
            Fill.BeginAnimation(WidthProperty, null);
            Fill.Width = width;
        }
    }

    private void ShowProblems(IReadOnlyList<FileProblem> problems)
    {
        ProblemsBox.Visibility = problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProblemList.Children.Clear();
        foreach (var group in problems.GroupBy(p => (p.Kind, p.Program)))
        {
            var words = Wording.ForProblem(group.Key.Kind, group.Key.Program);
            ProblemList.Children.Add(Text($"{words.Title} ({Wording.Files(group.Count())})", "Heading", 0));
            ProblemList.Children.Add(Text(words.Detail, "Body", 6));
            var names = string.Join("\n", group.Take(FilesShownPerProblem).Select(p => Path.GetFileName(p.Path)));
            var more = group.Count() - FilesShownPerProblem;
            var list = Text(more > 0 ? $"{names}\nand {more:N0} more" : names, "Body", 18);
            list.FontSize = 16;
            list.ToolTip = string.Join("\n", group.Take(FilesShownPerProblem).Select(p => p.Path));
            ProblemList.Children.Add(list);
        }
    }

    private TextBlock Text(string text, string style, double below) =>
        new() { Text = text, Style = (Style)FindResource(style), Margin = new Thickness(0, 0, 0, below) };

    private void OnPrimary(object sender, RoutedEventArgs e) => _shown?.Primary?.Click();

    private void OnSecondary(object sender, RoutedEventArgs e) => _shown?.Secondary?.Click();

    private void OnGetFilesBack(object sender, RoutedEventArgs e) => GetFilesBack?.Invoke();

    private void OnChangeFolders(object sender, RoutedEventArgs e) => _controller.ChangeFolders();

    private async void OnReport(object sender, RoutedEventArgs e)
    {
        var path = ProblemReport.Save();
        await _controller.Ask(path is null
            ? new Question("Couldn't save the report", "There may not be enough room on this PC.", "OK")
            : new Question("Report saved to your Desktop", $"It's called \"{Path.GetFileName(path)}\". Send it to whoever helps you with this PC. It includes the names of files that had problems.", "OK"));
    }
}
