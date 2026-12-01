using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MacShell.Core;
using MacShell.Native;
using MacShell.Themes;

namespace MacShell.Bar;

// The settings panel (logo menu / tray > Settings…): the everyday config.json keys as switches, choices and
// steppers. Every change is written to config.json at once (Core/ConfigEditor) and the normal hot reload applies it,
// so the panel and a hand edit of the file work the same way. Keys it doesn't show (colors, widgets, pinned apps)
// are left as they are; "Open config.json" is there for those.
//
// A normal window (in Alt+Tab, takes focus), black like the menus, built in code like the island pages.
// Only one is open at a time: Settings… again brings it to the front.
internal sealed class SettingsWindow : Window
{
    private static readonly SolidColorBrush Muted = Frozen.Brush(Color.FromRgb(0x9A, 0x9A, 0xA2));
    private static readonly SolidColorBrush Card = Frozen.Brush(Color.FromRgb(0x16, 0x16, 0x18));
    private static readonly SolidColorBrush Field = Frozen.Brush(Color.FromRgb(0x26, 0x26, 0x2A));
    private static readonly SolidColorBrush Selected = Frozen.Brush(Color.FromRgb(0x48, 0x48, 0x4E));
    private static readonly SolidColorBrush Off = Frozen.Brush(Color.FromRgb(0x3A, 0x3A, 0x3E));
    private static readonly SolidColorBrush On = Frozen.Brush(Color.FromRgb(0x34, 0xC7, 0x59));
    private static readonly SolidColorBrush Error = Frozen.Brush(Color.FromRgb(0xFF, 0x45, 0x3A));
    private static readonly SolidColorBrush Divider = Frozen.Brush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));

    private static SettingsWindow? _open;

    private readonly ConfigService _config;
    private readonly AppCommands _commands;
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };

    // Opens the panel, or brings the open one to the front.
    public static void ShowOrActivate(ConfigService config, AppCommands commands)
    {
        if (_open is null)
        {
            _open = new SettingsWindow(config, commands);
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    private SettingsWindow(ConfigService config, AppCommands commands)
    {
        _config = config;
        _commands = commands;
        Title = "MacShell Settings";
        Width = 520;
        Height = 660;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        Background = Brushes.Black;
        Foreground = Brushes.White;
        // Black in both themes, like the menus: these override the theme colors the shared button styles use.
        Resources[ThemeKeys.PanelFill] = Frozen.Brush(Colors.Black);
        Resources[ThemeKeys.Foreground] = Frozen.Brush(Colors.White);
        Resources[ThemeKeys.Muted] = Muted;
        Resources[ThemeKeys.Hairline] = Frozen.Brush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        Resources[ThemeKeys.Pressed] = Frozen.Brush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        SetResourceReference(FontFamilyProperty, ThemeKeys.FontFamily);
        FontSize = 13;

        // Black with Windows 11's rounded corners and shadow, like the menus (no blur).
        SourceInitialized += (_, _) =>
        {
            Backdrop.Prepare(this, roundedCorners: true);
            Backdrop.Apply(this, Colors.Black, blur: false, dark: true);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox) Close();
        };

        Content = Build(config.Current);
    }

    private FrameworkElement Build(AppConfig c)
    {
        // Header: title (drag the window by it) and a close button.
        var close = new Button
        {
            Style = (Style)Application.Current.FindResource("Shell.IconButton"),
            Content = new TextBlock { Text = "✕", FontSize = 13, Foreground = Muted },
            Width = 30, Height = 30,
            ToolTip = null,
        };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        var header = new DockPanel
        {
            Background = Brushes.Transparent,   // the whole strip drags the window
            Margin = new Thickness(24, 16, 14, 6),
            Children =
            {
                close,
                new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "Settings", FontSize = 22, FontWeight = FontWeights.SemiBold },
                        new TextBlock { Text = "Changes apply right away and are saved to config.json.", FontSize = 11, Foreground = Muted, Margin = new Thickness(0, 2, 0, 0) },
                    },
                },
            },
        };
        header.MouseLeftButtonDown += (_, _) => DragMove();
        DockPanel.SetDock(header, Dock.Top);

        var sections = new StackPanel { Margin = new Thickness(20, 8, 20, 12) };

        sections.Children.Add(Section("Appearance",
            Row("Theme", "Light or dark, or follow Windows.",
                Choice(["Auto", "Dark", "Light"], ["auto", "dark", "light"], c.Theme.ToString().ToLowerInvariant(), v => Save(("theme", v)))),
            Row("Menu bar height", null,
                Stepper(c.Bar.Height, 20, 64, 2, v => Save(("bar.height", v)))),
            Row("Menu bar on", null,
                Choice(["Main screen", "All screens"], ["primary", "all"], c.Bar.Monitors.ToString().ToLowerInvariant(), v => Save(("bar.monitors", v))))));

        sections.Children.Add(Section("Dock",
            Row("Show the dock", "The macOS-style dock. Off = the Windows taskbar.",
                Toggle(c.Dock.Enabled, v => Save(("dock.enabled", v)))),
            Row("Style", null,
                Choice(["Glass", "Black"], ["glass", "black"], c.Dock.Style, v => Save(("dock.style", v)))),
            Row("Hide automatically", "Slides away; touch the bottom edge to bring it back.",
                Toggle(c.Dock.AutoHide, v => Save(("dock.autoHide", v)))),
            Row("Icon size", null,
                // The magnified size follows (+14, like the default 40 → 54), so it never falls below the icon size.
                Stepper(c.Dock.TileSize, 32, 96, 4, v => Save(("dock.tileSize", v), ("dock.magnifiedSize", Math.Min(128, v + 14))))),
            Row("Win+1 … Win+9", "Open the Nth app in the dock.",
                Toggle(c.Dock.NumberShortcuts, v => Save(("dock.numberShortcuts", v)))),
            Row("Hide the Windows taskbar", "While the dock shows.",
                Toggle(c.Dock.HideTaskbar, v => Save(("dock.hideTaskbar", v))))));

        sections.Children.Add(Section("Windows taskbar",
            Row("Glass", "Used when the dock is off. Loads a small add-on into Explorer.",
                Toggle(c.Taskbar.Glass, v => Save(("taskbar.glass", v)))),
            Row("Blur", "Frosted is the most reliable.",
                Choice(["Frosted", "Light", "Clear"], ["frosted", "light", "none"], c.Taskbar.Blur, v => Save(("taskbar.blur", v))))));

        sections.Children.Add(Section("Island",
            Row("Show the island", "The black pill in the middle of the menu bar.",
                Toggle(c.Island.Enabled, v => Save(("island.enabled", v)))),
            Row("Ctrl+Alt+T", "Opens the island on Home.",
                Toggle(c.Island.Shortcut, v => Save(("island.shortcut", v)))),
            Row("Weather city", "Empty = no weather.",
                TextField(c.Island.WeatherCity, v => Save(("island.weatherCity", v))))));

        sections.Children.Add(Section("Notch",
            Row("Show the notch", "System rings on the right edge.",
                Toggle(c.Notch.Enabled, v => Save(("notch.enabled", v)))),
            Row("Slim when resting", "A thin sliver until you hover it.",
                Toggle(c.Notch.Compact, v => Save(("notch.compact", v))))));

        var openFile = PushButton("Open config.json", () =>
        {
            try { Process.Start(new ProcessStartInfo(_config.FilePath) { UseShellExecute = true }); }
            catch (Exception ex) { ShowStatus(ex.Message, error: true); }
        });
        var reload = PushButton("Reload", _commands.Reload);
        reload.Margin = new Thickness(8, 0, 0, 0);
        sections.Children.Add(Section("General",
            Row("Start with Windows", null,
                Toggle(_commands.StartWithWindows, v => _commands.StartWithWindows = v)),
            Row("Everything else", "Colors, menu bar items, pinned apps.",
                new StackPanel { Orientation = Orientation.Horizontal, Children = { openFile, reload } })));

        _status.Margin = new Thickness(24, 0, 24, 14);
        DockPanel.SetDock(_status, Dock.Bottom);

        // The scroll bar stays hidden (WPF's default one is light grey); the wheel and touchpad still scroll.
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = sections };
        return new DockPanel { Children = { header, _status, scroll } };
    }

    // Writes the keys (dotted paths) to config.json; the hot reload applies them ~300 ms later.
    private void Save(params (string Key, object Value)[] changes)
    {
        var nodes = changes.Select(c => (c.Key, c.Value switch
        {
            bool b => (JsonNode?)JsonValue.Create(b),
            double d => JsonValue.Create(d),
            _ => JsonValue.Create(c.Value.ToString()),
        })).ToArray();
        if (ConfigEditor.Set(_config.FilePath, nodes) is string error) ShowStatus("Couldn't save: " + error, error: true);
        else ShowStatus("Saved.", error: false);
    }

    private void ShowStatus(string text, bool error)
    {
        _status.Text = text;
        _status.Foreground = error ? Error : Muted;
    }

    // ---------------- Building blocks ----------------

    private static FrameworkElement Section(string title, params FrameworkElement[] rows)
    {
        var list = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) list.Children.Add(new Border { Height = 1, Background = Divider, Margin = new Thickness(14, 0, 14, 0) });
            list.Children.Add(rows[i]);
        }
        return new StackPanel
        {
            Margin = new Thickness(0, 10, 0, 0),
            Children =
            {
                new TextBlock { Text = title.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Muted, Margin = new Thickness(6, 0, 0, 6) },
                new Border { Background = Card, CornerRadius = new CornerRadius(12), Child = list },
            },
        };
    }

    // Label (and an optional muted hint under it) on the left, the control on the right.
    private static FrameworkElement Row(string label, string? hint, FrameworkElement control)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = label } } };
        if (hint is not null)
            text.Children.Add(new TextBlock { Text = hint, FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        return new DockPanel { Margin = new Thickness(14, 10, 14, 10), MinHeight = 28, Children = { control, text } };
    }

    // An iOS-style switch: green with the knob on the right when on.
    private static FrameworkElement Toggle(bool value, Action<bool> changed)
    {
        var knob = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Brushes.White, Margin = new Thickness(2) };
        var track = new Border { Width = 40, Height = 22, CornerRadius = new CornerRadius(11), Cursor = Cursors.Hand, Child = knob };
        void Show()
        {
            track.Background = value ? On : Off;
            knob.HorizontalAlignment = value ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        track.MouseLeftButtonUp += (_, _) =>
        {
            value = !value;
            Show();
            changed(value);
        };
        Show();
        return track;
    }

    // A segmented control: one of several labels, the chosen one lighter.
    private static FrameworkElement Choice(string[] labels, string[] values, string current, Action<string> changed)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var items = new List<Border>();
        void Show()
        {
            for (int i = 0; i < items.Count; i++)
                items[i].Background = values[i].Equals(current, StringComparison.OrdinalIgnoreCase) ? Selected : Brushes.Transparent;
        }
        for (int i = 0; i < labels.Length; i++)
        {
            string value = values[i];
            var item = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 4), Cursor = Cursors.Hand,
                Child = new TextBlock { Text = labels[i], FontSize = 12 },
            };
            item.MouseLeftButtonUp += (_, _) =>
            {
                if (value.Equals(current, StringComparison.OrdinalIgnoreCase)) return;
                current = value;
                Show();
                changed(value);
            };
            items.Add(item);
            row.Children.Add(item);
        }
        Show();
        return new Border { Background = Field, CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Child = row };
    }

    // − value + within [min, max]. Saves 400 ms after the last click, so tapping + five times rebuilds the dock once.
    private static FrameworkElement Stepper(double value, double min, double max, double step, Action<double> changed)
    {
        var text = new TextBlock { Width = 40, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Medium };
        var save = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        save.Tick += (_, _) =>
        {
            save.Stop();
            changed(value);
        };
        void Show() => text.Text = value.ToString("0");
        Border Button(string glyph, double delta)
        {
            var b = new Border
            {
                Width = 28, Height = 26, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                Child = new TextBlock { Text = glyph, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            b.MouseEnter += (_, _) => b.Background = Selected;
            b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            b.MouseLeftButtonUp += (_, _) =>
            {
                double next = Math.Clamp(value + delta, min, max);
                if (next == value) return;
                value = next;
                Show();
                save.Stop();
                save.Start();
            };
            return b;
        }
        Show();
        return new Border
        {
            Background = Field, CornerRadius = new CornerRadius(8), Padding = new Thickness(2),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { Button("−", -step), text, Button("+", step) } },
        };
    }

    // A text box that saves on Enter or when it loses focus (not on every key: each save rebuilds the island).
    private static FrameworkElement TextField(string value, Action<string> changed)
    {
        var box = new TextBox
        {
            Text = value, Width = 170, Padding = new Thickness(8, 5, 8, 5), BorderThickness = new Thickness(0),
            Background = Field, Foreground = Brushes.White, CaretBrush = Brushes.White, FontSize = 13,
        };
        void Commit()
        {
            string text = box.Text.Trim();
            if (text == value) return;
            value = text;
            changed(text);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit();
            else if (e.Key == Key.Escape) box.Text = value;
        };
        box.LostKeyboardFocus += (_, _) => Commit();
        return new Border { CornerRadius = new CornerRadius(8), Background = Field, Child = box };
    }

    private static Button PushButton(string text, Action click)
    {
        var button = new Button { Style = (Style)Application.Current.FindResource("Shell.PushButton"), Content = text };
        button.Click += (_, _) => click();
        return button;
    }
}
