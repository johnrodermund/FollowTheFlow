using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using FlowTray.Core;

namespace FlowTray;

static class Ink
{
    public static readonly Brush Model = Hex("#4C8DF6");
    public static readonly Brush Tool = Hex("#2BB3A3");
    public static readonly Brush Agents = Hex("#C26DBC");
    // the agents' own work in two shades of their colour: light for the model, dark for tools
    public static readonly Brush AgentModel = Hex("#DD9BD8");
    public static readonly Brush AgentTool = Hex("#94418F");

    public static Brush OfShare(string kind) => kind switch
    {
        "agentModel" => AgentModel,
        "agentTool" => AgentTool,
        _ => Of(kind),
    };
    public static readonly Brush You = Hex("#F29D38");
    public static readonly Brush Idle = Hex("#8A8F98");
    public static readonly Brush Bad = Hex("#E5534B");
    public static readonly Brush Track = Hex("#338A8F98");

    /// <summary>Kinds of program in the memory bar: apart from the phase colours.</summary>
    public static Brush Kind(string kind) => kind switch
    {
        "Claude" => Hex("#A78BFA"),
        "Docker" => Hex("#38BDF8"),
        "Browsers" => Hex("#F472B6"),
        "Java" => Hex("#FBBF24"),
        "Windows" => Hex("#94A3B8"),
        _ => Hex("#5B6170"),
    };

    public static Brush Of(string phase) => phase switch { "model" => Model, "tool" => Tool, "agents" => Agents, "you" => You, _ => Idle };

    /// <summary>The window's own backing, to go with the system's light or dark controls.</summary>
    public static Brush Back => IsDark ? Hex("#202020") : Hex("#F3F3F3");

    static bool IsDark
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
    }

    static Brush Hex(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

/// <summary>
/// A part that folds: a header line with a chevron, the content under it. The
/// theme's own Expander is roomier than this small window can spare.
/// </summary>
sealed class Fold : StackPanel
{
    readonly TextBlock _chevron = new() { Width = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, FontSize = 10 };
    readonly ContentControl _body = new();
    bool _isOpen;

    public Border Head { get; }
    /// <summary>Raised when the person opens or folds it.</summary>
    public event Action<bool>? Toggled;

    public Fold(UIElement header, bool isOpen, Thickness headPadding, Brush? headBack = null, Thickness bodyMargin = default)
    {
        _body.Margin = bodyMargin;
        Background = Brushes.Transparent; // answers the mouse everywhere, for dropping onto
        var line = new DockPanel();
        DockPanel.SetDock(_chevron, Dock.Left);
        line.Children.Add(_chevron);
        line.Children.Add(header);
        Head = new Border { Child = line, Padding = headPadding, Background = headBack ?? Brushes.Transparent, CornerRadius = new CornerRadius(4), Cursor = Cursors.Hand };
        Head.MouseLeftButtonUp += (_, e) =>
        {
            IsOpen = !IsOpen;
            Toggled?.Invoke(IsOpen);
            e.Handled = true;
        };
        Children.Add(Head);
        Children.Add(_body);
        IsOpen = isOpen;
    }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            _chevron.Text = value ? "▾" : "▸";
            _body.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public object? Body
    {
        get => _body.Content;
        set => _body.Content = value;
    }
}

/// <summary>
/// The popup: plan usage in its header, then sections that fold and can be
/// dragged into another order, redrawn from each View. It resizes from its
/// edges and remembers where it was put. It stays above other windows while
/// the person works elsewhere, and drops behind the window in front only when
/// that window is in the same part of the screen ("Always on top" keeps it
/// above that one too).
/// </summary>
public sealed class FlowWindow : Window
{
    const int ChartDays = 35;
    const int MaxPips = 12;
    const double DefaultWidth = 320; // at zoom 1
    public const double MinZoom = 0.8, MaxZoom = 2.0, DefaultZoom = 1.15;
    static readonly string[] SectionKeys = ["sessions", "memory", "history"];

    readonly Settings _settings;
    readonly StackPanel _body = new() { Margin = new Thickness(8, 0, 8, 8) };
    readonly TextBlock _headline = new() { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 8, 4), Visibility = Visibility.Collapsed };
    readonly StackPanel _limits = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    readonly ToggleButton _pin = new() { Content = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 4, 0) };
    // Folded projects and opened session rows: kept for this run only, since sessions come and go.
    readonly HashSet<string> _foldedGroups = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _openSessions = new();
    bool _isMoved;
    // The folding parts are made once and kept: a redraw only changes what is
    // inside them. Making them anew every refresh replayed their opening
    // animation and lost a click that landed mid-refresh.
    readonly Dictionary<string, Fold> _sections = new();
    readonly Dictionary<string, TextBlock> _summaries = new();
    readonly Dictionary<string, (Fold Ex, Grid Head, StackPanel Rows)> _groups = new(StringComparer.OrdinalIgnoreCase);
    readonly ScaleTransform _zoom = new(1, 1);
    readonly StackPanel _notices = new();
    readonly StackPanel _groupList = new();
    // a section header pressed and maybe about to be dragged
    (string Key, Point At)? _press;

    /// <summary>True while it sits behind the window in front, which is in the same part of the screen.</summary>
    public bool IsCovered { get; private set; }

    public FlowWindow(Settings settings)
    {
        _settings = settings;
        Title = "Claude Flow";
        FontSize = 11.5;
        settings.Zoom = Math.Clamp(settings.Zoom, MinZoom, MaxZoom);
        _zoom.ScaleX = _zoom.ScaleY = settings.Zoom;
        Width = settings.Width ?? DefaultWidth * settings.Zoom;
        MinWidth = 260;
        MinHeight = 120;
        if (settings.Height is double h) Height = h;
        else SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height * 0.95);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        Background = Ink.Back;

        if (settings.Left is double l && settings.Top is double t && IsOnScreen(l, t))
        {
            Left = l;
            Top = t;
            _isMoved = true;
        }

        var title = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 0, 6) };
        title.Children.Add(new TextBlock { Text = "Claude Flow", FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(_limits);

        var close = new Button { Content = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Padding = new Thickness(6, 3, 6, 3), ToolTip = "Hide (the tray icon stays)" };
        close.Click += (_, _) => HideNow();
        _pin.IsChecked = settings.AlwaysOnTop;
        _pin.ToolTip = "Always on top: stay above every window, even one in the same part of the screen";
        _pin.Click += (_, _) => SetAlwaysOnTop(_pin.IsChecked == true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 6, 4) };
        buttons.Children.Add(_pin);
        buttons.Children.Add(close);

        var bar = new DockPanel { Background = Brushes.Transparent };
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(title);
        var header = new StackPanel { Background = Brushes.Transparent };
        header.Children.Add(bar);
        header.Children.Add(_headline);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.ClickCount == 2)
            {
                // a double click sends it back to its corner, as tall as its content
                _isMoved = false;
                _settings.Left = _settings.Top = _settings.Height = null;
                _settings.Save();
                SizeToContent = SizeToContent.Height;
                Place();
                return;
            }
            DragMove(); // the move is saved when it ends (WM_EXITSIZEMOVE)
            Restack();
        };

        _body.Children.Add(_notices);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
        var root = new DockPanel { LayoutTransform = _zoom }; // the whole popup scales, text and bars alike
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(scroll);
        Content = new Border { BorderBrush = Ink.Idle, BorderThickness = new Thickness(1), Child = root };

        // kept in its corner as it grows, except while the person drags an edge: that would fight the drag
        SizeChanged += (_, _) => { if (!_isMoved && _sizeMoveFrom is null) Place(); };
        // no maximising a popup: it has no button to come back from it
        StateChanged += (_, _) => { if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; };
        Activated += (_, _) => RestackSoon();
        Closing += (_, e) => { e.Cancel = true; HideNow(); }; // Alt+F4 hides; Exit is in the tray menu
        // Ctrl + wheel, or Ctrl + plus / minus / 0, sets the size
        PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            Zoom(_settings.Zoom + (e.Delta > 0 ? 0.1 : -0.1));
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            double? to = e.Key switch
            {
                Key.OemPlus or Key.Add => _settings.Zoom + 0.1,
                Key.OemMinus or Key.Subtract => _settings.Zoom - 0.1,
                Key.D0 or Key.NumPad0 => DefaultZoom,
                _ => null,
            };
            if (to is not double z) return;
            Zoom(z);
            e.Handled = true;
        };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMessage);
    }

    // where the window was when the person began moving or resizing it
    Rect? _sizeMoveFrom;

    /// <summary>
    /// A move or resize by the person: a move keeps where it went; a resize
    /// keeps the width, and the height only when that changed (else it goes
    /// back to sizing to its content). A window in its corner stays there.
    /// </summary>
    IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        const int SysCommand = 0x0112, Maximize = 0xF030, EnterSizeMove = 0x0231, ExitSizeMove = 0x0232;
        switch (msg)
        {
            case SysCommand when ((int)w & 0xFFF0) == Maximize:
                handled = true;
                break;
            case EnterSizeMove:
                _sizeMoveFrom = new Rect(Left, Top, ActualWidth, ActualHeight);
                break;
            case ExitSizeMove when _sizeMoveFrom is Rect from:
                _sizeMoveFrom = null;
                if (WindowState != WindowState.Normal) break;
                var resized = Math.Abs(ActualWidth - from.Width) >= 1 || Math.Abs(ActualHeight - from.Height) >= 1;
                if (resized)
                {
                    _settings.Width = ActualWidth;
                    if (Math.Abs(ActualHeight - from.Height) >= 1)
                    {
                        _settings.Height = ActualHeight;
                    }
                    else
                    {
                        _settings.Height = null;
                        SizeToContent = SizeToContent.Height;
                    }
                }
                else if (Math.Abs(Left - from.Left) >= 1 || Math.Abs(Top - from.Top) >= 1)
                {
                    _isMoved = true;
                }
                if (_isMoved)
                {
                    _settings.Left = Left;
                    _settings.Top = Top;
                }
                else
                {
                    Place(); // resized in its corner: back against it
                }
                _settings.Save();
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>Sets how large the popup draws; the window widens or narrows with it, so rows keep their room.</summary>
    public void Zoom(double zoom)
    {
        var z = Math.Round(Math.Clamp(zoom, MinZoom, MaxZoom), 2);
        if (z == _settings.Zoom) return;
        var right = Left + ActualWidth;
        Width = Math.Max(MinWidth, ActualWidth * z / _settings.Zoom);
        if (_isMoved) Left = right - Width; // grows to the left, as it sits by the right edge
        _settings.Zoom = z;
        _zoom.ScaleX = _zoom.ScaleY = z;
        _settings.Width = Width;
        _settings.Save();
    }

    /// <summary>Whether the header's left end would be on a real screen (not in a gap between screens of different sizes).</summary>
    static bool IsOnScreen(double left, double top)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var primary = System.Windows.Forms.Screen.PrimaryScreen;
        // the screens come in pixels; the window's place is in WPF's own units
        var scale = primary is null ? 1 : primary.Bounds.Width / SystemParameters.PrimaryScreenWidth;
        var areas = screens.Select(s => (s.WorkingArea.Left / scale, s.WorkingArea.Top / scale, s.WorkingArea.Right / scale, s.WorkingArea.Bottom / scale));
        return Area.OnAnyScreen(left + 40, top + 10, areas);
    }

    /// <summary>For a picture: every session row opened, as if clicked.</summary>
    public bool OpenAll { get; set; }

    /// <summary>For a picture of the whole window: default width, as tall as its content, however long.</summary>
    public void Unbound()
    {
        MaxHeight = double.PositiveInfinity;
        Width = DefaultWidth * _settings.Zoom;
        SizeToContent = SizeToContent.Height;
        _isMoved = false;
    }

    public void SetAlwaysOnTop(bool on)
    {
        _settings.AlwaysOnTop = on;
        _settings.Save();
        _pin.IsChecked = on;
        Restack();
    }

    /// <param name="activate">False to open without taking the keyboard, as at startup.</param>
    public void ShowNow(bool activate = true)
    {
        ShowActivated = activate;
        Show();
        if (!_isMoved) Place();
        if (activate) Activate();
        RestackSoon();
        Remember(true);
    }

    // After the window has been laid out: asking Windows to restack it while it
    // is still being shown made it take the size of the not-yet-sized window.
    void RestackSoon() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, Restack);

    public void HideNow()
    {
        Hide();
        IsCovered = false;
        Remember(false);
    }

    void Remember(bool isOpen)
    {
        if (_settings.IsOpen == isOpen) return;
        _settings.IsOpen = isOpen;
        _settings.Save();
    }

    /// <summary>
    /// Puts the window where it belongs among the others: above them all, or,
    /// when the window in front shares its part of the screen, right behind
    /// that one. Called when the window in front changes and on every refresh.
    /// </summary>
    public void Restack()
    {
        if (!IsVisible || !IsLoaded) return;
        var me = new WindowInteropHelper(this).Handle;
        if (me == IntPtr.Zero) return;
        var front = Native.GetForegroundWindow();
        IsCovered = !_settings.AlwaysOnTop && front != IntPtr.Zero && front != me && Native.SharesArea(me, front);
        if (IsCovered)
        {
            Native.SetWindowPos(me, Native.NotTopmost, 0, 0, 0, 0, Native.KeepPlace);
            Native.SetWindowPos(me, front, 0, 0, 0, 0, Native.KeepPlace); // right behind it
        }
        else
        {
            Native.SetWindowPos(me, Native.Topmost, 0, 0, 0, 0, Native.KeepPlace);
        }
    }

    /// <summary>Bottom right of the work area, above the tray.</summary>
    void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
    }

    // ---- drawing ----

    public void Render(View v)
    {
        var need = v.NeedYou.Count > 0;
        _headline.Text = v.Headline;
        _headline.Foreground = need ? Ink.You : Ink.Idle;
        _headline.Visibility = need || v.IsMissing ? Visibility.Visible : Visibility.Collapsed;
        Limits(v);
        _notices.Children.Clear();

        if (v.IsMissing)
        {
            _notices.Children.Add(Txt("No data from the Follow the Flow add-on yet. It appears once a Claude session with the add-on is running.", wrap: true, dim: true));
            foreach (var ex in _sections.Values) ex.Visibility = Visibility.Collapsed;
            return;
        }
        if (v.Advice is not null) _notices.Children.Add(Txt(v.Advice, brush: Ink.Bad, wrap: true, bottom: 4));

        Sessions(v);
        Memory(v);
        History(v);
        Arrange();
    }

    /// <summary>The plan limits in the header: "5h 42%" with a short bar each; resets and pace on hover.</summary>
    void Limits(View v)
    {
        _limits.Children.Clear();
        foreach (var (l, p) in v.Limits)
        {
            var name = l.Kind switch { "five_hour" => "5h", "seven_day" => "Wk", _ => Fmt.LimitName(l.Kind) };
            var tip = $"{Fmt.LimitName(l.Kind)} limit: {l.PercentUsed.ToString("0.#", CultureInfo.InvariantCulture)}% used";
            if (Calc.ParseTime(l.ResetsAt) is long at) tip += $", resets {Fmt.Clock(at, v.Today)}";
            if (p is not null) tip += $"\npace {Fmt.PaceRate(l.Kind, p.PerHour)}";
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 0), Background = Brushes.Transparent, ToolTip = tip };
            item.Children.Add(new TextBlock { Text = $"{name} {Math.Round(l.PercentUsed)}%", Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center });
            var bar = Bar([l.PercentUsed, Math.Max(0, 100 - l.PercentUsed)], [Ink.Model, Ink.Track], 4);
            ((FrameworkElement)bar).Width = 32;
            ((FrameworkElement)bar).Margin = new Thickness(5, 1, 0, 0);
            ((FrameworkElement)bar).VerticalAlignment = VerticalAlignment.Center;
            item.Children.Add(bar);
            _limits.Children.Add(item);
        }
    }

    void Sessions(View v)
    {
        var groups = Calc.Groups(v.Snap.Cards, v.Now);
        foreach (var gone in _groups.Keys.Except(groups.Select(g => g.Project), StringComparer.OrdinalIgnoreCase).ToList())
        {
            _groups.Remove(gone);
            _foldedGroups.Remove(gone);
        }
        _openSessions.IntersectWith(v.Snap.Cards.Select(c => c.Id));
        if (OpenAll) _openSessions.UnionWith(v.Snap.Cards.Select(c => c.Id));
        // the list itself is touched only when a project comes, goes or changes place
        var shown = _groupList.Children.OfType<Fold>().Select(e => (string)e.Tag).ToList();
        var wanted = groups.Select(g => g.Project).ToList();
        if (!shown.SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase) || _groupList.Children.Count == 0)
        {
            _groupList.Children.Clear();
            if (groups.Count == 0) _groupList.Children.Add(Txt("No sessions reporting.", dim: true));
            foreach (var g in groups) _groupList.Children.Add(GroupPart(g.Project).Ex);
        }
        foreach (var g in groups) Group(v, g);

        var working = v.Snap.Cards.Count(c => c.Phase is "model" or "tool" or "agents");
        var summary = $"{v.Snap.Cards.Count} open · {working} working";
        if (v.NeedYou.Count > 0) summary += $" · {v.NeedYou.Count} need you";
        Section("sessions", "Sessions", summary, _groupList);
    }

    (Fold Ex, Grid Head, StackPanel Rows) GroupPart(string project)
    {
        if (_groups.TryGetValue(project, out var part)) return part;
        var head = new Grid();
        var rows = new StackPanel { Margin = new Thickness(12, 0, 0, 2) };
        var ex = new Fold(head, !_foldedGroups.Contains(project), new Thickness(0, 2, 2, 1)) { Tag = project, Margin = new Thickness(0, 0, 0, 1) };
        ex.Body = rows;
        ex.Toggled += open => { if (open) _foldedGroups.Remove(project); else _foldedGroups.Add(project); };
        return _groups[project] = (ex, head, rows);
    }

    /// <summary>A project's header (name, count, its sessions' split) and one row per session under it.</summary>
    void Group(View v, ProjectGroup g)
    {
        var (_, head, rows) = GroupPart(g.Project);
        head.Children.Clear();
        head.RowDefinitions.Clear();
        head.RowDefinitions.Add(new RowDefinition());
        head.RowDefinitions.Add(new RowDefinition());

        // the name, then its shares (0% left out); the shares go under the name when they don't fit beside it
        var line = new WrapPanel();
        var name = new TextBlock { Margin = new Thickness(0, 0, 4, 0) };
        name.Inlines.Add(new System.Windows.Documents.Run(g.Project) { FontWeight = FontWeights.SemiBold });
        name.Inlines.Add(new System.Windows.Documents.Run($"  {g.Cards.Count}") { Foreground = Ink.Idle });
        line.Children.Add(name);
        var figures = new WrapPanel { Margin = new Thickness(-8, 0, 0, 0) };
        foreach (var s in Calc.Shares(g.Spent) ?? [])
            figures.Children.Add(Pct(Calc.ShareName(s.Kind), s.Pct, Ink.OfShare(s.Kind)));
        line.Children.Add(figures);
        head.Children.Add(line);
        var bar = SplitBar(g.Spent, height: 3, top: 2);
        Grid.SetRow(bar, 1);
        head.Children.Add(bar);

        rows.Children.Clear();
        for (var i = 0; i < g.Cards.Count; i++) rows.Children.Add(SessionRow(v, g.Cards[i], g.Cards.Count > 1 ? i : -1));
    }

    static UIElement Pct(string name, int pct, Brush brush)
    {
        var t = new TextBlock { Margin = new Thickness(8, 0, 0, 0) };
        t.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = brush, FontSize = 9 });
        t.Inlines.Add(new System.Windows.Documents.Run($"{name} {pct}%") { Foreground = Ink.Idle });
        return t;
    }

    /// <summary>
    /// One line per session: phase dot, name, what it is doing, its steps
    /// (the current one marked in the phase's colour), context. A click opens
    /// the rest underneath.
    /// </summary>
    UIElement SessionRow(View v, Card c, int index)
    {
        var steps = Calc.StepsOf(c);
        var phaseInk = Ink.Of(c.Phase);
        var grid = new Grid { Margin = new Thickness(2, 1, 0, 1) };
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        void put(UIElement e, int col) { Grid.SetColumn(e, col); grid.Children.Add(e); }

        put(new Ellipse { Width = 8, Height = 8, Fill = phaseInk, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }, 0);
        put(new TextBlock { Text = Calc.Label(c, index), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) }, 1);
        var activity = c.Phase == "you" ? $"needs you: {c.WaitingFor ?? "input"}" : OneLine(c.Activity);
        var doing = new TextBlock
        {
            Text = $"{activity} · {Fmt.Mins(v.Now - c.Since)}",
            Opacity = c.Phase == "you" ? 1 : 0.7,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = c.Activity,
        };
        if (c.Phase == "you") doing.Foreground = Ink.You; // otherwise the theme's own text colour
        put(doing, 2);
        if (steps is not null) put(Pips(c.Tasks, steps, phaseInk), 3);
        if (c.ContextPercent is double ctx)
        {
            var t = new TextBlock { Text = $"ctx {Math.Round(ctx)}%", Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0), ToolTip = ContextText(c) };
            if (ctx >= 80) t.Foreground = Ink.You;
            put(t, 4);
        }

        var box = new StackPanel();
        var row = new Border { Child = grid, Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = null };
        box.Children.Add(row);
        var detail = Detail(v, c, steps);
        detail.Visibility = _openSessions.Contains(c.Id) ? Visibility.Visible : Visibility.Collapsed;
        box.Children.Add(detail);
        row.MouseLeftButtonUp += (_, _) =>
        {
            var open = _openSessions.Add(c.Id) || !_openSessions.Remove(c.Id);
            detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        };
        return box;
    }

    /// <summary>A dot per step: done grey, to come hollow, the current one larger in the phase's colour. A long list shows its count only.</summary>
    static UIElement Pips(List<TaskItem> tasks, Steps s, Brush phaseInk)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (s.Total <= MaxPips)
        {
            for (var i = 0; i < s.Total; i++)
            {
                var isCur = i == s.Current;
                var isDone = !isCur && tasks[i].Status == "completed";
                panel.Children.Add(new Ellipse
                {
                    Width = isCur ? 9 : 6,
                    Height = isCur ? 9 : 6,
                    Margin = new Thickness(1, 0, 1, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = isCur ? phaseInk : isDone ? Ink.Idle : Brushes.Transparent,
                    Stroke = isCur || isDone ? null : Ink.Idle,
                    StrokeThickness = 1,
                    Opacity = isCur ? 1 : 0.8,
                });
            }
        }
        var label = s.Current is int at ? $"{at + 1}/{s.Total}" : $"{s.Done}/{s.Total}";
        panel.Children.Add(new TextBlock { Text = label, Opacity = 0.7, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// <summary>What a session row opens to: the steps in words, its split, helpers, waits, memory, model.</summary>
    static FrameworkElement Detail(View v, Card c, Steps? steps)
    {
        var p = new StackPanel { Margin = new Thickness(16, 0, 0, 4) };
        if (steps is not null)
        {
            var cur = steps.Current is int i ? c.Tasks[i] : null;
            var next = c.Tasks.FirstOrDefault(t => t.Status == "pending");
            if (cur is not null) p.Children.Add(Txt($"Now: {cur.ActiveForm ?? cur.Subject}", wrap: true, brush: Ink.Of(c.Phase)));
            p.Children.Add(Txt($"Next: {next?.Subject ?? "nothing queued"}", wrap: true, dim: true));
            p.Children.Add(Txt($"{steps.Done} of {steps.Total} steps done", dim: true));
        }
        foreach (var h in c.Helpers)
        {
            p.Children.Add(Txt($"↳ {h.Name} · {h.Model} · {OneLine(h.Activity)} · {Fmt.Mins(v.Now - h.Since)}", dim: true, trim: true));
            if (h.Phase is not null) p.Children.Add(Txt($"   {WorkText(Calc.HelperWork(h, v.Now))}", dim: true, trim: true));
        }
        var spent = Calc.Spent(c, v.Now);
        p.Children.Add(SplitBar(spent, height: 3, top: 3));
        var facts = new List<string> { SplitText(spent) };
        if (c.Waits is { Count: > 0 } w) facts.Add(WaitText(w.Count, spent.You, w.Kinds.GetValueOrDefault(Calc.Prompt)));
        p.Children.Add(Txt(string.Join(" · ", facts), dim: true, wrap: true));
        if (Calc.WorkOf(c, v.Now) is { All: > 0 } work) p.Children.Add(Txt(WorkText(work), dim: true, wrap: true));
        var more = new List<string> { c.Model };
        if (Calc.RamOf(v.Snap.Ram, c) is double mb) more.Add(Fmt.Gb(mb));
        if (ContextText(c) is string context) more.Add(context);
        p.Children.Add(Txt(string.Join(" · ", more), dim: true));
        return p;
    }

    void History(View v)
    {
        var history = v.Snap.History;
        var panel = new StackPanel();

        // one column per day, oldest on the left, each stacked LLM / tools / agents / you
        var days = Enumerable.Range(0, ChartDays).Reverse().Select(back => v.Today.AddDays(-back)).ToList();
        var sums = days.Select(d => Calc.DayTotal(history, Calc.DayKey(d))).ToList();
        var max = Math.Max(1, sums.Max(b => b.Active));
        const double chartHeight = 40;
        var chart = new UniformGrid { Rows = 1, Columns = ChartDays, Height = chartHeight, Margin = new Thickness(0, 2, 0, 2) };
        for (var i = 0; i < days.Count; i++)
        {
            var b = sums[i];
            var col = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(1, 0, 1, 0) };
            foreach (var (ms, brush) in (Calc.Shares(b) ?? []).AsEnumerable().Reverse().Select(s => (s.Ms, Ink.OfShare(s.Kind))))
            {
                if (ms > 0) col.Children.Add(new Rectangle { Height = Math.Max(1, ms / max * chartHeight), Fill = brush });
            }
            if (b.Active <= 0) col.Children.Add(new Rectangle { Height = 1, Fill = Ink.Track });
            // a transparent backing so the whole column answers the mouse
            var tip = $"{days[i]:ddd d MMM} · {Fmt.Mins(b.Active)} active · {SplitText(b)}";
            if (BucketWork(b) is { All: > 0 } dayWork) tip += $"\n{WorkText(dayWork)}";
            var cell = new Grid { Background = Brushes.Transparent, ToolTip = tip };
            cell.Children.Add(col);
            chart.Children.Add(cell);
        }
        panel.Children.Add(chart);
        panel.Children.Add(Row($"{days[0]:d MMM}", "today", dimLeft: true));

        foreach (var (name, span) in new[] { ("Today", 1), ("7 days", 7), ("30 days", 30) })
        {
            var (sum, _) = Calc.SumHistory(history, v.Today, span);
            panel.Children.Add(Row(name, sum.Active > 0 ? Fmt.Mins(sum.Active) : "nothing saved yet", top: 3));
            if (sum.Active > 0) panel.Children.Add(Txt(SplitText(sum), dim: true, wrap: true));
            panel.Children.Add(SplitBar(sum, height: 3, top: 1));
            if (BucketWork(sum) is { All: > 0 } work) panel.Children.Add(Txt(WorkText(work), dim: true));
            if (sum.Waits > 0) panel.Children.Add(Txt(WaitText(sum.Waits, sum.You, sum.Prompts), dim: true));
        }

        var (_, projects) = Calc.SumHistory(history, v.Today, 7);
        if (projects.Count > 0) panel.Children.Add(Txt("Projects, 7 days", top: 6));
        foreach (var (project, sum) in projects.Take(8))
        {
            panel.Children.Add(Row(project, Fmt.Mins(sum.Active), dimLeft: true));
        }

        var today = Calc.SumHistory(history, v.Today, 1).Total;
        Section("history", "History", $"today {Fmt.Mins(today.Active)}", panel);
    }

    void Memory(View v)
    {
        var r = v.Snap.Ram;
        var use = v.Use ?? [];
        var panel = new StackPanel();
        if (r is null && use.Count == 0)
        {
            panel.Children.Add(Txt("No scan yet (every 30 s).", dim: true));
            Section("memory", "Memory", "", panel);
            return;
        }
        var low = Calc.IsRamLow(r);
        if (r is not null)
        {
            // working sets share pages, so the kinds can add up past what is in use: scaled to fit
            var used = Math.Max(0, r.TotalMB - r.FreeMB);
            var sum = use.Sum(u => u.Mb);
            var scale = sum > used && sum > 0 ? used / sum : 1;
            var values = use.Select(u => u.Mb * scale).ToList();
            var brushes = use.Select(u => Ink.Kind(u.Kind)).ToList();
            if (use.Count == 0 || sum < used)
            {
                values.Add(used - sum * scale); // what the scan did not place
                brushes.Add(low ? Ink.Bad : Ink.Idle);
            }
            values.Add(r.FreeMB);
            brushes.Add(Ink.Track);
            panel.Children.Add(Bar([.. values], [.. brushes], 6, top: 2, bottom: 3));
        }
        if (use.Count > 0)
        {
            var legend = new WrapPanel { Margin = new Thickness(0, 0, 0, 3) };
            foreach (var (kind, mb) in use)
            {
                var t = new TextBlock { Margin = new Thickness(0, 0, 10, 0) };
                t.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = Ink.Kind(kind), FontSize = 9 });
                t.Inlines.Add(new System.Windows.Documents.Run($"{kind} {Fmt.Gb(mb)}") { Foreground = Ink.Idle });
                legend.Children.Add(t);
            }
            panel.Children.Add(legend);
        }
        if (r is not null)
        {
            var groups = Calc.Groups(v.Snap.Cards, v.Now);
            foreach (var (c, mb) in v.Snap.Cards.Select(c => (c, mb: Calc.RamOf(r, c))).Where(x => x.mb is not null).OrderByDescending(x => x.mb))
            {
                var g = groups.First(x => x.Cards.Contains(c));
                var label = g.Cards.Count > 1 ? $"{c.Project} · {Calc.Label(c, g.Cards.IndexOf(c))}" : c.Project;
                panel.Children.Add(Row(label, Fmt.Gb(mb!.Value), dimLeft: true));
            }
            if (r.Gradle.Count > 0) panel.Children.Add(Row($"Gradle, {Fmt.Plural(r.Gradle.Count, "daemon")}", Fmt.Gb(r.Gradle.Mb), dimLeft: true));
        }
        var summary = r is null ? "" : $"{Fmt.Gb(r.FreeMB)} free of {Fmt.Gb(r.TotalMB)}";
        Section("memory", "Memory", summary, panel);
    }

    // ---- pieces ----

    /// <summary>"context 108k of 200k tokens (54%)", or as much of it as the add-on sent.</summary>
    static string? ContextText(Card c)
    {
        if (c.ContextPercent is not double pct) return null;
        if (c.ContextTokens is double t && c.ContextWindow is double w) return $"context {Fmt.Tokens(t)} of {Fmt.Tokens(w)} tokens ({Math.Round(pct)}%)";
        return $"context {Math.Round(pct)}%";
    }

    static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static string SplitText(Bucket b)
    {
        // a share at 0% is left out, so the line fits
        return Calc.Shares(b) is { } shares ? string.Join(" · ", shares.Select(s => $"{Calc.ShareName(s.Kind)} {s.Pct}%")) : "No activity yet";
    }

    static AgentWork BucketWork(Bucket b) => new() { Model = b.AgentModel, Tool = b.AgentTool };

    /// <summary>Subagent work, apart from the session's split: several agents at once each count.</summary>
    static string WorkText(AgentWork w)
    {
        if (w.All <= 0) return "Agent work 0m";
        int p(double ms) => (int)Math.Round(ms / w.All * 100);
        return $"Agent work {Fmt.Mins(w.All)} · LLM {p(w.Model)}% · Tools {p(w.Tool)}%";
    }

    static string WaitText(double count, double youMs, double? prompts)
    {
        var text = $"{Fmt.Plural(count, "wait")} on you · avg {Fmt.Brief(youMs / count)}";
        return prompts > 0 ? $"{text} · {Fmt.Plural(prompts.Value, "permission prompt")}" : text;
    }

    static FrameworkElement SplitBar(Bucket b, double height = 4, double top = 0)
    {
        var shares = Calc.Shares(b) ?? [];
        return Bar([.. shares.Select(s => s.Ms)], [.. shares.Select(s => Ink.OfShare(s.Kind))], height, top);
    }

    /// <summary>A flat bar divided in proportion to the values; an empty track when all are zero.</summary>
    static FrameworkElement Bar(double[] values, Brush[] brushes, double height, double top = 0, double bottom = 0)
    {
        var grid = new Grid { Height = height, Margin = new Thickness(0, top, 0, bottom) };
        if (values.Sum() <= 0)
        {
            grid.Children.Add(new Rectangle { Fill = Ink.Track });
            return grid;
        }
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] <= 0) continue;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(values[i], GridUnitType.Star) });
            var part = new Rectangle { Fill = brushes[i] };
            Grid.SetColumn(part, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(part);
        }
        return grid;
    }

    static TextBlock Txt(string text, Brush? brush = null, bool dim = false, bool wrap = false, bool trim = false, double top = 0, double bottom = 0)
    {
        var t = new TextBlock { Text = text, Margin = new Thickness(0, top, 0, bottom) };
        if (brush is not null) t.Foreground = brush;
        if (dim) t.Opacity = 0.65;
        if (wrap) t.TextWrapping = TextWrapping.Wrap;
        if (trim) t.TextTrimming = TextTrimming.CharacterEllipsis;
        return t;
    }

    /// <summary>A label on the left and a figure on the right.</summary>
    static UIElement Row(string left, string right, bool dimLeft = false, double top = 0)
    {
        var row = new DockPanel { Margin = new Thickness(0, top, 0, 0) };
        var r = Txt(right, dim: true);
        r.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(r, Dock.Right);
        row.Children.Add(r);
        row.Children.Add(Txt(left, dim: dimLeft, trim: true));
        return row;
    }

    /// <summary>
    /// A section that folds and can be dragged by its grip to another place;
    /// whether it is folded, and the order, are remembered between runs. Made
    /// on first use and kept: later calls change its summary and content.
    /// </summary>
    void Section(string key, string title, string summary, UIElement content)
    {
        if (!_sections.TryGetValue(key, out var ex))
        {
            var head = new DockPanel();
            var sum = Txt("", dim: true, trim: true);
            sum.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(sum, Dock.Right);
            var grip = new TextBlock
            {
                Text = "⠇⠇", // two braille columns: a grip
                Opacity = 0.45,
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.SizeAll,
                Background = Brushes.Transparent,
                ToolTip = "Drag to move this section",
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(grip, Dock.Left);
            head.Children.Add(grip);
            head.Children.Add(sum);
            head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });

            var made = new Fold(head, !_settings.Collapsed.Contains(key), new Thickness(4, 3, 4, 3), Ink.Track, new Thickness(4, 3, 2, 2)) { Tag = key, Margin = new Thickness(0, 0, 0, 4), AllowDrop = true };

            // pressing the grip must not fold the section; moving while pressed starts a drag
            grip.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _press = (key, e.GetPosition(this));
                grip.CaptureMouse();
                e.Handled = true;
            };
            grip.PreviewMouseMove += (_, e) =>
            {
                if (_press is not { } p || p.Key != key || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(this) - p.At;
                if (Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance && Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance) return;
                _press = null;
                grip.ReleaseMouseCapture();
                DragDrop.DoDragDrop(grip, new DataObject("FlowSection", key), DragDropEffects.Move);
            };
            grip.PreviewMouseLeftButtonUp += (_, e) =>
            {
                _press = null;
                grip.ReleaseMouseCapture();
                e.Handled = true;
            };
            made.DragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent("FlowSection") ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            };
            made.Drop += (_, e) =>
            {
                if (e.Data.GetData("FlowSection") is not string moved || moved == key) return;
                // dropped on the lower half of a section: after it; else before it
                var after = e.GetPosition(made).Y > made.ActualHeight / 2;
                var order = Calc.Order(_settings.SectionOrder, SectionKeys);
                order.Remove(moved);
                order.Insert(order.IndexOf(key) + (after ? 1 : 0), moved);
                _settings.SectionOrder = order;
                _settings.Save();
                Arrange();
                e.Handled = true;
            };

            made.Toggled += open =>
            {
                if (open) _settings.Collapsed.Remove(key);
                else _settings.Collapsed.Add(key);
                _settings.Save();
            };
            _sections[key] = ex = made;
            _summaries[key] = sum;
            _body.Children.Add(made);
        }
        _summaries[key].Text = summary;
        ex.Visibility = Visibility.Visible;
        if (!ReferenceEquals(ex.Body, content)) ex.Body = content;
    }

    /// <summary>Puts the sections in the saved order, under the notices; touches the list only when it differs.</summary>
    void Arrange()
    {
        var order = Calc.Order(_settings.SectionOrder, SectionKeys).Where(_sections.ContainsKey).ToList();
        var now = _body.Children.OfType<Fold>().Select(e => (string)e.Tag).ToList();
        if (now.SequenceEqual(order)) return;
        foreach (var key in order) _body.Children.Remove(_sections[key]);
        foreach (var key in order) _body.Children.Add(_sections[key]);
    }
}
