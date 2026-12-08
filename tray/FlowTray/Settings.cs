using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FlowTray;

/// <summary>What the app remembers between runs, in %LOCALAPPDATA%\FollowTheFlow.</summary>
public sealed class Settings
{
    /// <summary>Stay above every window, the one in the same part of the screen too.</summary>
    public bool AlwaysOnTop { get; set; }
    /// <summary>Whether the window was open when the app was last left, to open it again.</summary>
    public bool IsOpen { get; set; }
    /// <summary>The sections folded shut, by key.</summary>
    public HashSet<string> Collapsed { get; set; } = new();
    /// <summary>How large the popup draws, text and all: 1 is the base size.</summary>
    public double Zoom { get; set; } = FlowWindow.DefaultZoom;
    /// <summary>The sections top to bottom, by key, as last dragged.</summary>
    public List<string> SectionOrder { get; set; } = new();
    /// <summary>Where the window was last placed and how big, once moved or resized; null for its corner.</summary>
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FollowTheFlow");

    static string File => Path.Combine(Folder, "settings.json");

    /// <summary>False for a run that must leave no trace (a snapshot).</summary>
    bool _isSaved = true;

    /// <summary>The defaults, never saved: a picture drawn the same on every machine.</summary>
    public static Settings Fresh() => new() { _isSaved = false };

    public static Settings Load(bool isSaved = true)
    {
        Settings? s = null;
        try
        {
            if (System.IO.File.Exists(File)) s = JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File));
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            // unreadable: the defaults
        }
        s ??= new Settings();
        s._isSaved = isSaved;
        return s;
    }

    public void Save()
    {
        if (!_isSaved) return;
        try
        {
            Directory.CreateDirectory(Folder);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this));
        }
        catch (IOException)
        {
            // kept for this run only
        }
    }
}

/// <summary>Start at sign-in: one value under the user's own Run key, set only from the tray menu.</summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "FollowTheFlow";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(Name, false);
    }
}
