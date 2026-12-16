using FlowTray.Core;

namespace FlowTray.Tests;

public class CoreTests
{
    const long Min = 60_000;
    const long Now = 1_800_000_000_000;

    static Sample S(long minutesAgo, double pct) => new() { At = Now - minutesAgo * Min, Pct = pct };

    static string Iso(long epochMs) => DateTimeOffset.FromUnixTimeMilliseconds(epochMs).ToString("o");

    [Fact]
    public void Parse_reads_cards_history_and_ram_and_drops_stale_sessions()
    {
        var json = $$"""
        {
          "scanner": { "id": "a", "until": 1 },
          "ram": { "perPid": { "10": 435 }, "totalMB": 23872, "freeMB": 12887, "gradle": { "count": 1, "mb": 900 }, "at": 5 },
          "h:2026-12-07": { "Piano": { "model": 1000, "tool": 500, "you": 0, "idle": 9, "costUsd": 1.5 } },
          "s:b": { "id": "b", "project": "Zeta", "phase": "model", "updatedAt": {{Now}}, "spent": { "model": 5 } },
          "s:a": { "id": "a", "project": "Alpha", "phase": "you", "waitingFor": "permission prompt", "updatedAt": {{Now - 1000}},
                   "pid": "10", "waits": { "count": 2, "kinds": { "permission prompt": 2 } },
                   "tasks": [{ "id": "1", "subject": "One", "status": "in_progress" }] },
          "s:old": { "id": "old", "project": "Gone", "phase": "idle", "updatedAt": {{Now - 91_000}} },
          "s:odd": "not a card"
        }
        """;

        var snap = StoreReader.Parse(json, Now);

        Assert.Equal(["Alpha", "Zeta"], snap.Cards.Select(c => c.Project)); // needs-you first, stale and odd ones out
        Assert.Equal(2, snap.Cards[0].Waits!.Kinds["permission prompt"]);
        Assert.Equal("One", snap.Cards[0].Tasks[0].Subject);
        Assert.Equal(12887, snap.Ram!.FreeMB);
        Assert.Equal(435, Calc.RamOf(snap.Ram, snap.Cards[0]));
        Assert.Equal(1500, snap.History["2026-12-07"]["Piano"].Active);
        Assert.Equal(0, snap.History["2026-12-07"]["Piano"].Waits); // a bucket saved before waits were counted
    }

    [Fact]
    public void Spent_counts_the_running_phase_up_to_now()
    {
        var c = new Card { Phase = "tool", Since = Now - 4 * Min, Spent = new() { ["model"] = 6 * Min, ["tool"] = Min } };

        var spent = Calc.Spent(c, Now);

        Assert.Equal(5 * Min, spent.Tool);
        Assert.Equal((55, 45, 0, 0), Calc.Split(spent));
        Assert.Null(Calc.Split(new Bucket()));
    }

    [Fact]
    public void Agent_work_adds_finished_phases_and_each_helper_s_running_one()
    {
        var c = new Card
        {
            AgentWork = new AgentWork { Model = 20 * Min, Tool = 60 * Min },
            Helpers =
            [
                new Helper { Phase = "tool", PhaseSince = Now - 10 * Min, Since = Now - 10 * Min, Spent = new AgentWork { Model = 10 * Min, Tool = 20 * Min } },
                new Helper { Phase = "idle", PhaseSince = Now - 30 * Min, Since = Now - 30 * Min, Spent = new AgentWork { Model = 5 * Min } },
            ],
        };

        var w = Calc.WorkOf(c, Now)!;

        Assert.Equal(20 * Min, w.Model); // the idle helper adds nothing
        Assert.Equal(70 * Min, w.Tool);
        var h = Calc.HelperWork(c.Helpers[0], Now);
        Assert.Equal((10 * Min, 30 * Min), (h.Model, h.Tool));
        Assert.Null(Calc.WorkOf(new Card { Helpers = [new Helper()] }, Now)); // an add-on before 0.7
    }

    [Fact]
    public void Time_waiting_on_background_agents_is_its_own_share()
    {
        // a card from add-on 0.6: the turn ended 30 minutes ago, its helpers still run
        var c = new Card { Phase = "agents", Since = Now - 30 * Min, Spent = new() { ["model"] = 6 * Min, ["tool"] = 4 * Min, ["agents"] = 60 * Min } };

        var spent = Calc.Spent(c, Now);

        Assert.Equal(90 * Min, spent.Agents);
        Assert.Equal(100 * Min, spent.Active);
        Assert.Equal((6, 4, 90, 0), Calc.Split(spent));
        Assert.Equal(Light.Working, Calc.LightOf([c], hasWarning: false));
        // no agent work recorded (before add-on 0.7): one Agents share
        Assert.Equal([("model", 6), ("tool", 4), ("agents", 90)], Calc.Shares(spent)!.Select(s => (s.Kind, s.Pct)));
    }

    [Fact]
    public void The_agents_share_is_divided_as_the_agents_own_work_was()
    {
        // 90 minutes waiting on agents whose work was 1 part model to 2 parts tools
        var b = new Bucket { Model = 6 * Min, Tool = 4 * Min, Agents = 90 * Min, AgentModel = 40 * Min, AgentTool = 80 * Min };

        Assert.Equal([("model", 6), ("tool", 4), ("agentModel", 30), ("agentTool", 60)], Calc.Shares(b)!.Select(s => (s.Kind, s.Pct)));
        Assert.Null(Calc.Shares(new Bucket()));

        // a live card: its agent work comes from its helpers
        var c = new Card { Phase = "idle", Spent = new() { ["agents"] = 30 * Min }, AgentWork = new AgentWork { Model = 10 * Min, Tool = 30 * Min } };
        Assert.Equal([("agentModel", 25), ("agentTool", 75)], Calc.Shares(Calc.Spent(c, Now))!.Select(s => (s.Kind, s.Pct)));
    }

    [Fact]
    public void Pace_warns_when_the_limit_fills_before_it_resets()
    {
        // 20 points in 40 minutes is 30 an hour: the last 30 points take an hour
        var limit = new Limit { Kind = "five_hour", PercentUsed = 70, ResetsAt = Iso(Now + 240 * Min) };
        var trail = new[] { S(300, 95), S(41, 50), S(1, 70) }; // 95 is from before the reset

        var pace = Calc.PaceOf(trail, limit, Now);

        Assert.Equal(30, pace!.PerHour, 3);
        Assert.Equal(Now + 59 * Min, pace.FullAt);
        Assert.Null(pace.AtReset);
    }

    [Fact]
    public void Pace_says_where_the_limit_stands_at_reset_when_it_does_not_fill()
    {
        // 2 points in 2 hours is 24 a day: 44% when it resets a day on
        var limit = new Limit { Kind = "seven_day", PercentUsed = 20, ResetsAt = Iso(Now + 24 * 60 * Min) };

        var pace = Calc.PaceOf([S(121, 18), S(1, 20)], limit, Now);

        Assert.Null(pace!.FullAt);
        Assert.Equal(44, pace.AtReset!.Value, 0);
        Assert.Equal("+24%/day", Fmt.PaceRate("seven_day", pace.PerHour));
    }

    [Fact]
    public void Pace_is_silent_on_a_short_flat_or_stale_trail()
    {
        var limit = new Limit { Kind = "five_hour", PercentUsed = 12 };

        Assert.Null(Calc.PaceOf([], limit, Now));
        Assert.Null(Calc.PaceOf([S(3, 10), S(1, 12)], limit, Now)); // under ten minutes
        Assert.Null(Calc.PaceOf([S(30, 12), S(1, 12)], limit, Now)); // not rising
        Assert.Null(Calc.PaceOf([S(200, 5), S(90, 12)], limit, Now)); // newest reading over an hour old
    }

    [Fact]
    public void Trail_merges_sessions_with_the_kept_trail_without_repeats()
    {
        var a = new Card { Burn = new() { ["five_hour"] = [S(20, 10), S(5, 14)] } };
        var b = new Card { Burn = new() { ["five_hour"] = [S(5, 14)] } };

        var trail = Calc.Trail([a, b], [S(40, 8), S(20, 10)], "five_hour");

        Assert.Equal([8, 10, 14], trail.Select(s => s.Pct));
    }

    [Fact]
    public void TrailStore_keeps_changes_and_starts_over_when_the_window_resets()
    {
        var store = new TrailStore(null);
        Limit[] at(double pct) => [new Limit { Kind = "five_hour", PercentUsed = pct }];

        store.Note(at(10), Now - 30 * Min, Now);
        store.Note(at(10), Now - 29 * Min, Now); // unchanged and under five minutes: skipped
        store.Note(at(15), Now - 20 * Min, Now);
        store.Note(at(15), Now - 20 * Min, Now); // the same reading again: skipped
        Assert.Equal([10, 15], store.Of("five_hour").Select(s => s.Pct));

        store.Note(at(2), Now - 10 * Min, Now); // fell: the window reset
        Assert.Equal([2], store.Of("five_hour").Select(s => s.Pct));
    }

    [Fact]
    public void TrailStore_survives_a_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flowtray-test-{Guid.NewGuid():N}", "trail.json");
        try
        {
            new TrailStore(path).Note([new Limit { Kind = "seven_day", PercentUsed = 66 }], Now - Min, Now);

            Assert.Equal(66, new TrailStore(path).Of("seven_day").Single().Pct);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void RamAdvice_names_the_biggest_session_that_is_not_working()
    {
        var ram = new RamInfo { FreeMB = 1500, TotalMB = 16000, PerPid = new() { ["1"] = 900, ["2"] = 600, ["3"] = 300 } };
        Card[] cards =
        [
            new() { Project = "Busy", Phase = "tool", Pid = "1" },
            new() { Project = "Quiet", Phase = "idle", Pid = "2" },
            new() { Project = "Small", Phase = "you", Pid = "3" },
        ];

        Assert.Equal("Memory low: 1.5 GB free. Consider closing Quiet (600 MB, idle)", Calc.RamAdvice(ram, cards));
        Assert.Null(Calc.RamAdvice(new RamInfo { FreeMB = 8000, TotalMB = 16000 }, cards));
    }

    [Fact]
    public void SumHistory_totals_the_days_asked_for_and_ranks_projects()
    {
        var today = new DateTime(2026, 12, 8);
        var history = new Dictionary<string, Dictionary<string, Bucket>>
        {
            ["2026-12-08"] = new() { ["A"] = new() { Model = 10, CostUsd = 1, Waits = 2, Prompts = 1 } },
            ["2026-12-07"] = new() { ["A"] = new() { Tool = 5 }, ["B"] = new() { Model = 40, You = 10 } },
            ["2026-11-30"] = new() { ["C"] = new() { Model = 999 } }, // outside the week
        };

        var (total, projects) = Calc.SumHistory(history, today, 7);

        Assert.Equal(65, total.Active);
        Assert.Equal(2, total.Waits);
        Assert.Equal(["B", "A"], projects.Select(p => p.Project));
        Assert.Equal(15, projects[1].Sum.Active);
        Assert.Equal(10, Calc.DayTotal(history, "2026-12-08").Active);
    }

    [Fact]
    public void Light_puts_someone_waiting_above_a_warning_above_work()
    {
        Card[] waiting = [new() { Phase = "model" }, new() { Phase = "you" }];
        Card[] working = [new() { Phase = "idle" }, new() { Phase = "tool" }];
        Card[] idle = [new() { Phase = "idle" }];

        Assert.Equal(Light.NeedsYou, Calc.LightOf(waiting, hasWarning: true));
        Assert.Equal(Light.Warning, Calc.LightOf(working, hasWarning: true));
        Assert.Equal(Light.Working, Calc.LightOf(working, hasWarning: false));
        Assert.Equal(Light.Idle, Calc.LightOf(idle, hasWarning: false));
        Assert.Equal(Light.Idle, Calc.LightOf([], hasWarning: false));
    }

    [Fact]
    public void A_window_shares_the_popup_area_only_when_it_lies_over_it()
    {
        var popup = (L: 1528, T: 91, R: 1908, B: 1020);

        Assert.True(Area.Overlaps(popup, (-8, -8, 1928, 1040))); // maximised on the same screen
        Assert.True(Area.Overlaps(popup, (1200, 300, 1700, 800))); // partly over it
        Assert.False(Area.Overlaps(popup, (0, 0, 1535, 1040))); // snapped beside it: only its unseen edge reaches in
        Assert.False(Area.Overlaps(popup, (1920, 0, 3840, 1080))); // on the next screen
        Assert.False(Area.Overlaps(popup, (-32000, -32000, -31840, -31972))); // minimised
    }

    [Fact]
    public void Formats_read_as_the_pane_does()
    {
        Assert.Equal("45s", Fmt.Brief(45_000));
        Assert.Equal("2m", Fmt.Brief(2 * Min));
        Assert.Equal("1h05", Fmt.Mins(65 * Min));
        Assert.Equal("1.5 GB", Fmt.Gb(1536));
        Assert.Equal("435 MB", Fmt.Gb(435));
        Assert.Equal("1 wait", Fmt.Plural(1, "wait"));
        Assert.Equal("3 waits", Fmt.Plural(3, "wait"));
        Assert.Equal("850", Fmt.Tokens(850));
        Assert.Equal("108k", Fmt.Tokens(108_400));
        Assert.Equal("1M", Fmt.Tokens(1_000_000));
        Assert.Equal("1.5M", Fmt.Tokens(1_500_000));
    }

    static Card C(string id, string project, string phase = "idle", string model = "claude-opus-5-5", double modelMs = 0, double toolMs = 0) =>
        new() { Id = id, Project = project, Phase = phase, Model = model, Since = Now, Spent = new() { ["model"] = modelMs, ["tool"] = toolMs } };

    [Fact]
    public void Groups_put_needs_you_first_and_sum_time()
    {
        var cards = new List<Card>
        {
            C("a", "alpha", modelMs: 10),
            C("b", "Piano", "you"),
            C("c", "alpha", toolMs: 30),
            C("d", "Beta"),
        };

        var groups = Calc.Groups(cards, Now);

        Assert.Equal(["Piano", "alpha", "Beta"], groups.Select(g => g.Project));
        Assert.Equal(["a", "c"], groups[1].Cards.Select(c => c.Id));
        Assert.Equal(10, groups[1].Spent.Model);
        Assert.Equal(30, groups[1].Spent.Tool);
    }

    [Fact]
    public void StepsOf_counts_and_finds_current()
    {
        var c = C("a", "p");
        Assert.Null(Calc.StepsOf(c));

        c.Tasks = [new() { Status = "completed" }, new() { Status = "completed" }, new() { Status = "in_progress" }, new() { Status = "pending" }];
        Assert.Equal(new Steps(2, 4, 2), Calc.StepsOf(c));

        c.Tasks = [new() { Status = "completed" }, new() { Status = "pending" }];
        Assert.Equal(new Steps(1, 2, null), Calc.StepsOf(c));
    }

    [Fact]
    public void Label_shortens_model()
    {
        Assert.Equal("Opus 5.5", Calc.Label(C("a", "p", model: "claude-opus-5-5"), -1));
        Assert.Equal("Sonnet 5.5 #2", Calc.Label(C("a", "p", model: "claude-sonnet-5-5"), 1));
        Assert.Equal("Fable 5.2", Calc.Label(C("a", "p", model: "claude-fable-5-2"), -1));
        Assert.Equal("gpt-x #1", Calc.Label(C("a", "p", model: "gpt-x"), 0));
        Assert.Equal("Opus 5.5", Calc.Label(C("a", "p", model: "Opus 5.5"), -1));
        Assert.Equal("Opus 5.5", Calc.Label(C("a", "p", model: "claude-opus-5-5[1m]"), -1));
    }

    [Fact]
    public void Order_drops_unknown_and_appends_missing()
    {
        string[] all = ["sessions", "usage", "memory", "history"];
        Assert.Equal(all, Calc.Order(null, all));
        Assert.Equal(["history", "usage", "sessions", "memory"], Calc.Order(["history", "bogus", "usage", "history"], all));
    }

    [Fact]
    public void Processes_sort_into_memory_kinds()
    {
        Assert.Equal("Claude", MemoryKinds.Of("claude"));
        Assert.Equal("Docker", MemoryKinds.Of("VmmemWSL"));
        Assert.Equal("Docker", MemoryKinds.Of("com.docker.backend"));
        Assert.Equal("Browsers", MemoryKinds.Of("msedge"));
        Assert.Equal("Browsers", MemoryKinds.Of("chrome"));
        Assert.Equal("Java", MemoryKinds.Of("java"));
        Assert.Equal("Windows", MemoryKinds.Of("svchost"));
        Assert.Equal("Windows", MemoryKinds.Of("Memory Compression"));
        Assert.Equal("Other", MemoryKinds.Of("Spotify"));
    }

    [Fact]
    public void Memory_kinds_sum_in_a_fixed_order()
    {
        var sums = MemoryKinds.Sum([("chrome", 300), ("svchost", 50), ("chrome", 200), ("java", 1000), ("Spotify", 10)]);

        Assert.Equal(["Browsers", "Java", "Windows", "Other"], sums.Select(s => s.Kind)); // MemoryKinds.All order, empty ones left out
        Assert.Equal(500, sums[0].Mb);
    }

    [Fact]
    public void A_saved_spot_must_lie_on_a_real_screen()
    {
        // a 1920x1080 laptop left of a 2560x1440 monitor, tops aligned
        (double L, double T, double R, double B)[] screens = [(0, 0, 1920, 1040), (1920, 0, 4480, 1400)];

        Assert.True(Area.OnAnyScreen(100, 100, screens));
        Assert.True(Area.OnAnyScreen(3000, 1200, screens));
        Assert.False(Area.OnAnyScreen(500, 1200, screens)); // below the laptop: inside the virtual screen, on no monitor
        Assert.False(Area.OnAnyScreen(-500, 100, screens));
    }
}
