using System.Text.Json;

namespace FlowTray.Core;

// The shapes the Follow the Flow add-on writes to its shared store
// (follow-the-flow/types/index.d.ts). Every field has a default, so a card
// written by an older version of the add-on still reads.

public sealed class Limit
{
    public string Kind { get; set; } = "";
    public double PercentUsed { get; set; }
    public string? ResetsAt { get; set; }
}

/// <summary>Subagent work in milliseconds: on the model, and on tools. Agents side by side each count.</summary>
public sealed class AgentWork
{
    public double Model { get; set; }
    public double Tool { get; set; }
    public double All => Model + Tool;
}

public sealed class Helper
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Model { get; set; } = "";
    public string Activity { get; set; } = "";
    public long Since { get; set; }
    /// <summary>model, tool or idle (between its turns), and since when; add-on 0.7 on.</summary>
    public string? Phase { get; set; }
    public long? PhaseSince { get; set; }
    /// <summary>Its own work so far, the running phase not yet added.</summary>
    public AgentWork? Spent { get; set; }
}

public sealed class TaskItem
{
    public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? ActiveForm { get; set; }
    public string Status { get; set; } = "pending";
}

public sealed class Waits
{
    public int Count { get; set; }
    public Dictionary<string, int> Kinds { get; set; } = new();
}

/// <summary>One reading of a plan limit: when (epoch ms), and the percentage used then.</summary>
public sealed class Sample
{
    public long At { get; set; }
    public double Pct { get; set; }
}

public sealed class Card
{
    public string Id { get; set; } = "";
    public string? Pid { get; set; }
    public string Project { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>model, tool, agents (turn over, background agents running), you or idle.</summary>
    public string Phase { get; set; } = "idle";
    public string Activity { get; set; } = "";
    public string? WaitingFor { get; set; }
    public long Since { get; set; }
    public long UpdatedAt { get; set; }
    public Dictionary<string, double> Spent { get; set; } = new();
    public double? CostUsd { get; set; }
    public double? ContextPercent { get; set; }
    /// <summary>Tokens the last response was answered over, and the model's window (add-on 0.5.3 on).</summary>
    public double? ContextTokens { get; set; }
    public double? ContextWindow { get; set; }
    public List<Limit> Limits { get; set; } = new();
    public long? MeasuredAt { get; set; }
    public List<Helper> Helpers { get; set; } = new();
    /// <summary>Every subagent's work since the session started, the running phases not yet added (add-on 0.7 on).</summary>
    public AgentWork? AgentWork { get; set; }
    public List<TaskItem> Tasks { get; set; } = new();
    public Waits? Waits { get; set; }
    public Dictionary<string, List<Sample>>? Burn { get; set; }
}

public sealed class Gradle
{
    public int Count { get; set; }
    public double Mb { get; set; }
}

public sealed class RamInfo
{
    public long At { get; set; }
    public double FreeMB { get; set; }
    public double TotalMB { get; set; }
    public Dictionary<string, double> PerPid { get; set; } = new();
    public Gradle Gradle { get; set; } = new();
}

/// <summary>One project's totals for one day: milliseconds per phase, dollars, waits.</summary>
public sealed class Bucket
{
    public double Model { get; set; }
    public double Tool { get; set; }
    /// <summary>The main turn over, its background agents still running (add-on 0.6 on; 0 before).</summary>
    public double Agents { get; set; }
    public double You { get; set; }
    public double Idle { get; set; }
    public double CostUsd { get; set; }
    public double Waits { get; set; }
    public double Prompts { get; set; }
    /// <summary>The subagents' own work that day (add-on 0.7 on), apart from the session's time.</summary>
    public double AgentModel { get; set; }
    public double AgentTool { get; set; }

    public double Active => Model + Tool + Agents + You;

    public void Add(Bucket b)
    {
        Model += b.Model;
        Tool += b.Tool;
        Agents += b.Agents;
        You += b.You;
        Idle += b.Idle;
        CostUsd += b.CostUsd;
        Waits += b.Waits;
        Prompts += b.Prompts;
        AgentModel += b.AgentModel;
        AgentTool += b.AgentTool;
    }
}

/// <summary>Everything read from the store at one moment.</summary>
public sealed class Snapshot
{
    /// <summary>Live sessions: needs-you first, then by project.</summary>
    public List<Card> Cards { get; } = new();
    public RamInfo? Ram { get; set; }
    /// <summary>Daily buckets by local date (YYYY-MM-DD), then by project.</summary>
    public Dictionary<string, Dictionary<string, Bucket>> History { get; } = new();
}

public static class StoreReader
{
    /// <summary>A session silent for this long has gone away without saying so.</summary>
    public const long StaleMs = 90_000;

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The add-on's store file: the engine keeps one JSON file per plugin under
    /// ~/.claude/plugins/store, named after the plugin and where it was
    /// installed from. The most recently written one is the live one.
    /// </summary>
    public static string? FindFile(string? dir = null)
    {
        dir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "plugins", "store");
        if (!Directory.Exists(dir)) return null;
        return new DirectoryInfo(dir)
            .GetFiles("follow-the-flow_*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    /// <summary>
    /// Reads the file while sessions may be writing it. Null when it is missing
    /// or caught half written: the caller keeps what it last read.
    /// </summary>
    public static Snapshot? ReadFile(string path, long now)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd(), now);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The store is one flat object: `s:&lt;id&gt;` cards, `h:&lt;day&gt;` history, `ram`.</summary>
    public static Snapshot Parse(string json, long now)
    {
        var snap = new Snapshot();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return snap;
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            try
            {
                if (p.Name.StartsWith("s:"))
                {
                    var c = p.Value.Deserialize<Card>(Json);
                    if (c is not null && now - c.UpdatedAt <= StaleMs) snap.Cards.Add(c);
                }
                else if (p.Name.StartsWith("h:"))
                {
                    var day = p.Value.Deserialize<Dictionary<string, Bucket>>(Json);
                    if (day is not null) snap.History[p.Name[2..]] = day;
                }
                else if (p.Name == "ram")
                {
                    snap.Ram = p.Value.Deserialize<RamInfo>(Json);
                }
            }
            catch (JsonException)
            {
                // one odd entry does not hide the rest
            }
        }
        snap.Cards.Sort((a, b) =>
        {
            var byNeed = (a.Phase == "you" ? 0 : 1).CompareTo(b.Phase == "you" ? 0 : 1);
            return byNeed != 0 ? byNeed : string.Compare(a.Project, b.Project, StringComparison.OrdinalIgnoreCase);
        });
        return snap;
    }
}
