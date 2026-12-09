using System.Diagnostics;
using FlowTray.Core;

namespace FlowTray;

/// <summary>
/// Memory per kind of program (Docker, browsers, Java, Windows...), read from
/// Windows' own process list at most every 30 seconds, off the UI thread. It
/// opens no process: the sizes come with the list itself.
/// </summary>
public static class MemScan
{
    const long EveryMs = 30_000;
    static long _at = long.MinValue / 2;
    static int _running;

    /// <summary>The last scan, or null before the first one ends.</summary>
    public static List<(string Kind, double Mb)>? Latest { get; private set; }

    /// <summary>Starts a scan in the background when the last one is old enough.</summary>
    public static void Kick(long now)
    {
        if (now - _at < EveryMs || Interlocked.Exchange(ref _running, 1) == 1) return;
        _at = now;
        Task.Run(() =>
        {
            try { Latest = Scan(); }
            finally { Interlocked.Exchange(ref _running, 0); }
        });
    }

    /// <summary>One scan, here and now (for a snapshot picture).</summary>
    public static void ScanNow()
    {
        _at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Latest = Scan();
    }

    static List<(string Kind, double Mb)> Scan()
    {
        var list = new List<(string, double)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { list.Add((p.ProcessName, p.WorkingSet64 / 1048576.0)); }
                catch (InvalidOperationException) { } // gone while being read
            }
        }
        return MemoryKinds.Sum(list);
    }
}
