using System.Text.Json.Nodes;
using PyCompat;
using WinBackground;
using static TeamLeave.Tests.Fixtures;

namespace TeamLeave.Tests;

/// <summary>1.17.0: the pause gate (background-tools-lib's WriteDoor, through Pausing) before every live write. A sync
/// writes no calendar entry while paused (re-derived after it), and an approval by rule held while paused is left with
/// you for good; approve ID --yes goes through a soft pause and is refused by a hard one. Everyone here is made up.</summary>
public sealed class PauseTests
{
    private const string Rules = "[approvals]\nact = true\nmax_per_run = 5\ntypes = [\"Holiday\", \"My Birthday\"]\n";
    private static readonly DateTime Now = new(2026, 11, 12, 10, 0, 0);

    private readonly List<string> lines = [];
    private readonly List<string> alerts = [];

    private static Config Settings(string extra = Rules)
    {
        var c = Config(Fixtures.Settings.Replace("max_deletes = 3",
            "max_deletes = 3\nstate_file = \"state.json\"\nlog_file = \"log.txt\"\npause_file = \"pause.json\"") + extra
            + "[review]\nfile = \"review.json\"\nsource = \"team-leave\"\n");
        return TeamLeave.Config.Load(c.Path);
    }

    private static void Pause(Config c, string scope = "all", bool hard = false) =>
        File.WriteAllBytes(c.PauseFile!, PauseState.Empty.With(scope, new DateTimeOffset(Now.AddHours(-1)), null, "Kestrel week", hard).ToBytes());

    private static void Resume(Config c) => File.Delete(c.PauseFile!);

    /// <summary>A request the rules approve (A1), and leave already approved with no entry yet (B3).</summary>
    private static FakePeopleFirst Team() => new FakePeopleFirst()
        .Add(Jordan, Event("A1", "2026-12-01", "2026-12-02", state: "AwaitingApproval"))
        .Add(Robin, Event("B3", "2026-12-15", "2026-12-15"));

    private JsonObject Sync(Config c, FakePeopleFirst pf, RecordingGraph graph) =>
        Runner.Run(c, graph, WriteDoor.Live(graph, "Europe/London"), (_, _, _) => throw new InvalidOperationException("opened, not read"),
            lines.Add, hook: true, now: () => Now, today: Today, alert: (t, _) => alerts.Add(t), open: (_, _) => pf)!;

    private static List<string> Writes(RecordingGraph graph) => graph.Calls.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal)).ToList();

    private static List<JsonObject> Items(Config c, string source) =>
        new ReviewQueue.QueueFile(Path.Combine(Path.GetDirectoryName(c.Path)!, "review.json")).Items(source).ToList();

    [Fact]
    public void Paused_a_sync_writes_no_entry_and_an_approval_by_rule_is_left_with_you_for_good()
    {
        var c = Settings();
        var pf = Team();
        Pause(c);
        var graph = new RecordingGraph();
        var report = Sync(c, pf, graph);

        Assert.Empty(pf.Posts);
        Assert.Empty(Writes(graph));
        var asked = Assert.Single(report["approvals"]!["asked"]!.AsArray())!;
        Assert.Equal("A1", Py.Str(asked["id"]));
        Assert.Equal("it came in while approvals by rule were paused (paused (all) since 09:00, until resumed: Kestrel week), "
                     + "so it's yours to decide, even after the pause", Py.Str(asked["reasons"]![0]));
        Assert.Equal("asked", Py.Str(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]!["outcome"]));
        Assert.Empty(report["added"]!.AsArray());
        Assert.Equal("0 added, 0 changed, 0 removed, 0 unchanged; paused: would add 1, nothing written", Py.Str(report["summary"]));
        Assert.Contains("leave entry: held, nothing sent (paused (all) since 09:00, until resumed: Kestrel week; by auto)", lines);
        Assert.Contains("leave approval: held, nothing sent (paused (all) since 09:00, until resumed: Kestrel week; by auto)", lines);

        // The approval is raised for you (and counted in pause/held); the entry isn't, as the next sync re-derives it.
        var held = Assert.Single(Items(c, "pause"));
        Assert.Equal("calendar-team-leave-sync: 1 leave approval held while paused", Py.Str(held["title"]));
        Assert.Single(Items(c, "team-leave"), i => Py.Str(i["type"]) == "approval-needed");
        Assert.DoesNotContain(Items(c, "team-leave"), i => Py.Str(i["type"]) == "added");
        Assert.Equal(["A leave request needs you"], alerts);

        // Nothing in the log or the state names anyone.
        var state = File.ReadAllText(c.StateFile);
        foreach (var name in new[] { "Jordan", "Robin", "Holiday" })
        {
            Assert.DoesNotContain(name, state);
            Assert.DoesNotContain(lines, l => l.Contains(name, StringComparison.Ordinal));
        }

        // Paused again next run: the approval isn't asked twice, and the count stays at one.
        Sync(c, pf, new RecordingGraph());
        Assert.Equal("calendar-team-leave-sync: 1 leave approval held while paused", Py.Str(Assert.Single(Items(c, "pause"))["title"]));

        // Resumed: the entry is written; the request stays with you, never approved by the rules.
        Resume(c);
        graph = new RecordingGraph();
        report = Sync(c, pf, graph);
        Assert.Empty(pf.Posts);
        Assert.Single(Writes(graph), w => w.StartsWith("POST /me/events {\"subject\": \"Robin Hall annual leave\"", StringComparison.Ordinal));
        Assert.Equal("1 added, 0 changed, 0 removed, 0 unchanged", Py.Str(report["summary"]));
        Assert.Equal("asked", Py.Str(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]!["outcome"]));
    }

    [Fact]
    public void Another_tools_pause_holds_nothing_and_neither_does_journal_mode()
    {
        var c = Settings();
        var pf = Team();
        Pause(c, "calendar-room-booking");
        var graph = new RecordingGraph();
        var report = Sync(c, pf, graph);
        Assert.Single(pf.Posts);
        Assert.Equal(2, Writes(graph).Count);   // A1 approved and put in, and B3
        Assert.Empty(Items(c, "pause"));

        // Journal mode sends nothing, so the pause isn't asked: it records what it would send, as ever.
        var c2 = Settings();
        Pause(c2);
        var journal = WriteDoor.Journaling("Europe/London");
        Runner.Run(c2, new RecordingGraph(), journal, (_, _, _) => throw new InvalidOperationException(), lines.Add, now: () => Now, today: Today,
            alert: (_, _) => { }, open: (_, _) => Team());
        Assert.Equal(["POST people-first:" + FakePeopleFirst.CreateHref + "&annotate=t", "POST /me/events"],
            journal.Journal.Select(j => $"{j.Method} {j.Url}"));   // the approval, and B3's entry (A1 isn't approved in journal mode)
        Assert.Empty(Items(c2, "pause"));
    }

    [Fact]
    public void A_pause_file_that_wont_read_holds_a_sync()
    {
        var c = Settings();
        var pf = Team();
        File.WriteAllText(c.PauseFile!, "not json");
        var graph = new RecordingGraph();
        var report = Sync(c, pf, graph);
        Assert.Empty(pf.Posts);
        Assert.Empty(Writes(graph));
        Assert.Contains("the pause file", Py.Str(report["approvals"]!["asked"]![0]!["reasons"]![0]));
        Assert.Contains("(the pause file can't be read)", Py.Str(Assert.Single(Items(c, "pause"))["title"]));
    }

    [Fact]
    public void Approve_yes_goes_through_a_soft_pause_and_a_hard_one_or_a_broken_file_refuses_it()
    {
        var c = Settings();
        var pf = Team();

        Pause(c, hard: true);
        var (code, output, _, _) = ApprovalCliTests.Cli(c, pf, FakeSyncTask.For(c, "Ready"), ["approve", "A1"]);
        Assert.Equal(0, code);
        Assert.Contains("  Paused:   paused hard (all) since 09:00, until resumed: Kestrel week: --yes is refused while it lasts", output);
        string error;
        (code, output, error, _) = ApprovalCliTests.Cli(c, pf, FakeSyncTask.For(c, "Ready"), ["approve", "A1", "--yes"]);
        Assert.Equal(2, code);
        Assert.Empty(pf.Posts);
        Assert.Contains("Paused hard (all) since 09:00, until resumed: Kestrel week: held, nothing sent. `right-hand resume` first.", error);
        Assert.Empty(Items(c, "pause"));   // by hand: you're there
        Assert.Null(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]);

        File.WriteAllText(c.PauseFile!, "{}");
        (code, _, error, _) = ApprovalCliTests.Cli(c, pf, FakeSyncTask.For(c, "Ready"), ["approve", "A1", "--yes"]);
        Assert.Equal(2, code);
        Assert.Empty(pf.Posts);
        Assert.Contains("`right-hand resume` rewrites it.", error);

        Pause(c);
        var task = FakeSyncTask.For(c, "Ready");
        (code, output, _, _) = ApprovalCliTests.Cli(c, pf, task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.Single(pf.Posts);
        Assert.Contains("Paused (all) since 09:00, until resumed: Kestrel week: this goes because you ran it by hand.", output);
        // The sync it would start would hold its writes: not started, and said.
        Assert.Contains("It goes into your calendar at the next sync (calendar writes are paused: the first sync after the pause puts it in).", output);
        Assert.Equal(0, task.Starts);
    }

    [Fact]
    public void Pause_file_comes_from_the_base_and_capabilities_says_pause()
    {
        var c = Settings();
        var folder = Path.GetDirectoryName(c.Path)!;
        File.WriteAllText(Path.Combine(folder, "base-config.toml"), "pause_file = \"from-base.json\"\norg_domains = [\"example.com\"]\n");
        var own = Path.Combine(folder, "own.toml");
        File.WriteAllText(own, "base = \"base-config.toml\"\n" + Fixtures.Settings);
        Assert.Equal(Path.Combine(folder, "from-base.json"), TeamLeave.Config.Load(own).PauseFile);

        var output = new StringWriter();
        Assert.Equal(0, TeamLeave.Cli.Run(["capabilities"], new CliHost { Out = output, Err = output }));
        Assert.Equal("pause\n", output.ToString().ReplaceLineEndings("\n"));
    }
}
