using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using FlowTray.Core;

namespace FlowTray;

static class Ink
{
    public static readonly Brush Model = Hex("#4C8DF6");
    public static readonly Brush Tool = Hex("#2BB3A3");
    public static readonly Brush You = Hex("#F29D38");
    public static readonly Brush Idle = Hex("#8A8F98");
    public static readonly Brush Bad = Hex("#E5534B");
    public static readonly Brush Track = Hex("#338A8F98");

    public static Brush Of(string phase) => phase switch { "model" => Model, "tool" => Tool, "you" => You, _ => Idle };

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
/// The popup: a narrow column of sections that fold, redrawn from each View.
/// It stays above other windows while the person works elsewhere, and drops
/// behind the window in front only when that window is in the same part of
/// the screen ("Always on top" keeps it above that one too).
/// </summary>
public sealed class FlowWindow : Window
{
    const double Inner = 330; // the width a section's header and rows are laid out in
    const int ChartDays = 35;

    readonly Settings _settings;
    readonly StackPanel _body = new() { Margin = new Thickness(12, 0, 12, 12) };
    readonly TextBlock _headline = new() { TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.75 };
    readonly ToggleButton _pin = new() { Content = "Always on top", FontSize = 11, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) };
    // Which sessions are folded shut: kept for this run only, since sessions come and go.
    readonly HashSet<string> _foldedSessions = new();
    bool _isMoved;
    // The folding parts are made once and kept: a redraw only changes what is
    // inside them. Making them anew every refresh replayed their opening
    // animation and lost a click that landed mid-refresh.
    readonly Dictionary<string, Expander> _sections = new();
    readonly Dictionary<string, TextBlock> _summaries = new();
    readonly Dictionary<string, (Expander Ex, StackPanel Head, StackPanel Body)> _sessions = new();
    readonly StackPanel _notices = new();
    readonly StackPanel _sessionList = new();

    /// <summary>True while it sits behind the window in front, which is in the same part of the screen.</summary>
    public bool IsCovered { get; private set; }

    public FlowWindow(Settings settings)
    {
        _settings = settings;
        Title = "Claude Flow";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height * 0.9);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        Background = Ink.Back;

        var title = new StackPanel { Margin = new Thickness(12, 10, 8, 8) };
        title.Children.Add(new TextBlock { Text = "Claude Flow", FontWeight = FontWeights.SemiBold, FontSize = 14 });
        title.Children.Add(_headline);

        var close = new Button { Content = "✕", FontSize = 11, Padding = new Thickness(8, 2, 8, 2), ToolTip = "Hide (the tray icon stays)" };
        close.Click += (_, _) => HideNow();
        _pin.IsChecked = settings.AlwaysOnTop;
        _pin.ToolTip = "Stay above every window, even one in the same part of the screen";
        _pin.Click += (_, _) => SetAlwaysOnTop(_pin.IsChecked == true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 10, 0) };
        buttons.Children.Add(_pin);
        buttons.Children.Add(close);

        var header = new DockPanel { Background = Brushes.Transparent };
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(title);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.ClickCount == 2)
            {
                _isMoved = false; // a double click sends it back to its corner
                Place();
                return;
            }
            _isMoved = true; // stays where it was dragged to
            DragMove();
            Restack();
        };

        _body.Children.Add(_notices);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(scroll);
        Content = new Border { BorderBrush = Ink.Idle, BorderThickness = new Thickness(1), Child = root };

        SizeChanged += (_, _) => { if (!_isMoved) Place(); };
        Activated += (_, _) => RestackSoon();
        Closing += (_, e) => { e.Cancel = true; HideNow(); }; // Alt+F4 hides; Exit is in the tray menu
    }

    /// <summary>For a picture of the whole window: as tall as its content, however long.</summary>
    public void Unbound() => MaxHeight = double.PositiveInfinity;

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
        _headline.Text = v.Headline;
        if (v.NeedYou.Count > 0) _headline.Foreground = Ink.You;
        else _headline.ClearValue(TextBlock.ForegroundProperty); // back to the theme's own text colour
        _headline.Opacity = v.NeedYou.Count > 0 ? 1 : 0.75;
        _notices.Children.Clear();

        if (v.IsMissing)
        {
            _notices.Children.Add(Txt("No data from the Follow the Flow add-on yet. It appears once a Claude session with the add-on is running.", wrap: true, dim: true));
            foreach (var ex in _sections.Values) ex.Visibility = Visibility.Collapsed;
            return;
        }
        if (v.Advice is not null) _notices.Children.Add(Txt(v.Advice, brush: Ink.Bad, wrap: true, bottom: 6));
        foreach (var f in v.Filling)
        {
            _notices.Children.Add(Txt($"{Fmt.LimitName(f.Limit.Kind)} limit full ~{Fmt.Clock(f.Pace!.FullAt!.Value, v.Today)}, before it resets", brush: Ink.Bad, wrap: true, bottom: 6));
        }

        // each takes its place in the window the first time it is drawn, in this order
        Memory(v);
        Sessions(v);
        Usage(v);
        Totals(v);
        History(v);
    }

    void Sessions(View v)
    {
        var ids = v.Snap.Cards.Select(c => c.Id).ToList();
        foreach (var gone in _sessions.Keys.Except(ids).ToList())
        {
            _sessions.Remove(gone);
            _foldedSessions.Remove(gone);
        }
        // the list itself is touched only when a session comes, goes or changes place
        var shown = _sessionList.Children.OfType<Expander>().Select(e => (string)e.Tag).ToList();
        if (!shown.SequenceEqual(ids) || _sessionList.Children.Count == 0)
        {
            _sessionList.Children.Clear();
            if (ids.Count == 0) _sessionList.Children.Add(Txt("No sessions reporting.", dim: true));
            foreach (var c in v.Snap.Cards) _sessionList.Children.Add(SessionPart(c.Id).Ex);
        }
        foreach (var c in v.Snap.Cards) Session(v, c);
        var working = v.Snap.Cards.Count(c => c.Phase is "model" or "tool");
        Section("sessions", "Sessions", $"{v.Snap.Cards.Count} open · {working} working", _sessionList);
    }

    (Expander Ex, StackPanel Head, StackPanel Body) SessionPart(string id)
    {
        if (_sessions.TryGetValue(id, out var part)) return part;
        var head = new StackPanel { Width = Inner - 40 };
        var body = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        var ex = new Expander { Tag = id, Header = head, Content = body, IsExpanded = true, Margin = new Thickness(0, 0, 0, 4) };
        ex.Expanded += (_, e) => { if (e.OriginalSource == ex) _foldedSessions.Remove(id); };
        ex.Collapsed += (_, e) => { if (e.OriginalSource == ex) _foldedSessions.Add(id); };
        return _sessions[id] = (ex, head, body);
    }

    void Session(View v, Card c)
    {
        var (_, head, body) = SessionPart(c.Id);
        head.Children.Clear();
        body.Children.Clear();
        var spent = Calc.Spent(c, v.Now);
        var isYou = c.Phase == "you";

        var name = new StackPanel { Orientation = Orientation.Horizontal };
        name.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Ink.Of(c.Phase), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        name.Children.Add(new TextBlock { Text = c.Project, FontWeight = FontWeights.SemiBold });
        if (isYou) name.Children.Add(new TextBlock { Text = "  needs you", Foreground = Ink.You, FontWeight = FontWeights.SemiBold });
        head.Children.Add(name);
        // one line in the header, whatever the command held
        head.Children.Add(Txt($"{string.Join(' ', c.Activity.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))} · {Fmt.Mins(v.Now - c.Since)}", dim: true, trim: true));

        body.Children.Add(Txt(c.Activity, wrap: true));
        body.Children.Add(Txt($"for {Fmt.Mins(v.Now - c.Since)} · {c.Model}", dim: true));

        if (c.Tasks.Count > 0)
        {
            var cur = c.Tasks.FirstOrDefault(t => t.Status == "in_progress");
            var next = c.Tasks.FirstOrDefault(t => t.Status == "pending");
            var done = c.Tasks.Count(t => t.Status == "completed");
            if (cur is not null) body.Children.Add(Txt($"Now: {cur.ActiveForm ?? cur.Subject}", wrap: true, top: 4));
            body.Children.Add(Txt($"Next: {next?.Subject ?? "nothing queued"}", wrap: true, dim: next is null));
            body.Children.Add(Bar([done, c.Tasks.Count - done], [Ink.Tool, Ink.Track], 4, top: 3));
            body.Children.Add(Txt($"{done}/{c.Tasks.Count} steps done", dim: true));
        }

        foreach (var h in c.Helpers)
        {
            body.Children.Add(Txt($"↳ {h.Name}", wrap: true, top: 4));
            body.Children.Add(Txt($"    {h.Model} · {h.Activity} · {Fmt.Mins(v.Now - h.Since)}", dim: true, trim: true));
        }

        body.Children.Add(SplitBar(spent, top: 6));
        body.Children.Add(Txt(SplitText(spent), dim: true));
        if (c.Waits is { Count: > 0 } w)
        {
            var prompts = w.Kinds.GetValueOrDefault(Calc.Prompt);
            body.Children.Add(Txt(WaitText(w.Count, spent.You, prompts), dim: true));
        }

        var facts = new List<string>();
        if (Calc.RamOf(v.Snap.Ram, c) is double mb) facts.Add(Fmt.Gb(mb));
        if (c.ContextPercent is double ctx) facts.Add($"context {Math.Round(ctx)}%");
        if (c.CostUsd is double usd) facts.Add(Fmt.Usd(usd));
        if (facts.Count > 0) body.Children.Add(Txt(string.Join(" · ", facts), dim: true));
    }

    void Usage(View v)
    {
        var panel = new StackPanel();
        if (v.Limits.Count == 0) panel.Children.Add(Txt("No reading yet.", dim: true));
        foreach (var (l, p) in v.Limits)
        {
            var reset = Calc.ParseTime(l.ResetsAt) is long at ? $"resets {Fmt.Clock(at, v.Today)}" : "";
            panel.Children.Add(Row($"{Fmt.LimitName(l.Kind)}: {l.PercentUsed.ToString("0.#", CultureInfo.InvariantCulture)}% used", reset));
            panel.Children.Add(Bar([l.PercentUsed, Math.Max(0, 100 - l.PercentUsed)], [p?.FullAt is not null ? Ink.Bad : Ink.Model, Ink.Track], 6, top: 2));
            if (p is null) panel.Children.Add(Txt("pace: not enough recent use to tell", dim: true, bottom: 6));
            else if (p.FullAt is long full)
                panel.Children.Add(Txt($"pace {Fmt.PaceRate(l.Kind, p.PerHour)} · full ~{Fmt.Clock(full, v.Today)}, before reset", brush: Ink.Bad, bottom: 6));
            else
                panel.Children.Add(Txt($"pace {Fmt.PaceRate(l.Kind, p.PerHour)} · ~{Math.Round(p.AtReset ?? 0)}% by reset", dim: true, bottom: 6));
        }
        var summary = string.Join(" · ", v.Limits.Select(x => $"{Fmt.LimitName(x.Limit.Kind)} {Math.Round(x.Limit.PercentUsed)}%"));
        Section("usage", "Plan usage", summary, panel);
    }

    void Totals(View v)
    {
        var total = new Bucket();
        double waits = 0;
        foreach (var c in v.Snap.Cards)
        {
            total.Add(Calc.Spent(c, v.Now));
            waits += c.Waits?.Count ?? 0;
        }
        var panel = new StackPanel();
        panel.Children.Add(SplitBar(total));
        panel.Children.Add(Txt(SplitText(total), dim: true));
        panel.Children.Add(Txt($"LLM {Fmt.Mins(total.Model)} · Tools {Fmt.Mins(total.Tool)} · You {Fmt.Mins(total.You)} · Idle {Fmt.Mins(total.Idle)}", dim: true));
        if (waits > 0) panel.Children.Add(Txt(WaitText(waits, total.You, null), dim: true));
        var s = Calc.Split(total.Model, total.Tool, total.You);
        Section("now", "Open sessions", s is null ? "" : $"LLM {s.Value.Model}% · you {s.Value.You}%", panel);
    }

    void History(View v)
    {
        var history = v.Snap.History;
        var panel = new StackPanel();

        // one column per day, oldest on the left, each stacked LLM / tools / you
        var days = Enumerable.Range(0, ChartDays).Reverse().Select(back => v.Today.AddDays(-back)).ToList();
        var sums = days.Select(d => Calc.DayTotal(history, Calc.DayKey(d))).ToList();
        var max = Math.Max(1, sums.Max(b => b.Active));
        const double chartHeight = 56;
        var chart = new UniformGrid { Rows = 1, Columns = ChartDays, Height = chartHeight, Margin = new Thickness(0, 2, 0, 2) };
        for (var i = 0; i < days.Count; i++)
        {
            var b = sums[i];
            var col = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(1, 0, 1, 0) };
            foreach (var (ms, brush) in new[] { (b.You, Ink.You), (b.Tool, Ink.Tool), (b.Model, Ink.Model) })
            {
                if (ms > 0) col.Children.Add(new Rectangle { Height = Math.Max(1, ms / max * chartHeight), Fill = brush });
            }
            if (b.Active <= 0) col.Children.Add(new Rectangle { Height = 1, Fill = Ink.Track });
            // a transparent backing so the whole column answers the mouse
            var cell = new Grid { Background = Brushes.Transparent, ToolTip = $"{days[i]:ddd d MMM} · {Fmt.Mins(b.Active)} active · {Fmt.Usd(b.CostUsd)}" };
            cell.Children.Add(col);
            chart.Children.Add(cell);
        }
        panel.Children.Add(chart);
        panel.Children.Add(Row($"{days[0]:d MMM}", "today", dimLeft: true));

        foreach (var (name, span) in new[] { ("Today", 1), ("7 days", 7), ("30 days", 30) })
        {
            var (sum, _) = Calc.SumHistory(history, v.Today, span);
            panel.Children.Add(Row(name, $"{Fmt.Mins(sum.Active)} · {Fmt.Usd(sum.CostUsd)}", top: 6));
            panel.Children.Add(SplitBar(sum, top: 2));
            panel.Children.Add(Txt(sum.Active > 0 ? SplitText(sum) : "nothing saved yet", dim: true));
            if (sum.Waits > 0) panel.Children.Add(Txt(WaitText(sum.Waits, sum.You, sum.Prompts), dim: true));
        }

        var (_, projects) = Calc.SumHistory(history, v.Today, 7);
        if (projects.Count > 0) panel.Children.Add(Txt("Projects, 7 days", top: 8));
        foreach (var (project, sum) in projects.Take(8))
        {
            panel.Children.Add(Row(project, $"{Fmt.Mins(sum.Active)} · {Fmt.Usd(sum.CostUsd)}", dimLeft: true));
        }

        var today = Calc.SumHistory(history, v.Today, 1).Total;
        Section("history", "History", $"today {Fmt.Mins(today.Active)} · {Fmt.Usd(today.CostUsd)}", panel);
    }

    void Memory(View v)
    {
        var r = v.Snap.Ram;
        var panel = new StackPanel();
        if (r is null)
        {
            panel.Children.Add(Txt("No scan yet (every 30 s).", dim: true));
            Section("memory", "Memory", "", panel);
            return;
        }
        var low = Calc.IsRamLow(r);
        panel.Children.Add(Txt($"{Fmt.Gb(r.FreeMB)} free of {Fmt.Gb(r.TotalMB)}", brush: low ? Ink.Bad : null));
        panel.Children.Add(Bar([Math.Max(0, r.TotalMB - r.FreeMB), r.FreeMB], [low ? Ink.Bad : Ink.Idle, Ink.Track], 6, top: 2, bottom: 4));
        foreach (var (c, mb) in v.Snap.Cards.Select(c => (c, mb: Calc.RamOf(r, c))).Where(x => x.mb is not null).OrderByDescending(x => x.mb))
        {
            panel.Children.Add(Row(c.Project, Fmt.Gb(mb!.Value), dimLeft: true));
        }
        if (r.Gradle.Count > 0) panel.Children.Add(Row($"Gradle, {Fmt.Plural(r.Gradle.Count, "daemon")}", Fmt.Gb(r.Gradle.Mb), dimLeft: true));
        Section("memory", "Memory", $"{Fmt.Gb(r.FreeMB)} free", panel);
    }

    // ---- pieces ----

    static string SplitText(Bucket b)
    {
        var s = Calc.Split(b.Model, b.Tool, b.You);
        return s is null ? "No activity yet" : $"LLM {s.Value.Model}% · Tools {s.Value.Tool}% · You {s.Value.You}%";
    }

    static string WaitText(double count, double youMs, double? prompts)
    {
        var text = $"{Fmt.Plural(count, "wait")} on you · avg {Fmt.Brief(youMs / count)}";
        return prompts > 0 ? $"{text} · {Fmt.Plural(prompts.Value, "permission prompt")}" : text;
    }

    static UIElement SplitBar(Bucket b, double top = 0) =>
        Bar([b.Model, b.Tool, b.You], [Ink.Model, Ink.Tool, Ink.You], 6, top);

    /// <summary>A flat bar divided in proportion to the values; an empty track when all are zero.</summary>
    static UIElement Bar(double[] values, Brush[] brushes, double height, double top = 0, double bottom = 0)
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
    /// A section that folds; whether it is folded is remembered between runs.
    /// Made on first use and kept: later calls change its summary and content.
    /// </summary>
    void Section(string key, string title, string summary, UIElement content)
    {
        if (!_sections.TryGetValue(key, out var ex))
        {
            var head = new DockPanel { Width = Inner - 28 };
            var sum = Txt("", dim: true, trim: true);
            sum.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(sum, Dock.Right);
            head.Children.Add(sum);
            head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });

            var made = new Expander { Header = head, IsExpanded = !_settings.Collapsed.Contains(key), Margin = new Thickness(0, 0, 0, 6) };
            // a session folding inside this section raises the same events: only its own count
            made.Expanded += (_, e) =>
            {
                if (e.OriginalSource != made) return;
                _settings.Collapsed.Remove(key);
                _settings.Save();
            };
            made.Collapsed += (_, e) =>
            {
                if (e.OriginalSource != made) return;
                _settings.Collapsed.Add(key);
                _settings.Save();
            };
            _sections[key] = ex = made;
            _summaries[key] = sum;
            _body.Children.Add(made);
        }
        _summaries[key].Text = summary;
        ex.Visibility = Visibility.Visible;
        if (!ReferenceEquals(ex.Content, content)) ex.Content = content;
    }
}
