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

    private void Go(LeaveReader read, DateTime? wake, IGraph? through = null) =>
        Runner.Run(c, through ?? graph, WriteDoor.Live(through ?? graph, "Europe/London"), read, logged.Add, scheduled: true,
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

    /// <summary>Graph throttling the first few calendar reads (a 429 with a Retry-After), as on a wake when every tool
    /// runs at once.</summary>
    private sealed class ThrottledGraph(RecordingGraph inner, int throttled) : IGraph
    {
        public int Left { get; private set; } = throttled;

        public IEnumerable<System.Text.Json.Nodes.JsonObject> Pages(string url, IReadOnlyList<string> scopes, IReadOnlyDictionary<string, string> headers)
        {
            if (Left > 0)
            {
                Left--;
                throw new M365Graph.GraphRequestException(System.Net.HttpStatusCode.TooManyRequests, "GET", url,
                    "{\"error\": {\"code\": \"TooManyRequests\", \"message\": \"ApplicationThrottled\"}}", TimeSpan.FromSeconds(10));
            }
            return inner.Pages(url, scopes, headers);
        }

        public System.Text.Json.Nodes.JsonObject Send(string method, string url, System.Text.Json.Nodes.JsonObject? body,
            IReadOnlyList<string> scopes, IReadOnlyDictionary<string, string> headers) => inner.Send(method, url, body, scopes, headers);

        public void Token() => inner.Token();
    }

    [Fact]
    public void Graph_throttling_just_after_waking_is_held_and_the_retry_works()
    {
        // 1.15.2 (background-tools-lib e359e59): a 429 is throttling, held like the network inside the window.
        var throttled = new ThrottledGraph(graph, 2);
        Go((_, _, _) => ([Jordan], []), Wake, throttled);
        Assert.Equal(0, throttled.Left);
        Assert.Empty(alerts);
        Assert.Equal(0, Py.Int(Runner.LoadState(c)["failures"]));
        Assert.Contains(logged, line => line.StartsWith("settle: held, not notified: sync failed 40 s after waking (throttled: ", StringComparison.Ordinal));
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
}

/// <summary>Settling.Window is one value for the process, set by every settings load, so a test that reads it runs
/// alone: in parallel, another test's load could set it back between the load and the check (seen 8 Dec 2026).</summary>
[CollectionDefinition(nameof(SettlingWindow), DisableParallelization = true)]
public sealed class SettlingWindow;

[Collection(nameof(SettlingWindow))]
public sealed class SettleMinutesTests
{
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
