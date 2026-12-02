using System.Runtime.CompilerServices;
using PyCompat;
using WinBackground;
using static TeamLeave.Tests.Fixtures;

namespace TeamLeave.Tests;

/// <summary>No test depends on when the machine running it woke: scheduled runs see no wake unless a test gives one.</summary>
internal static class NoWakeForTests
{
    [ModuleInitializer]
    internal static void Init() => Runner.SettleSource = new Settling(new FakeWakes(null), cacheFor: TimeSpan.Zero);
}

/// <summary>Wakes and the logon as a test says.</summary>
public sealed class FakeWakes(DateTime? wakeUtc) : IWakeSource
{
    public DateTime? LastWakeUtc() => wakeUtc;

    public DateTime? LogonUtc() => null;
}

/// <summary>1.15.0: a scheduled run just after a wake retries a sign-in failure quietly, and notifies only one that
/// lasts past the window (30 Nov 2026 09:05: People First's sign-in timed out as the laptop woke; 09:13 was fine).</summary>
public sealed class SettleTests
{
    private readonly Config c = Config();
    private readonly List<(string Title, List<string> Lines)> alerts = [];
    private readonly List<string> logged = [];
    private readonly RecordingGraph graph = new();
    private DateTime utc = new(2026, 11, 30, 9, 5, 40, DateTimeKind.Utc);   // 40 s after the wake below

    private SettleOptions Settle(DateTime? wake) => new()
    {
        What = "sync",
        Window = TimeSpan.FromMinutes(5),   // not Settling.Window, which another test sets from settle_minutes
        Settling = new Settling(new FakeWakes(wake), () => utc, TimeSpan.Zero),
        Delay = (wait, _) =>
        {
            utc += wait;
            return Task.CompletedTask;
        },
    };

    private void Go(LeaveReader read, DateTime? wake) =>
        Runner.Run(c, graph, WriteDoor.Live(graph, "Europe/London"), read, logged.Add, scheduled: true,
            now: () => new DateTime(2026, 11, 30, 9, 5, 0), today: new DateOnly(2026, 11, 30),
            alert: (title, lines) => alerts.Add((title, lines.ToList())), settle: Settle(wake));

    private static readonly DateTime Wake = new(2026, 11, 30, 9, 5, 0, DateTimeKind.Utc);

    private static PeopleFirstClient.SignInTimedOutException TimedOut() =>
        new("People First didn't finish signing in within 45 seconds.", TimeSpan.FromSeconds(45));

    [Fact]
    public void A_sign_in_failure_just_after_waking_is_held_and_the_retry_works()
    {
        var tries = 0;
        Go((_, _, _) => ++tries < 3 ? throw TimedOut() : ([Jordan], []), Wake);
        Assert.Equal(3, tries);
        Assert.Empty(alerts);
        Assert.Equal(0, Py.Int(Runner.LoadState(c)["failures"]));
        Assert.Contains(logged, line => line.StartsWith("settle: held, not notified: sync failed 40 s after waking", StringComparison.Ordinal));
        Assert.Contains(logged, line => line.StartsWith("settle: sync worked on try 3", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failure_that_lasts_past_the_window_notifies_once_with_the_note()
    {
        var tries = 0;
        Assert.Throws<PeopleFirstClient.SignInTimedOutException>(() => Go((_, _, _) =>
        {
            tries++;
            throw TimedOut();
        }, Wake));
        Assert.True(tries > 2);
        var alert = Assert.Single(alerts);
        Assert.Equal("calendar-team-leave-sync needs a sign-in", alert.Title);
        Assert.EndsWith(" (also failing since " + Wake.AddSeconds(40).ToLocalTime().ToString("HH:mm") + ", just after waking)", alert.Lines[0]);
        Assert.Equal(1, Py.Int(Runner.LoadState(c)["failures"]));   // the held tries weren't counted
    }

    [Fact]
    public void Outside_the_window_a_sign_in_failure_notifies_at_once()
    {
        var tries = 0;
        Assert.Throws<PeopleFirstClient.SignInTimedOutException>(() => Go((_, _, _) =>
        {
            tries++;
            throw TimedOut();
        }, Wake.AddMinutes(-20)));
        Assert.Equal(1, tries);
        var alert = Assert.Single(alerts);
        Assert.DoesNotContain("also failing", alert.Lines[0]);
    }

    [Fact]
    public void A_failure_that_is_not_transient_is_not_retried()
    {
        var tries = 0;
        Assert.Throws<LeaveError>(() => Go((_, _, _) =>
        {
            tries++;
            throw new LeaveError("People First answered 400 to /hrm/people/P1/events");
        }, Wake));
        Assert.Equal(1, tries);
    }

    [Fact]
    public void Settle_minutes_is_a_known_top_level_setting()
    {
        Assert.Contains("settle_minutes", TeamLeave.Config.KnownKeys);
        var bad = Assert.Throws<PyValueError>(() => Config(Settings.Replace("max_deletes = 3", "max_deletes = 3\nsettle_minutes = 90")));
        Assert.Contains("settle_minutes", bad.Message);
        Config(Settings.Replace("max_deletes = 3", "max_deletes = 3\nsettle_minutes = 0"));
        Assert.Equal(TimeSpan.Zero, Settling.Window);
        Config();
        Assert.Equal(TimeSpan.FromMinutes(5), Settling.Window);
    }
}
