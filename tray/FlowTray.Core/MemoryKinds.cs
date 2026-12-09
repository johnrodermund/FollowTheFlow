namespace FlowTray.Core;

/// <summary>What is using the machine's memory, by kind of program, from process names alone.</summary>
public static class MemoryKinds
{
    /// <summary>The kinds, in the order they are drawn.</summary>
    public static readonly string[] All = ["Claude", "Docker", "Browsers", "Java", "Windows", "Other"];

    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "iexplore", "zen",
    };

    static readonly HashSet<string> Windows = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Idle", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "LsaIso", "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw", "ctfmon",
        "RuntimeBroker", "SearchHost", "SearchIndexer", "SearchApp", "StartMenuExperienceHost", "ShellExperienceHost",
        "TextInputHost", "ApplicationFrameHost", "SystemSettings", "MsMpEng", "NisSrv", "SecurityHealthService",
        "SecurityHealthSystray", "smartscreen", "spoolsv", "WmiPrvSE", "audiodg", "dllhost", "conhost", "WUDFHost",
        "Widgets", "WidgetService", "PhoneExperienceHost", "msedgewebview2", "backgroundTaskHost", "UserOOBEBroker",
        "LockApp", "MoUsoCoreWorker", "TiWorker", "TrustedInstaller", "CompPkgSrv", "dasHost", "WindowsTerminal",
        "OpenConsole", "powershell", "pwsh", "cmd", "SgrmBroker", "MpDefenderCoreService", "AggregatorHost",
    };

    public static string Of(string processName)
    {
        var n = processName;
        if (n.StartsWith("claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (n.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase) || n.Contains("docker", StringComparison.OrdinalIgnoreCase)
            || n.Equals("wslservice", StringComparison.OrdinalIgnoreCase) || n.Equals("wslhost", StringComparison.OrdinalIgnoreCase))
            return "Docker";
        if (Browsers.Contains(n)) return "Browsers";
        if (n.Equals("java", StringComparison.OrdinalIgnoreCase) || n.Equals("javaw", StringComparison.OrdinalIgnoreCase)) return "Java";
        if (Windows.Contains(n)) return "Windows";
        return "Other";
    }

    /// <summary>Megabytes per kind, in the order of <see cref="All"/>, kinds with nothing left out.</summary>
    public static List<(string Kind, double Mb)> Sum(IEnumerable<(string Name, double Mb)> processes)
    {
        var by = new Dictionary<string, double>();
        foreach (var (name, mb) in processes)
        {
            var k = Of(name);
            by[k] = by.GetValueOrDefault(k) + mb;
        }
        return All.Where(by.ContainsKey).Select(k => (k, by[k])).ToList();
    }
}
