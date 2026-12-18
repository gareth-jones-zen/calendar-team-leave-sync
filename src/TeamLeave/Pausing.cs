using BackgroundTools.WriteDoor;
using WinBackground;
using LibDoor = BackgroundTools.WriteDoor.WriteDoor;

namespace TeamLeave;

/// <summary>
/// The pause gate (background-tools-lib's WriteDoor), asked before every live write: each calendar entry a sync adds,
/// updates, adopts or removes, and each People First approval, by rule or by hand. It reads <c>pause_file</c> afresh
/// each time; with none, nothing is ever paused. It sits in front of the tool's own write door (<see cref="WriteDoor"/>,
/// <c>--writes live|journal|refuse</c>): only a live write is asked, as journal and refuse send nothing.
/// <list type="bullet">
/// <item><b>Calendar entries</b> are re-derived: a sync (always <see cref="Actor.Auto"/>, as the task runs it, or the
/// same rules by hand) writes none while paused, logs each held, and the first sync after the pause writes what's true
/// then. No review item: nothing is lost.</item>
/// <item><b>Approvals by rule</b> are events: one held while paused becomes an <c>approval-needed</c> item ("it came in
/// while approvals by rule were paused") recorded as with you, so the rules never approve it, even after the pause; the
/// door also keeps one <c>pause/held</c> item counting them.</item>
/// <item><b><c>approve ID --yes</c></b> is by hand (<see cref="Actor.Hand"/>): a soft pause lets it go with one line
/// saying so; a hard pause, or a pause file that won't read, refuses it (exit 2, nothing sent).</item>
/// <item><b>The delegation setting</b> (1.18.0): <c>delegate set</c> and <c>clear</c> with --yes are by hand, as approve
/// is; the return check's automatic switch-off is <see cref="Actor.Auto"/>, held while paused and tried again by the
/// first sync after it (re-derived: nothing to replay).</item>
/// </list>
/// No outbound guard: People First's approval and the delegation setting carry no text, and the calendar entries are the owner's own (the
/// outbound-guard design: "wired only if a comment field appears").
/// </summary>
public sealed class Pausing
{
    public const string EntryWrite = "leave entry";
    public const string ApprovalWrite = "leave approval";
    public const string DelegationWrite = "people first delegation";

    private readonly LibDoor entries;
    private readonly LibDoor approvals;
    private readonly Func<DateTimeOffset> clock;
    private readonly string? path;

    private Pausing(LibDoor entries, LibDoor approvals, Func<DateTimeOffset> clock, string? path)
    {
        this.entries = entries;
        this.approvals = approvals;
        this.clock = clock;
        this.path = path;
    }

    /// <summary>Never paused: no pause file.</summary>
    public static Pausing None { get; } = Open(null, null, _ => { });

    /// <summary>The doors for these settings: the calendar's with no review queue, the approvals' with [review]'s (for
    /// <c>pause/held</c>).</summary>
    public static Pausing Open(Config config, Action<string> log, Func<DateTime>? now = null) =>
        Open(config.PauseFile, config.Review, log, now);

    public static Pausing Open(string? pauseFile, ReviewQueue.ReviewSettings? reviewSettings, Action<string> log, Func<DateTime>? now = null)
    {
        Func<DateTimeOffset> clock = () => new DateTimeOffset((now ?? (() => DateTime.Now))());
        LibDoor Door(bool queue)
        {
            ReviewQueue.QueueFile? file = null;
            if (queue && reviewSettings is { } review)
                try
                {
                    file = review.Open();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    log($"review queue: couldn't open it for held approvals ({error.Message})");
                }
            return LibDoor.Open(new DoorOptions { Tool = Cli.Prog, PauseFile = pauseFile, Log = log, Clock = clock, Queue = file });
        }
        return new Pausing(Door(false), Door(true), clock, pauseFile);
    }

    /// <summary>A calendar entry about to be written by a sync: true when it's held (logged by the door).</summary>
    public bool HoldsEntry() => !entries.Check(Actor.Auto, EntryWrite).Go;

    /// <summary>An approval by rule about to be sent: null to go, else why it's with the owner instead.</summary>
    public string? HoldsApproval()
    {
        var pass = approvals.Check(Actor.Auto, ApprovalWrite);
        if (pass.Go)
            return null;
        var said = pass.Gate.Describe(clock()) ?? "paused";
        return $"it came in while approvals by rule were paused ({said}), so it's yours to decide, even after the pause";
    }

    /// <summary>An approval by hand (<c>approve ID --yes</c>): the door's pass, to refuse (exit 2) or say and go.</summary>
    public DoorPass ApproveByHand() => approvals.Check(Actor.Hand, ApprovalWrite);

    /// <summary>A change to the delegation setting by hand (<c>delegate set</c> or <c>clear</c> with --yes): the door's
    /// pass, to refuse (exit 2) or say and go.</summary>
    public DoorPass DelegateByHand() => approvals.Check(Actor.Hand, DelegationWrite);

    /// <summary>The return check's switch-off, about to be sent by a sync: true when it's held (logged by the door).</summary>
    public bool HoldsDelegationClear() => !approvals.Check(Actor.Auto, DelegationWrite).Go;

    /// <summary>Whether a sync would hold its writes now (for approve's "in your calendar in a minute").</summary>
    public bool SyncHeld() => Pause.Read(path).For(Cli.Prog, clock()).Holds(Actor.Auto);

    /// <summary>What this version honours, for right-hand's manifest and <c>pause status</c>.</summary>
    public static readonly IReadOnlyList<string> Capabilities = [Pause.Capability];
}
