using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using MacShell.Core;
using MacShell.Native;
using MacShell.Themes;

namespace MacShell.Bar;

// Island page "Home": three tiles side by side (Claude Code, Music, Focus timer). Each tile glows from the bottom in
// its own color while something is happening there: orange while Claude works, blue when it finished and you haven't
// looked yet, green once you have; the album's color while music plays; purple while the focus timer runs.
//
// CPU rule (the island is a layered window: every visual change redraws it, ~40 ms in software rendering):
// the glow is a static gradient that changes only when the state changes, with one short fade (300 ms) at that
// moment. Nothing pulses or loops. The seconds (timer, Claude) tick only while this page shows; the closed pill shows
// whole minutes, so it redraws once a minute.
internal sealed class IslandHomePage : IslandPage
{
    private const double TileWidth = 132, TileHeight = 112, Gap = 10, Corner = 18;
    private static readonly Color Base = Color.FromRgb(0x1C, 0x1C, 0x1F);
    // Glow colors are dark enough for white text on top (4.5:1); the album's color is darkened to match (Dominant).
    private static readonly Color FocusGlow = Color.FromRgb(0x8E, 0x5B, 0xFF);
    private static readonly Color DoneGlow = Color.FromRgb(0x2A, 0x8F, 0x47);
    private static readonly Color GreyGlow = Color.FromRgb(0x8A, 0x93, 0xA6);
    private static readonly Color NoArtGlow = Color.FromRgb(0xC2, 0x3A, 0x4A);
    internal static readonly Color WorkingGlow = Color.FromRgb(0xC8, 0x60, 0x2F);
    internal static readonly Color FinishedGlow = Color.FromRgb(0x2F, 0x6F, 0xD6);
    internal static readonly Color SeenGlow = DoneGlow;
    private static readonly SolidColorBrush Green = Frozen.Brush(Color.FromRgb(0x34, 0xC7, 0x59));
    private static readonly SolidColorBrush LitLabel = Frozen.Brush(Color.FromRgb(0xF2, 0xF2, 0xF5));
    private static readonly SolidColorBrush RingTrack = Frozen.Brush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    internal static readonly Geometry ClaudeIcon = Frozen.Geometry("M12,3 V21 M4.2,7.5 L19.8,16.5 M19.8,7.5 L4.2,16.5");
    private static readonly Geometry CheckIcon = Frozen.Geometry("M5,12.5 L9.5,17 L19,7.5");
    private static readonly Geometry PlayIcon = Frozen.Geometry("M7,4 L20,12 L7,20 Z");
    private static readonly Geometry PauseIcon = Frozen.Geometry("M6,4 H10 V20 H6 Z M14,4 H18 V20 H14 Z");
    private static readonly Geometry StopIcon = Frozen.Geometry("M6,6 H18 V18 H6 Z");
    private static readonly Geometry TimerIcon = Frozen.Geometry("M12,8 V12 L14.5,14.5 M5,13 A7,7 0 1 0 19,13 A7,7 0 1 0 5,13 M10,2 H14");
    private static readonly TimeSpan DefaultFocus = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan DoneShownFor = TimeSpan.FromSeconds(8);

    private readonly Grid _root = new() { Width = PageWidth };
    private readonly ClaudeStatus _claude;
    private readonly Action _togglePlayPause;

    // One tile = a base border + a glow layer (its Opacity is what fades) + the content. The label and the line
    // under the value turn from grey to near-white on a lit tile, to stay readable over the glow.
    private sealed record GlowTile(Border Glow, Border Frame, TextBlock Label, TextBlock Line);
    private readonly GlowTile _claudeTile, _music, _focus;

    private readonly TextBlock _claudeValue, _claudeLine;
    private readonly Ellipse _claudeRing = RingEllipse(Brushes.White, 30);   // smaller: "Claude Code" needs the room
    private readonly Border _claudeBadge = new() { Width = 20, Height = 20, CornerRadius = new CornerRadius(10) };
    private readonly Path _claudeGlyph = new() { Stroke = Brushes.White, StrokeThickness = 2.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
    private readonly DispatcherTimer _claudeTick = new() { Interval = TimeSpan.FromSeconds(1) };

    private readonly Border _musicArt = new() { Width = 32, Height = 32, CornerRadius = new CornerRadius(8) };
    private readonly TextBlock _musicTitle, _musicArtist;
    private readonly Path _musicPlayIcon = new() { Fill = Brushes.Black, Data = PlayIcon };
    private readonly FrameworkElement _musicButton;
    private string _artKey = "";
    private Color _musicColor = GreyGlow;

    private readonly TextBlock _focusTime, _focusStatus;
    private readonly Path _focusGlyph = new() { Fill = Brushes.Black, Data = PlayIcon };
    private readonly Ellipse _focusRing = RingEllipse(Brushes.White);
    private readonly DispatcherTimer _focusTick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _doneTimer = new();
    private DateTime _focusEndsAt;
    private TimeSpan _focusLength = DefaultFocus;
    private bool _focusRunning, _focusDone, _shown;

    public IslandHomePage(ClaudeStatus claude, Action togglePlayPause, Action openClaude)
    {
        _claude = claude;
        _togglePlayPause = togglePlayPause;

        // Every tile: a small label top left, something round or square top right, and a big value with a muted
        // line under it at the bottom.

        // Claude Code: a ring that fills by step around the Claude mark; a click opens the Claude page.
        _claudeValue = Text("0", 26, weight: FontWeights.SemiBold);
        _claudeLine = Text("jobs today", 11, Muted);
        _claudeBadge.Child = new Viewbox { Width = 13, Height = 13, Child = new Canvas { Width = 24, Height = 24, Children = { _claudeGlyph } } };
        var claudeCorner = new Grid
        {
            Width = 30, Height = 30, Margin = new Thickness(0, -2, -2, 0),
            Children = { RingEllipse(RingTrack, 30), _claudeRing, _claudeBadge },
        };
        _claudeTile = MakeTile("Claude Code", claudeCorner, new StackPanel { Children = { _claudeValue, _claudeLine } }, _claudeLine);
        _claudeTile.Frame.Cursor = System.Windows.Input.Cursors.Hand;
        _claudeTile.Frame.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;   // not the island's own click (that would open the lyrics)
            openClaude();
        };
        _claudeTick.Tick += (_, _) => ShowClaudeTime();
        _claude.Changed += ShowClaude;

        // Music: pause and artwork top right, so the title gets the tile's whole width at the bottom.
        _musicTitle = Text("—", 26, weight: FontWeights.SemiBold);
        _musicArtist = Text("Nothing playing", 11, Muted);
        _musicButton = RoundButton(_musicPlayIcon, 26, "Play or pause", _togglePlayPause);
        _musicButton.Margin = new Thickness(0, 0, 5, 0);
        _musicButton.VerticalAlignment = VerticalAlignment.Center;
        var musicCorner = new StackPanel { Orientation = Orientation.Horizontal, Children = { _musicButton, _musicArt } };
        _music = MakeTile("Music", musicCorner, new StackPanel { Children = { _musicTitle, _musicArtist } }, _musicArtist);

        // Focus: a 25-minute timer. A white start / stop button top right, with a ring around it that empties as
        // time passes. A click anywhere on the tile starts or stops it.
        _focusTime = Text("25:00", 26, weight: FontWeights.SemiBold);
        _focusStatus = Text("Ready to start", 11, Muted);
        var focusButton = new Grid
        {
            Width = 34, Height = 34,
            Children =
            {
                _focusRing,
                new Border
                {
                    Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = Brushes.White,
                    Child = new Viewbox { Width = 10, Height = 10, Child = new Canvas { Width = 24, Height = 24, Children = { _focusGlyph } } },
                },
            },
        };
        _focus = MakeTile("Focus", focusButton, new StackPanel { Children = { _focusTime, _focusStatus } }, _focusStatus);
        _focus.Frame.Cursor = System.Windows.Input.Cursors.Hand;
        _focus.Frame.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;   // not the island's own click (that would open the lyrics)
            ToggleFocus();
        };
        _focusTick.Tick += (_, _) => FocusTick();
        _doneTimer.Tick += (_, _) =>
        {
            _doneTimer.Stop();
            _focusDone = false;
            ShowFocus();
            RaisePillChanged();
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { _claudeTile.Frame, _music.Frame, _focus.Frame } };
        _music.Frame.Margin = new Thickness(Gap, 0, Gap, 0);
        _root.Children.Add(row);
        View = _root;

        ShowClaude();
        ShowFocus();
        SetMedia(MediaSessions.State.Nothing, null);
    }

    public override FrameworkElement View { get; }
    public override double Height => TileHeight;

    public override void Shown()
    {
        _shown = true;
        ShowClaude();
        if (_focusRunning) FocusTick();
        SyncTick();
    }

    public override void Hidden()
    {
        _shown = false;
        _claudeTick.Stop();
        SyncTick();
    }

    // Closed pill: the timer while it runs (whole minutes), or "Focus done" in green for a few seconds.
    public override PillInfo? Pill =>
        _focusDone ? new PillInfo(TimerIcon, Green, "Focus done")
        : _focusRunning ? new PillInfo(TimerIcon, Frozen.Brush(FocusGlow), $"{Math.Max(1, (int)Math.Ceiling((_focusEndsAt - DateTime.UtcNow).TotalMinutes))} min left")
        : null;

    // Called by the island whenever the media session changes (track, play state, artwork).
    public void SetMedia(MediaSessions.State m, ImageSource? art)
    {
        bool active = m.Active && !string.IsNullOrEmpty(m.Title);
        // Idle: a big dash like the other tiles' values. Playing: the title, smaller, across the whole tile.
        _musicTitle.Text = active ? m.Title : "—";
        _musicTitle.FontSize = active ? 14 : 26;
        _musicArtist.Text = active ? m.Artist : "Nothing playing";
        _musicButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _musicPlayIcon.Data = m.Playing ? PauseIcon : PlayIcon;
        string key = $"{m.App}|{m.Artist}|{m.Title}|{art?.GetHashCode()}";
        if (key != _artKey)
        {
            _artKey = key;
            _musicArt.Background = art is null
                ? new LinearGradientBrush(Color.FromRgb(0xFF, 0x6B, 0x8B), Color.FromRgb(0x7C, 0x6B, 0xFF), 45)
                : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
            _musicColor = art is BitmapSource b ? Dominant(b) : NoArtGlow;   // once per track
        }
        SetGlow(_music, active && m.Playing ? _musicColor : (Color?)null);
    }

    // ---------------- Claude Code ----------------

    private void ShowClaude()
    {
        var now = _claude.Current;
        var job = now.Job;
        bool lit = now.State != ClaudeState.Idle && job is not null;
        _claudeTick.Stop();
        switch (now.State)
        {
            case ClaudeState.Working when job is not null:
                _claudeValue.Text = ClaudeStatus.Elapsed(job);
                _claudeLine.Text = $"{ClaudeStatus.StepNames[Math.Clamp(job.Step, 0, 2)]} · step {Math.Clamp(job.Step, 0, 2) + 1} of 4";
                SetRing((Math.Clamp(job.Step, 0, 2) + 0.5) / 4);
                SetBadge(ClaudeIcon, Brushes.White, null);
                if (_shown) _claudeTick.Start();
                break;
            case ClaudeState.Finished or ClaudeState.Seen when job is not null:
                _claudeValue.Text = "Done";
                _claudeLine.Text = job.Task.Length > 0 ? job.Task : job.Project;
                SetRing(1);
                SetBadge(CheckIcon, Brushes.Black, Brushes.White);
                break;
            default:
                _claudeValue.Text = now.JobsToday.ToString(System.Globalization.CultureInfo.CurrentCulture);
                _claudeLine.Text = now.JobsToday == 1 ? "job today" : "jobs today";
                SetRing(0);
                SetBadge(ClaudeIcon, Brushes.White, null);
                break;
        }
        SetGlow(_claudeTile, !lit ? null : now.State switch
        {
            ClaudeState.Working => WorkingGlow,
            ClaudeState.Finished => FinishedGlow,
            _ => SeenGlow,
        });
    }

    private void ShowClaudeTime()
    {
        if (_claude.Current is { State: ClaudeState.Working, Job: ClaudeStatus.Job job }) _claudeValue.Text = ClaudeStatus.Elapsed(job);
    }

    private void SetRing(double fraction)
    {
        double circumference = Math.PI * (_claudeRing.Width - _claudeRing.StrokeThickness) / _claudeRing.StrokeThickness;
        _claudeRing.StrokeDashArray = new DoubleCollection { circumference * fraction, 1000 };
        _claudeRing.Opacity = fraction > 0 ? 1 : 0;
    }

    private void SetBadge(Geometry glyph, Brush stroke, Brush? fill)
    {
        _claudeGlyph.Data = glyph;
        _claudeGlyph.Stroke = stroke;
        _claudeBadge.Background = fill;
    }

    // ---------------- Focus timer ----------------

    // For the `--open island-focus` developer switch: starts a 5-second timer (running, then "Done").
    internal void StartFocusForTest()
    {
        _focusLength = TimeSpan.FromSeconds(5);
        ToggleFocus();
    }

    private void ToggleFocus()
    {
        _focusDone = false;
        _doneTimer.Stop();
        _focusRunning = !_focusRunning;
        if (!_focusRunning) _focusLength = DefaultFocus;
        if (_focusRunning) _focusEndsAt = DateTime.UtcNow + _focusLength;
        ShowFocus();
        SyncTick();
        RaisePillChanged();
    }

    // Seconds while the page shows; once a minute (for the pill's "N min left") while it doesn't.
    private void SyncTick()
    {
        _focusTick.Interval = _shown ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1);
        if (_focusRunning && !_focusTick.IsEnabled) _focusTick.Start();
        else if (!_focusRunning) _focusTick.Stop();
        if (_focusRunning && !_shown)
        {
            // Re-arm at the next whole minute left, so the pill changes when the minute does.
            var left = _focusEndsAt - DateTime.UtcNow;
            _focusTick.Stop();
            _focusTick.Interval = TimeSpan.FromMilliseconds(Math.Max(200, left.TotalMilliseconds % 60000 + 20));
            _focusTick.Start();
        }
    }

    private void FocusTick()
    {
        if (!_focusRunning) return;
        if (DateTime.UtcNow >= _focusEndsAt)
        {
            _focusRunning = false;
            _focusDone = true;
            _focusLength = DefaultFocus;
            _focusTick.Stop();
            _doneTimer.Interval = DoneShownFor;
            _doneTimer.Start();
            ShowFocus();
            RaisePillChanged();
            return;
        }
        if (_shown) ShowFocus();
        else
        {
            RaisePillChanged();
            SyncTick();
        }
    }

    private void ShowFocus()
    {
        var left = _focusRunning ? _focusEndsAt - DateTime.UtcNow : _focusLength;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        int seconds = (int)Math.Ceiling(left.TotalSeconds);
        _focusTime.Text = _focusDone ? "Done" : $"{seconds / 60:00}:{seconds % 60:00}";
        _focusStatus.Text = _focusDone ? "Take a break" : _focusRunning ? $"{(int)Math.Ceiling(left.TotalMinutes)} min left" : "Ready to start";
        // Ring: the part still to go, as a dash in stroke-width units (like the notch rings).
        double circumference = Math.PI * (_focusRing.Width - _focusRing.StrokeThickness) / _focusRing.StrokeThickness;
        double fraction = _focusRunning ? left.TotalSeconds / _focusLength.TotalSeconds : _focusDone ? 0 : 1;
        _focusRing.StrokeDashArray = new DoubleCollection { circumference * fraction, 1000 };
        _focusRing.Opacity = _focusRunning ? 1 : 0;
        _focusGlyph.Data = _focusRunning ? StopIcon : PlayIcon;
        SetGlow(_focus, _focusDone ? DoneGlow : _focusRunning ? FocusGlow : null);
    }

    // ---------------- Tiles and glow ----------------

    // A ring, started at 12 o'clock.
    private static Ellipse RingEllipse(Brush stroke, double size = 34) =>
        new() { Width = size, Height = size, StrokeThickness = 2.5, Stroke = stroke, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-90) };

    // Label top left, `corner` top right, `bottom` at the bottom; a dark base under a glow layer.
    private static GlowTile MakeTile(string label, FrameworkElement corner, FrameworkElement bottom, TextBlock line)
    {
        var glow = new Border { CornerRadius = new CornerRadius(Corner), Opacity = 0 };
        var title = Text(label, 12, Muted, FontWeights.Medium);
        title.VerticalAlignment = VerticalAlignment.Top;
        corner.HorizontalAlignment = HorizontalAlignment.Right;
        corner.VerticalAlignment = VerticalAlignment.Top;
        bottom.VerticalAlignment = VerticalAlignment.Bottom;
        var body = new Grid { Margin = new Thickness(12, 10, 12, 11), Children = { title, corner, bottom } };
        var frame = new Border
        {
            Width = TileWidth, Height = TileHeight,
            CornerRadius = new CornerRadius(Corner),
            Background = Frozen.Brush(Base),
            BorderThickness = new Thickness(1),
            BorderBrush = Frozen.Brush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            ClipToBounds = true,
            Child = new Grid { Children = { glow, body } },
        };
        return new GlowTile(glow, frame, title, line);
    }

    // A white circle with a black glyph, like the tile buttons.
    private static Button RoundButton(Path glyph, double size, string name, Action click)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.FindResource("Shell.DockTile"),
            Width = size, Height = size,
            Content = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = Brushes.White,
                Child = new Viewbox { Width = size * 0.42, Height = size * 0.42, Child = new Canvas { Width = 24, Height = 24, Children = { glyph } } },
            },
        };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    // Lights a tile with `color` (a gradient rising from the bottom and a tinted rim), or turns it off (null).
    // Fades once over 300 ms; does nothing if the tile already shows that state.
    private static void SetGlow(GlowTile tile, Color? color)
    {
        if (color is Color c)
        {
            if (tile.Glow.Tag is Color current && current == c && tile.Glow.Opacity > 0) return;
            tile.Glow.Tag = c;
            var gradient = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
            gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 0.0));
            gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0x55, c.R, c.G, c.B), 0.55));
            gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0xD9, c.R, c.G, c.B), 1.0));
            gradient.Freeze();
            tile.Glow.Background = gradient;
            tile.Glow.BorderThickness = new Thickness(1);
            tile.Glow.BorderBrush = Frozen.Brush(Color.FromArgb(0x80, c.R, c.G, c.B));
            tile.Label.Foreground = LitLabel;
            tile.Line.Foreground = Brushes.White;
            Fade(tile.Glow, 1);
        }
        else
        {
            if (tile.Glow.Tag is null) return;
            tile.Glow.Tag = null;
            tile.Label.Foreground = Muted;
            tile.Line.Foreground = Muted;
            Fade(tile.Glow, 0);
        }
    }

    private static void Fade(UIElement e, double to) =>
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    // The artwork's main color: the average of its saturated pixels (grey and near-black/white ones skipped), then
    // brightened only as far as white text stays readable on it. A 16×16 copy is enough, and it runs once per track.
    private static Color Dominant(BitmapSource art)
    {
        try
        {
            var small = new FormatConvertedBitmap(new TransformedBitmap(art, new ScaleTransform(16.0 / art.PixelWidth, 16.0 / art.PixelHeight)), PixelFormats.Bgra32, null, 0);
            var px = new byte[small.PixelWidth * small.PixelHeight * 4];
            small.CopyPixels(px, small.PixelWidth * 4, 0);
            double r = 0, g = 0, b = 0, weight = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                int max = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])), min = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
                double sat = max == 0 ? 0 : (max - min) / (double)max;
                if (max < 40 || sat < 0.2) continue;
                double w = sat * max;
                b += px[i] * w; g += px[i + 1] * w; r += px[i + 2] * w; weight += w;
            }
            if (weight == 0) return GreyGlow;
            r /= weight; g /= weight; b /= weight;
            double scale = 200 / Math.Max(r, Math.Max(g, b));   // same hue, at a fixed strength
            r *= scale; g *= scale; b *= scale;
            double luma = 0.299 * r + 0.587 * g + 0.114 * b;
            if (luma > 110) { double dim = 110 / luma; r *= dim; g *= dim; b *= dim; }   // yellows and greens read brighter
            return Color.FromRgb((byte)r, (byte)g, (byte)b);
        }
        catch (Exception)
        {
            return GreyGlow;
        }
    }

    public override void Dispose()
    {
        _focusTick.Stop();
        _doneTimer.Stop();
        _claudeTick.Stop();
        _claude.Changed -= ShowClaude;
    }
}
