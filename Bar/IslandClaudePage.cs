using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MacShell.Core;
using MacShell.Themes;

namespace MacShell.Bar;

// Island page "Claude": what Claude Code is doing right now. The time and the current step on the left, the file being
// changed (or the final summary) on the right, four step bars under them. While this page is on screen a finished job
// counts as looked at (the island calls ClaudeStatus.MarkSeen). The seconds tick only while it shows.
internal sealed class IslandClaudePage : IslandPage
{
    private const double StepGap = 6;
    private static readonly double StepWidth = (PageWidth - 3 * StepGap) / 4;
    private static readonly SolidColorBrush BarTrack = Frozen.Brush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BoxFill = Frozen.Brush(Color.FromArgb(0x8C, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush BoxRim = Frozen.Brush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush Removed = Frozen.Brush(Color.FromRgb(0xFF, 0xB3, 0xB3));
    private static readonly SolidColorBrush Added = Frozen.Brush(Color.FromRgb(0x9D, 0xEB, 0xB3));
    private static readonly SolidColorBrush LightText = Frozen.Brush(Color.FromRgb(0xF2, 0xF2, 0xF5));
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private readonly ClaudeStatus _claude;
    private readonly TextBlock _value, _line, _note, _file, _oldLine, _newLine;
    private readonly FrameworkElement _diff;
    private readonly Border _box;
    private readonly List<(Border Fill, TextBlock Label)> _steps = [];
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _shown;

    public IslandClaudePage(ClaudeStatus claude)
    {
        _claude = claude;

        _value = Text("0", 36, weight: FontWeights.SemiBold);
        _line = Text("jobs today", 11, LightText);
        var left = new StackPanel { Width = 164, VerticalAlignment = VerticalAlignment.Center, Children = { _value, _line } };
        DockPanel.SetDock(left, Dock.Left);

        _file = Text("", 11, weight: FontWeights.SemiBold);
        _oldLine = Text("", 11, Removed);
        _newLine = Text("", 11, Added);
        _oldLine.FontFamily = _newLine.FontFamily = Mono;
        _oldLine.Margin = new Thickness(0, 4, 0, 0);
        _newLine.Margin = new Thickness(0, 4, 0, 0);
        _diff = new StackPanel { Children = { _file, _oldLine, _newLine } };
        _note = Text("", 12);
        _note.TextWrapping = TextWrapping.Wrap;
        _note.TextTrimming = TextTrimming.WordEllipsis;
        _box = new Border
        {
            Height = 72, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 8, 10, 8),
            Background = BoxFill, BorderBrush = BoxRim, BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _diff, _note } },
        };
        var top = new DockPanel { Height = 76, LastChildFill = true, Children = { left, _box } };

        var bars = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        for (int i = 0; i < ClaudeStatus.StepNames.Length; i++)
        {
            var fill = new Border { Height = 3, Width = 0, CornerRadius = new CornerRadius(1.5), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left };
            var label = Text(ClaudeStatus.StepNames[i], 11, LightText);
            label.Margin = new Thickness(0, 4, 0, 0);
            bars.Children.Add(new StackPanel
            {
                Width = StepWidth,
                Margin = new Thickness(i == 0 ? 0 : StepGap, 0, 0, 0),
                Children = { new Grid { Height = 3, Children = { new Border { CornerRadius = new CornerRadius(1.5), Background = BarTrack }, fill } }, label },
            });
            _steps.Add((fill, label));
        }
        View = new StackPanel { Width = PageWidth, Children = { top, bars } };

        _tick.Tick += (_, _) =>
        {
            if (_claude.Current is { State: ClaudeState.Working, Job: ClaudeStatus.Job job }) _value.Text = ClaudeStatus.Elapsed(job);
        };
        _claude.Changed += Show;
        Show();
    }

    public override FrameworkElement View { get; }

    // The same height as Home, so the tabs under it stay in place.
    public override double Height => 112;

    public override void Shown()
    {
        _shown = true;
        Show();
    }

    public override void Hidden()
    {
        _shown = false;
        _tick.Stop();
    }

    // The whole card's background on this page: black, or rising from the bottom in the state's color.
    public Brush CardBrush => _claude.Current.State switch
    {
        ClaudeState.Working => Glow(IslandHomePage.WorkingGlow),
        ClaudeState.Finished => Glow(IslandHomePage.FinishedGlow),
        ClaudeState.Seen => Glow(IslandHomePage.SeenGlow),
        _ => Brushes.Black,
    };

    private void Show()
    {
        var now = _claude.Current;
        var job = now.Job;
        _tick.Stop();
        if (now.State == ClaudeState.Working && job is not null)
        {
            int step = Math.Clamp(job.Step, 0, 2);
            _value.Text = ClaudeStatus.Elapsed(job);
            _line.Text = $"{(step == 0 ? "Reading" : step == 1 ? "Making changes" : "Testing")} · step {step + 1} of 4";
            bool hasEdit = job.File.Length > 0;
            _file.Text = job.File;
            _oldLine.Text = job.OldLine.Length > 0 ? "- " + job.OldLine : "";
            _newLine.Text = job.NewLine.Length > 0 ? "+ " + job.NewLine : "";
            ShowBox(hasEdit, job.Task);
            ShowSteps(job, finished: false);
            if (_shown) _tick.Start();
        }
        else if (job is not null)
        {
            // Finished, or the last job of today once its color has faded.
            bool lit = now.State != ClaudeState.Idle;
            _value.Text = lit ? ClaudeStatus.Elapsed(job) : now.JobsToday.ToString(System.Globalization.CultureInfo.CurrentCulture);
            _line.Text = lit ? (job.Task.Length > 0 ? job.Task : "Done") : now.JobsToday == 1 ? "job today" : "jobs today";
            ShowBox(false, job.Summary.Length > 0 ? job.Summary : "Done.");
            ShowSteps(job, finished: true);
        }
        else
        {
            _value.Text = now.JobsToday.ToString(System.Globalization.CultureInfo.CurrentCulture);
            _line.Text = now.JobsToday == 1 ? "job today" : "jobs today";
            ShowBox(false, "Start Claude Code in any project and it shows up here.");
            for (int i = 0; i < _steps.Count; i++) SetStep(i, 0, current: false);
        }
    }

    private void ShowBox(bool diff, string note)
    {
        _diff.Visibility = diff ? Visibility.Visible : Visibility.Collapsed;
        _note.Visibility = diff ? Visibility.Collapsed : Visibility.Visible;
        _note.Text = note;
    }

    // Steps passed are full and the current one half full. A finished job lights only the steps it really went
    // through: a job that ran no tests leaves "Test" empty.
    private void ShowSteps(ClaudeStatus.Job job, bool finished)
    {
        int step = Math.Clamp(job.Step, 0, 2);
        for (int i = 0; i < 3; i++)
            SetStep(i, finished ? (i <= step ? 1 : 0) : i < step ? 1 : i == step ? 0.5 : 0, !finished && i == step);
        SetStep(3, finished ? 1 : 0, finished);
    }

    private void SetStep(int i, double fraction, bool current)
    {
        _steps[i].Fill.Width = StepWidth * fraction;
        _steps[i].Label.FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal;
        _steps[i].Label.Foreground = current ? Brushes.White : LightText;
    }

    private static Brush Glow(Color c)
    {
        // Opaque colors: the card must keep blocking what's behind the window.
        Color Mix(double amount) => Color.FromRgb((byte)(c.R * amount), (byte)(c.G * amount), (byte)(c.B * amount));
        var gradient = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        gradient.GradientStops.Add(new GradientStop(Colors.Black, 0.0));
        gradient.GradientStops.Add(new GradientStop(Mix(0.28), 0.55));
        gradient.GradientStops.Add(new GradientStop(Mix(0.62), 1.0));
        gradient.Freeze();
        return gradient;
    }

    public override void Dispose()
    {
        _tick.Stop();
        _claude.Changed -= Show;
    }
}
