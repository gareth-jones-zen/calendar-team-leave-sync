using System.Runtime.CompilerServices;
using PyCompat;
using WinBackground;
using static TeamLeave.Tests.Fixtures;

namespace TeamLeave.Tests;

/// <summary>No test touches a real Task Scheduler task: RIGHT_HAND_TASKS=off for the whole test run, so even a
/// CliHost left with its real tasks changes nothing (and approve --yes doesn't look for the sync task at all). Tests
/// that want a task give a fake and say tasks are on through their own Env.</summary>
internal static class TasksOffForTests
{
    [ModuleInitializer]
    internal static void Init() => Environment.SetEnvironmentVariable(TaskFolder.GuardVariable, "off");
}

/// <summary>The sync task as approve --yes sees it: what Status says each time it's read (the last state repeats; a
/// null state, the task has gone), and each Start. Null command: there's no task.</summary>
public sealed class FakeSyncTask(string? command, params string?[] states) : ITask
{
    public int Reads, Starts;
    public Exception? StartFails;

    /// <summary>Called at each Status and Start: what the test checks while the task is being looked at.</summary>
    public Action? OnTouch;

    /// <summary>The task as autostart registers it for these settings, in these states.</summary>
    public static FakeSyncTask For(Config c, params string?[] states) =>
        new($"C:\\Users\\alex\\AppData\\Local\\Programs\\calendar-team-leave-sync\\calendar-team-leave-sync-background.exe "
            + $"--config \"{PyPath.Resolve(c.Path)}\" sync --hook --scheduled", states);

    public static FakeSyncTask None() => new(null);

    public string Name => TeamLeave.Autostart.TaskName;
    public string Enable(string exe, IReadOnlyList<string> args, string? workingDir) => throw new InvalidOperationException("approve never registers a task");
    public bool Disable() => throw new InvalidOperationException("approve never removes a task");
    public bool Stop() => throw new InvalidOperationException("approve never stops a task");

    public bool Start()
    {
        OnTouch?.Invoke();
        if (StartFails is { } error)
            throw error;
        Starts++;
        return command is not null;
    }

    public IReadOnlyDictionary<string, string>? Status()
    {
        OnTouch?.Invoke();
        if (command is null)
            return null;
        var state = states[Math.Min(Reads, states.Length - 1)];
        Reads++;
        return state is null ? null : new Dictionary<string, string> { ["state"] = state, ["command"] = command, ["last_run"] = "", ["last_result"] = "" };
    }
}

/// <summary>1.16.0: approve --yes, once People First shows the leave approved, starts the sync task, so the entry is in
/// the calendar in a minute rather than at the next hourly sync; anything that stops it says the next sync does it.</summary>
public sealed partial class ApprovalCliTests
{
    private const string Later = "It goes into your calendar at the next sync";

    private static string LastLine(string output) => output.Split("\r\n")[^2];

    [Fact]
    public void approved_by_hand_starts_the_sync_task_once()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Ready");
        var (code, output, error, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal("Approved: Jordan Lee annual leave 01/12 to 02/12. Syncing now: it'll be in your calendar in a minute or so.", LastLine(output));
        Assert.Equal((1, 1), (task.Reads, task.Starts));
        Assert.Contains("approve: sync task started\n", File.ReadAllText(c.LogFile).ReplaceLineEndings("\n"));
        Assert.Equal("approved", Py.Str(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]!["outcome"]));
    }

    [Fact]
    public void the_run_lock_is_free_before_the_task_is_looked_at()
    {
        // A sync the task starts (or one already waiting for the lock) must get the run lock at once, and read People
        // First after the approval.
        var c = Settled();
        var task = FakeSyncTask.For(c, "Ready");
        var free = new List<bool>();
        task.OnTouch = () => free.Add(Task.Run(() =>
        {
            using var other = new NamedLock(Runner.RunLockName(c));
            return other.Acquire(0);
        }).GetAwaiter().GetResult());
        Assert.Equal(0, Cli(c, Team(), task, ["approve", "A1", "--yes"]).Code);
        Assert.Equal(new[] { true, true }, free);   // the Status read, then the Start
    }

    [Fact]
    public void no_task_goes_in_at_the_next_sync()
    {
        var c = Settled();
        var task = FakeSyncTask.None();
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.Equal($"Approved: Jordan Lee annual leave 01/12 to 02/12. {Later} (there's no scheduled sync to start: `autostart on` sets one up).",
            LastLine(output));
        Assert.Equal(0, task.Starts);
        Assert.Contains("approve: sync not started (no task); the next sync puts it in the calendar", File.ReadAllText(c.LogFile));
    }

    [Fact]
    public void tasks_off_never_looks_at_the_task()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Ready");
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"], tasksOff: true);
        Assert.Equal(0, code);
        Assert.Equal($"Approved: Jordan Lee annual leave 01/12 to 02/12. {Later} (tasks are off here: RIGHT_HAND_TASKS=off).", LastLine(output));
        Assert.Equal((0, 0), (task.Reads, task.Starts));
    }

    [Fact]
    public void a_sync_already_running_is_waited_for_then_the_task_started()
    {
        // Task Scheduler would drop a start while it runs, and it may have read People First before the approval.
        var c = Settled();
        var task = FakeSyncTask.For(c, "Running", "Running", "Ready");
        var waits = new List<TimeSpan>();
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"], waits: waits);
        Assert.Equal(0, code);
        Assert.Equal("Approved: Jordan Lee annual leave 01/12 to 02/12. A sync was already running, so another has started now it's finished: "
                     + "it'll be in your calendar in a minute or so.", LastLine(output));
        Assert.Equal(new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3) }, waits);
        Assert.Equal((3, 1), (task.Reads, task.Starts));
        Assert.Contains("approve: sync task started, once the sync that was running had finished", File.ReadAllText(c.LogFile));
    }

    [Fact]
    public void a_sync_still_running_after_a_minute_is_left_to_it_or_the_next()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Running");
        var waits = new List<TimeSpan>();
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"], waits: waits);
        Assert.Equal(0, code);
        Assert.Equal("Approved: Jordan Lee annual leave 01/12 to 02/12. A sync is running now and may have read People First before the approval: "
                     + "that sync or the next puts it in your calendar.", LastLine(output));
        Assert.Equal(20, waits.Count);
        Assert.Equal(TimeSpan.FromMinutes(1), waits.Aggregate(TimeSpan.Zero, (a, b) => a + b));
        Assert.Equal(0, task.Starts);
        Assert.Contains("approve: a sync was still running after a minute, so another wasn't started", File.ReadAllText(c.LogFile));
    }

    [Fact]
    public void a_task_that_goes_while_waiting_is_no_task()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Running", null);   // removed (autostart off) while the running sync finished
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.EndsWith($"{Later} (there's no scheduled sync to start: `autostart on` sets one up).", LastLine(output));
        Assert.Equal((2, 0), (task.Reads, task.Starts));
    }

    [Fact]
    public void a_task_for_other_settings_isnt_started()
    {
        // A test copy run on its own settings never starts the installed task, which syncs the owner's.
        var c = Settled();
        var task = new FakeSyncTask("C:\\x\\calendar-team-leave-sync-background.exe --config C:\\Users\\alex\\other.toml sync --hook --scheduled", "Ready");
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.EndsWith($"{Later} (the scheduled sync is for other settings).", LastLine(output));
        Assert.Equal(0, task.Starts);
    }

    [Fact]
    public void a_task_turned_off_isnt_started()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Disabled");
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.EndsWith($"{Later} (the scheduled sync is turned off in Task Scheduler).", LastLine(output));
        Assert.Equal(0, task.Starts);
    }

    [Fact]
    public void a_refused_start_leaves_the_approval_standing()
    {
        var c = Settled();
        var task = FakeSyncTask.For(c, "Ready");
        task.StartFails = new TaskChangeException("Couldn't start the task: Access is denied.", retry: true);
        var (code, output, error, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal($"Approved: Jordan Lee annual leave 01/12 to 02/12. {Later} (the scheduled sync couldn't be started: Couldn't start the task: Access is denied).",
            LastLine(output));
        Assert.Equal("approved", Py.Str(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]!["outcome"]));
    }

    [Fact]
    public void outside_the_schedule_nothing_is_started()
    {
        // The task's run would do nothing then (a scheduled sync outside [schedule] exits at once). Now is 10:00.
        var c = Settled(Rules + "[schedule]\nhours = \"18:00-22:00\"\n");
        var task = FakeSyncTask.For(c, "Ready");
        var (code, output, _, _) = Cli(c, Team(), task, ["approve", "A1", "--yes"]);
        Assert.Equal(0, code);
        Assert.EndsWith($"{Later} (the scheduled sync doesn't run at this time).", LastLine(output));
        Assert.Equal((0, 0), (task.Reads, task.Starts));
    }

    [Fact]
    public void nothing_is_started_unless_people_first_shows_it_approved()
    {
        var c = Settled();
        var pf = Team();
        var task = FakeSyncTask.For(c, "Ready");
        pf.OnPost = (_, _) => throw new TimeoutException("timed out");   // sent, answer lost: unconfirmed
        Assert.Equal(2, Cli(c, pf, task, ["approve", "A1", "--yes"]).Code);
        Assert.Equal(2, Cli(c, Team(), task, ["approve", "A2", "--yes"]).Code);   // not waiting: nothing sent
        Assert.Equal(2, Cli(c, Team(), task, ["--writes", "refuse", "approve", "A1", "--yes"]).Code);
        var journal = Path.Combine(Path.GetDirectoryName(c.Path)!, "journal.log");
        Assert.Equal(0, Cli(c, Team(), task, ["--writes", "journal", "--journal", journal, "approve", "A1", "--yes"]).Code);
        Assert.Equal(0, Cli(c, Team(), task, ["approve", "A1"]).Code);   // the preview
        Assert.Equal((0, 0), (task.Reads, task.Starts));
    }

    [Fact]
    public void the_real_task_is_never_reached_in_tests()
    {
        // The default CliHost (the real Task Scheduler) with the test run's RIGHT_HAND_TASKS=off: tasks off, and no task read.
        Assert.True(TaskFolder.ChangesOff());
        var c = Settled();
        var output = new StringWriter();
        var code = TeamLeave.Cli.Run(["--config", c.Path, "approve", "A1", "--yes"], new CliHost
        {
            Out = output, Err = new StringWriter(), OpenPeopleFirst = (_, _) => Team(), Notify = (_, _) => { },
            Now = () => new DateTime(2026, 11, 12, 10, 0, 0),
        });
        Assert.Equal(0, code);
        Assert.EndsWith($"{Later} (tasks are off here: RIGHT_HAND_TASKS=off).", LastLine(output.ToString()));
    }
}
