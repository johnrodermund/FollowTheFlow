using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlowTray.Core;
using D = System.Drawing;
using WF = System.Windows.Forms;

namespace FlowTray;

/// <summary>
/// A tray icon and a popup over the data the Follow the Flow add-on keeps in
/// its store file. The app only reads that file; it never touches a session.
///
/// FlowTray.exe                      the tray app
///   --store &lt;file&gt;                   read this store file instead of the live one
///   --snapshot &lt;png&gt;                 draw the window once into a picture and exit
///   --open                           (with --snapshot) every session row opened
/// </summary>
public partial class App : Application
{
    const int RefreshMs = 2_000;
    const long FindEveryMs = 30_000;

    Settings _settings = new();
    TrailStore _trail = new(null);
    FlowWindow? _window;
    WF.NotifyIcon? _tray;
    WF.ToolStripMenuItem? _pinItem;
    Mutex? _single;
    DispatcherTimer? _timer;

    string? _storeOverride;
    string? _path;
    long _pathAt;
    Snapshot? _last;

    // kept in fields: Windows calls these back for as long as the hooks stand
    Native.WinEventProc? _onFrontChanged;
    readonly List<IntPtr> _hooks = new();

    string _iconKey = "";
    IntPtr _iconHandle;
    bool _wasRamLow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var snapshotTo = Arg(e.Args, "--snapshot");
        _storeOverride = Arg(e.Args, "--store");

        if (snapshotTo is not null)
        {
            _settings = Settings.Fresh(); // not the person's own layout
            _window = new FlowWindow(_settings);
            _window.Unbound();
            _window.OpenAll = e.Args.Contains("--open");
            MemScan.ScanNow(); // the picture is taken before a background scan would end
            _window.Render(Read());
            _window.Show();
            _window.Render(Read()); // a second pass, as every later refresh is
            // once it has been laid out and drawn, and the sections have finished
            // sliding open: a picture taken sooner caught them part way
            var settled = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            settled.Tick += (_, _) =>
            {
                settled.Stop();
                SavePicture(_window, snapshotTo);
                Shutdown();
            };
            settled.Start();
            return;
        }

        _single = new Mutex(true, @"Local\FollowTheFlow.FlowTray", out var isFirst);
        if (!isFirst)
        {
            Shutdown(); // already in the tray
            return;
        }

        _settings = Settings.Load();
        _trail = new TrailStore(Path.Combine(Settings.Folder, "trail.json"));
        _window = new FlowWindow(_settings);
        _window.IsVisibleChanged += (_, _) => Tick();

        _pinItem = new WF.ToolStripMenuItem("Always on top") { Checked = _settings.AlwaysOnTop };
        _pinItem.Click += (_, _) => _window.SetAlwaysOnTop(!_settings.AlwaysOnTop);
        var startItem = new WF.ToolStripMenuItem("Start when I sign in") { Checked = Autostart.IsOn };
        startItem.Click += (_, _) =>
        {
            Autostart.Set(!Autostart.IsOn);
            startItem.Checked = Autostart.IsOn;
        };
        var size = new WF.ToolStripMenuItem("Text size");
        size.DropDownItems.Add("Larger  (Ctrl +)", null, (_, _) => _window.Zoom(_settings.Zoom + 0.1));
        size.DropDownItems.Add("Smaller  (Ctrl -)", null, (_, _) => _window.Zoom(_settings.Zoom - 0.1));
        size.DropDownItems.Add("Default  (Ctrl 0)", null, (_, _) => _window.Zoom(FlowWindow.DefaultZoom));
        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => _window.ShowNow());
        menu.Items.Add(size);
        menu.Items.Add(_pinItem);
        menu.Items.Add(startItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        menu.Opening += (_, _) => _pinItem.Checked = _settings.AlwaysOnTop;

        _tray = new WF.NotifyIcon { Visible = true, ContextMenuStrip = menu, Text = "Claude Flow" };
        _tray.MouseClick += (_, me) =>
        {
            if (me.Button != WF.MouseButtons.Left) return;
            // behind the window in front, a click brings it forward; in plain sight, it hides
            if (_window.IsVisible && !_window.IsCovered) _window.HideNow();
            else _window.ShowNow();
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RefreshMs) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
        if (_settings.IsOpen) _window.ShowNow(activate: false);

        // restack as soon as another window comes to the front, or one is moved or resized
        _onFrontChanged = (_, _, _, _, _, _, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _window.Restack());
        foreach (var ev in new[] { Native.EventForeground, Native.EventMoveSizeEnd })
        {
            _hooks.Add(Native.SetWinEventHook(ev, ev, IntPtr.Zero, _onFrontChanged, 0, 0, 0));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        foreach (var hook in _hooks) Native.UnhookWinEvent(hook);
        if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        _single?.Dispose();
        base.OnExit(e);
    }

    static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    View Read()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_storeOverride is not null) _path = _storeOverride;
        else if (_path is null || now - _pathAt > FindEveryMs)
        {
            _path = StoreReader.FindFile();
            _pathAt = now;
        }
        // a file caught half written keeps the last good reading, with stale sessions dropped
        var fresh = _path is null ? null : StoreReader.ReadFile(_path, now);
        if (fresh is not null) _last = fresh;
        else _last?.Cards.RemoveAll(c => now - c.UpdatedAt > StoreReader.StaleMs);
        MemScan.Kick(now);
        return View.Build(_last, _trail, now, DateTime.Now, MemScan.Latest);
    }

    void Tick()
    {
        try
        {
            var view = Read();
            UpdateTray(view);
            if (_window is { IsVisible: true })
            {
                _window.Render(view);
                _window.Restack(); // a window maximised or moved over it since the last look
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            // one bad reading: the next tick draws again
        }
    }

    void UpdateTray(View v)
    {
        if (_tray is null) return;
        var need = v.NeedYou.Count;
        var badge = v.Light == Light.NeedsYou ? (need > 9 ? "9+" : need.ToString()) : v.Light == Light.Warning ? "!" : "";
        var key = $"{v.Light}:{badge}";
        if (key != _iconKey)
        {
            _iconKey = key;
            var old = _iconHandle;
            _tray.Icon = DrawIcon(v.Light, badge, out _iconHandle);
            if (old != IntPtr.Zero) DestroyIcon(old);
        }

        var tip = $"Claude Flow: {v.Headline}";
        var usage = string.Join(" · ", v.Limits.Select(l => $"{Fmt.LimitName(l.Limit.Kind)} {Math.Round(l.Limit.PercentUsed)}%"));
        if (usage != "") tip += $"\n{usage}";
        _tray.Text = tip.Length > 120 ? tip[..119] + "…" : tip; // Windows cuts a tray tip at 127

        // one balloon when a warning begins, none while it lasts
        var isRamLow = v.Advice is not null;
        if (isRamLow && !_wasRamLow) _tray.ShowBalloonTip(8000, "Claude Flow", v.Advice!, WF.ToolTipIcon.Warning);
        _wasRamLow = isRamLow;
    }

    /// <summary>A coloured disc: grey idle, blue working, orange with how many need you, red "!" on a warning.</summary>
    static D.Icon DrawIcon(Light light, string badge, out IntPtr handle)
    {
        var color = light switch
        {
            Light.NeedsYou => D.Color.FromArgb(0xF2, 0x9D, 0x38),
            Light.Warning => D.Color.FromArgb(0xE5, 0x53, 0x4B),
            Light.Working => D.Color.FromArgb(0x4C, 0x8D, 0xF6),
            _ => D.Color.FromArgb(0x8A, 0x8F, 0x98),
        };
        using var bmp = new D.Bitmap(32, 32);
        using (var g = D.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = D.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = D.Text.TextRenderingHint.AntiAliasGridFit;
            using var fill = new D.SolidBrush(color);
            g.FillEllipse(fill, 1, 1, 30, 30);
            if (badge != "")
            {
                using var font = new D.Font("Segoe UI", badge.Length > 1 ? 13 : 18, D.FontStyle.Bold, D.GraphicsUnit.Pixel);
                using var format = new D.StringFormat { Alignment = D.StringAlignment.Center, LineAlignment = D.StringAlignment.Center };
                g.DrawString(badge, font, D.Brushes.White, new D.RectangleF(0, 0, 32, 32), format);
            }
        }
        handle = bmp.GetHicon();
        return D.Icon.FromHandle(handle);
    }

    static void SavePicture(FlowWindow window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(root);
        var picture = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // the window's own background is behind the content, not in it
        var backed = new DrawingVisual();
        using (var dc = backed.RenderOpen())
        {
            dc.DrawRectangle(window.Background ?? Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        }
        picture.Render(backed);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        png.Save(file);
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);
}
