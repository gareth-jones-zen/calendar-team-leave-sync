using System.Globalization;
using System.Text.Json.Nodes;
using PyCompat;
using WinBackground;

namespace TeamLeave;

/// <summary>
/// The delegate command (1.18.0): People First delegation, the owner's own setting that hands one colleague authority
/// over their team's absence, time and claims requests while they're away.
/// <list type="bullet">
/// <item><c>status</c>, <c>search NAME</c>, <c>propose</c> and <c>approved --since DATE</c> read only.</item>
/// <item><c>set NAME --until DATE</c> and <c>clear</c> are previews; with <c>--yes</c> they read the setting, write it
/// once through the write door (refused by a hard pause, said under a soft one), never resend it, and read it back.
/// They <b>never replace or clear a delegation calendar-team-leave-sync didn't set</b> unless given <c>--replace</c>
/// too.</item>
/// </list>
/// </summary>
internal static class DelegateCli
{
    public static readonly string[] Actions = ["status", "search", "set", "clear", "propose", "approved"];

    public static int Run(Config config, Cli.Args args, CliHost host)
    {
        var clock = host.Now ?? (() => DateTime.Now);
        try
        {
            return args.Action switch
            {
                "set" or "clear" when args.Yes => Change(config, args, host, clock),
                "propose" => Propose(config, args, host, clock),
                _ => Read(config, args, host, clock),
            };
        }
        catch (Exception error) when (error is PeopleFirstClient.PeopleFirstException or LeaveError or WriteRefusedException
                                          or M365Graph.GraphRequestException)
        {
            Cli.Print(host.Err, error.Message);
            return 2;
        }
    }

    private static string Day(DateOnly day) => PyTime.Strftime(day, "%d/%m/%Y");

    private static DateOnly Date(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The setting in words: "off", or "on: to Alex Example until 04/01/2027 (set by ...)".</summary>
    private static string Describe(DelegationSetting setting, string? name, bool mine) =>
        !setting.On
            ? "Delegation is off: your approvals aren't delegated in People First."
            : $"Delegation is on: your approvals go to {name ?? $"person {setting.PersonId}"}"
              + (setting.EndDate is { } end ? $" until {Day(end)}" : " with no end date")
              + (mine ? " (set by calendar-team-leave-sync)." : " (not set by calendar-team-leave-sync).");

    /// <summary>status, search, approved, and the previews of set and clear: reads only, through the fence.</summary>
    private static int Read(Config config, Cli.Args args, CliHost host, Func<DateTime> clock)
    {
        var today = DateOnly.FromDateTime(clock());
        var api = host.OpenPeopleFirst(config, _ => { });
        try
        {
            var fenced = new ReadOnlyPeopleFirst(api);
            switch (args.Action)
            {
                case "search":
                    return Search(args, host, fenced);
                case "approved":
                    return Approved(config, args, host, fenced, today);
            }
            var setting = Delegation.Read(fenced);
            var state = Runner.LoadState(config);
            var record = Delegation.Mine(state);
            var mine = Delegation.IsMine(setting, record);
            var name = setting.PersonId is { } id ? Delegation.NameById(fenced, id, setting.Reply) : null;
            if (args.Action == "status")
            {
                if (args.Json)
                {
                    Cli.Print(host.Out, PyJson.Dump(new JsonObject
                    {
                        ["on"] = setting.On, ["delegate_id"] = setting.PersonId, ["delegate"] = name,
                        ["until"] = setting.EndDate is { } u ? PyTime.Iso(u) : null, ["mine"] = mine,
                        ["record"] = record?.DeepClone(),
                    }, indent: 1));
                    return 0;
                }
                Cli.Print(host.Out, Describe(setting, name, mine));
                if (Delegation.Outcome(record) is Delegation.SetUnknown or Delegation.ClearUnknown or Delegation.Sending or Delegation.Clearing)
                    Cli.Print(host.Out, "A change calendar-team-leave-sync sent earlier wasn't confirmed; this is what People First shows now. It was never sent again.");
                if (setting.On && config.Approvals is { Act: true })
                    Cli.Print(host.Out, "Approvals by rule stand down while it's on.");
                return 0;
            }
            // The previews: everything set or clear --yes would check, and nothing sent or recorded.
            var (target, until, problem) = Target(config, args, fenced, today);
            if (problem is not null)
            {
                Cli.Print(host.Err, problem);
                return 2;
            }
            Cli.Print(host.Out, Describe(setting, name, mine));
            foreach (var line in Plan(setting, record, mine, name, target, until, args.Replace))
                Cli.Print(host.Out, line);
            return 0;
        }
        finally
        {
            (api as IDisposable)?.Dispose();
        }
    }

    private static int Search(Cli.Args args, CliHost host, IPeopleFirstApi fenced)
    {
        var found = Delegation.Search(fenced, fenced.Me(), args.Target!);
        if (args.Json)
        {
            Cli.Print(host.Out, PyJson.Dump(new JsonArray(found.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.PersonId, ["name"] = c.Name, ["formal_name"] = c.FormalName, ["role"] = c.Role,
            }).ToArray()), indent: 1));
            return 0;
        }
        if (found.Count == 0)
        {
            Cli.Print(host.Out, $"People First's delegate search finds no one for {Py.ReprString(args.Target!)}: they may not be someone you can delegate to, or be spelt differently there.");
            return 0;
        }
        Cli.Print(host.Out, $"People First's delegate search finds {found.Count} for {Py.ReprString(args.Target!)}:");
        foreach (var c in found)
            Cli.Print(host.Out, $"  {c.Name}"
                                + (c.FormalName.Length > 0 && Delegation.Squash(c.FormalName) != Delegation.Squash(c.Name) ? $" ({c.FormalName})" : "")
                                + (c.Role.Length > 0 ? $", {c.Role}" : ""));
        return 0;
    }

    private static int Approved(Config config, Cli.Args args, CliHost host, IPeopleFirstApi fenced, DateOnly today)
    {
        var since = Date(args.Since!);
        var actions = Delegation.DelegateActions(config, fenced, since, today, _ => { });
        if (args.Json)
        {
            Cli.Print(host.Out, PyJson.Dump(new JsonArray(actions.Select(a => (JsonNode?)new JsonObject
            {
                ["absence"] = a.AbsenceId, ["name"] = a.Person.Name, ["start"] = PyTime.Iso(a.Start), ["end"] = PyTime.Iso(a.End),
                ["change"] = a.Change, ["by"] = a.By, ["at"] = a.At.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["text"] = a.Text,
            }).ToArray()), indent: 1));
            return 0;
        }
        if (actions.Count == 0)
        {
            Cli.Print(host.Out, $"No change to your team's leave was made by a delegate since {Day(since)}.");
            return 0;
        }
        Cli.Print(host.Out, $"Changes to your team's leave made by a delegate since {Day(since)}:");
        foreach (var a in actions)
            Cli.Print(host.Out, $"  {PyTime.Strftime(a.At, "%d/%m %H:%M")} {a.By} {Delegation.Verb(a.Change)} {a.Text}");
        return 0;
    }

    /// <summary>Who and until when a set or clear asks for, checked: (null, null) for clear; or a problem to print.</summary>
    private static (Candidate? Target, DateOnly? Until, string? Problem) Target(Config config, Cli.Args args, IPeopleFirstApi fenced, DateOnly today)
    {
        if (args.Action == "clear")
            return (null, null, null);
        var until = Date(args.Until!);
        if (until < today)
            return (null, null, $"--until {args.Until} is in the past: People First would end it at once.");
        var (person, why) = Delegation.Resolve(fenced, fenced.Me(), args.Target!);
        if (person is null)
            return (null, null, Capital(why) + ".");
        return Delegation.IsReport(config, fenced, person.PersonId)
            ? (null, null, $"{person.Name} is one of your team: a delegate approves, and sees, their colleagues' leave, so it's a manager or a peer, never one of your reports.")
            : (person, until, null);
    }

    /// <summary>What set or clear would do, as lines: nothing to do, a refusal (a delegation it didn't set, without
    /// --replace), or the change.</summary>
    private static List<string> Plan(DelegationSetting setting, JsonObject? record, bool mine, string? name, Candidate? target, DateOnly? until, bool replace)
    {
        if (Delegation.Shows(setting, target?.PersonId, until))
            return [target is null ? "Nothing to do: it's already off." : $"Nothing to do: it's already delegated to {target.Name} until {Day(until!.Value)}."];
        var lines = new List<string>();
        if (setting.On && !mine)
        {
            if (!replace)
                return [$"calendar-team-leave-sync didn't set this delegation, so it leaves it alone. To {(target is null ? "switch it off" : "replace it")} anyway, add --replace."];
            lines.Add($"calendar-team-leave-sync didn't set this delegation; --replace {(target is null ? "switches it off" : "replaces it")}.");
        }
        if (target is null)
            lines.Add($"Would switch delegation off in People First: {name ?? "your delegate"} would no longer approve for you.");
        else
        {
            lines.Add($"Would delegate your approvals in People First to {target.Name}{(target.Role.Length > 0 ? $" ({target.Role})" : "")} until {Day(until!.Value)}.");
            lines.Add("It starts as soon as it's saved (People First has no start date) and covers absence, time and claims requests together.");
            lines.Add("Approvals by rule stand down while it's on.");
        }
        if (Delegation.Outcome(record) is Delegation.SetUnknown or Delegation.ClearUnknown)
            lines.Add("A change sent earlier wasn't confirmed; this is from what People First shows now.");
        lines.Add("Nothing was changed: run it again with --yes to do it.");
        return lines;
    }

    /// <summary>delegate set NAME --until DATE --yes, and delegate clear --yes: under the run lock, read the setting,
    /// check it's one calendar-team-leave-sync may change, then one write through the door and a read-back. The state
    /// records it before it's sent, so a run that stops mid-send leaves it unconfirmed, never resent.</summary>
    private static int Change(Config config, Cli.Args args, CliHost host, Func<DateTime> clock)
    {
        var log = Logger.Create(config.LogFile, host.LogEcho ?? host.Out, stampEcho: false, clock: host.Now);
        var today = DateOnly.FromDateTime(clock());
        using var held = new NamedLock(Runner.RunLockName(config));
        if (!held.Acquire(Runner.LockWaitSeconds))
            throw new TimeoutException($"Another calendar-team-leave-sync run for {config.Path} didn't finish within {Runner.LockWaitSeconds / 60:0} minutes.");
        var mode = args.Writes;
        var journal = mode != WriteMode.Journal ? null : args.Journal is null ? log : Logger.Create(args.Journal);
        var door = WriteDoor.PeopleFirstOnly(mode, config.Event.TimeZone, call => journal?.Invoke($"journal (not sent): {call.Text}"));
        var live = door.Mode == WriteMode.Live;
        var api = live ? host.OpenPeopleFirstToWrite(config, log) : host.OpenPeopleFirst(config, log);
        try
        {
            var fenced = new ReadOnlyPeopleFirst(api);
            var (target, until, problem) = Target(config, args, fenced, today);
            if (problem is not null)
            {
                Cli.Print(host.Err, problem);
                return 2;
            }
            var setting = Delegation.Read(fenced);
            var state = Runner.LoadState(config);
            var record = Delegation.Mine(state);
            var mine = Delegation.IsMine(setting, record);
            var name = setting.PersonId is { } id ? Delegation.NameById(fenced, id, setting.Reply) : null;
            if (Delegation.Shows(setting, target?.PersonId, until))
            {
                Cli.Print(host.Out, target is null ? "Nothing to do: delegation is already off." : $"Nothing to do: it's already delegated to {target.Name} until {Day(until!.Value)}.");
                if (live && record is not null)
                {
                    if (target is null && Delegation.Live(record))
                        Save(config, state, record, Delegation.Ended, clock());
                    else if (target is not null && Delegation.PersonOf(record) == target.PersonId
                             && Delegation.Outcome(record) is Delegation.SetUnknown or Delegation.Sending)
                        Save(config, state, record, Delegation.Set, clock());
                }
                return 0;
            }
            if (setting.On && !mine && !args.Replace)
            {
                Cli.Print(host.Err, Describe(setting, name, mine));
                Cli.Print(host.Err, $"calendar-team-leave-sync didn't set this delegation, so it leaves it alone; nothing was sent. To {(target is null ? "switch it off" : "replace it")} anyway, add --replace.");
                return 2;
            }
            if (live)
            {
                // By hand: a soft pause lets it go (said); a hard one, or a pause file that won't read, refuses it.
                var pass = Pausing.Open(config, log, clock).DelegateByHand();
                if (!pass.Go)
                {
                    pass.Say(host.Err);
                    return 2;
                }
                pass.Say(host.Out);
            }
            var previous = record?.DeepClone() as JsonObject;
            if (live)
            {
                // Recorded before it's sent: a run that stops mid-send is found by the next sync, never resent.
                if (target is null)
                {
                    record = Delegation.Live(record) ? record! : Delegation.NewRecord(setting.PersonId ?? "", setting.EndDate ?? today, today, Delegation.Clearing, clock(), "hand");
                    record["person"] = setting.PersonId ?? "";
                    Delegation.Mark(record, Delegation.Clearing, clock());
                }
                else
                    record = Delegation.NewRecord(target.PersonId, until!.Value, today, Delegation.Sending, clock(), "hand");
                state[Delegation.StateKey] = record.DeepClone();
                Runner.SaveState(config, state);
            }
            var result = Delegation.Write(setting, target?.PersonId, until, fenced, door.PeopleFirst(api), door.Mode, log);
            var who = target?.Name ?? name ?? "your delegate";
            if (live)
            {
                switch (result.Outcome)
                {
                    case DelegationOutcome.Done:
                        Save(config, state, record!, target is null ? Delegation.Ended : Delegation.Set, clock());
                        break;
                    case DelegationOutcome.Unknown:
                        Save(config, state, record!, target is null ? Delegation.ClearUnknown : Delegation.SetUnknown, clock());
                        DelegationRun.RaiseNow(config, "delegation-unconfirmed", new JsonObject
                        {
                            ["title"] = target is null
                                ? $"Switching off delegation to {who} wasn't confirmed; check People First (it isn't sent again)"
                                : $"Delegating your approvals to {who} until {PyTime.Strftime(until!.Value, "%d/%m")} wasn't confirmed; check People First (it isn't sent again)",
                            ["delegate"] = who, ["until"] = until is { } u ? PyTime.Iso(u) : "", ["why"] = result.Message,
                        }, log);
                        break;
                    default:   // failed: nothing changed, so the record goes back to what it was
                        if (previous is null)
                            state.Remove(Delegation.StateKey);
                        else
                            state[Delegation.StateKey] = previous;
                        Runner.SaveState(config, state);
                        break;
                }
                if (result.Outcome is DelegationOutcome.Done or DelegationOutcome.Unknown)
                    Activity.Write(config, log, target is null ? "undelegate" : "delegate", ActivityJournal.By.Hand,
                        target is null ? $"approvals delegated to {who}" : $"approvals delegated to {who} until {PyTime.Strftime(until!.Value, "%d/%m/%Y")}",
                        "by hand", result.Outcome == DelegationOutcome.Done ? "People First shows it" : result.Message, null,
                        unconfirmed: result.Outcome == DelegationOutcome.Unknown);
            }
            var line = (result.Outcome, target) switch
            {
                (DelegationOutcome.Done, null) => "Delegation is off: your approvals come to you again.",
                (DelegationOutcome.Done, _) => $"Delegated: your approvals go to {who} until {Day(until!.Value)}. Approvals by rule stand down while it's on.",
                (DelegationOutcome.Journaled, _) => "Not sent (journal mode).",
                (DelegationOutcome.Unknown, _) => $"Not confirmed: {Capital(result.Message)}. Check People First before trying again.",
                _ => $"Not changed: {Capital(result.Message)}.",
            };
            var ok = result.Outcome is DelegationOutcome.Done or DelegationOutcome.Journaled;
            Cli.Print(ok ? host.Out : host.Err, line);
            return ok ? 0 : 2;
        }
        finally
        {
            (api as IDisposable)?.Dispose();
        }
    }

    private static void Save(Config config, JsonObject state, JsonObject record, string outcome, DateTime now)
    {
        Delegation.Mark(record, outcome, now);
        state[Delegation.StateKey] = record.DeepClone();
        Runner.SaveState(config, state);
    }

    /// <summary>delegate propose: the next leave of at least [leave] min_working_days (or the one holding --from), who's
    /// in, and who to delegate to. Reads only: your calendar, the candidates' free/busy and People First.</summary>
    private static int Propose(Config config, Cli.Args args, CliHost host, Func<DateTime> clock)
    {
        var today = DateOnly.FromDateTime(clock());
        var settings = config.Delegation;
        if (settings is null || settings.Candidates.Count + settings.Fallback.Count == 0)
        {
            Cli.Print(host.Out, "No one to propose: [delegation] has no candidates.");
            return 0;
        }
        var graph = host.Graph(config, null);
        DateOnly? from = args.From is { } f ? Date(f) : null;
        var period = Proposals.Next(config, graph, today, 90, from);
        var minimum = config.MinWorkingDays.ToString("0.#", CultureInfo.InvariantCulture);
        if (period is null)
        {
            Cli.Print(host.Out, from is { } day
                ? $"No leave of {minimum} working days or more holds {Day(day)} in your calendar."
                : $"No leave of {minimum} working days or more starts in your calendar in the next 90 days.");
            return 0;
        }
        var api = host.OpenPeopleFirst(config, _ => { });
        try
        {
            var fenced = new ReadOnlyPeopleFirst(api);
            var proposal = Proposals.Propose(config, period, graph, fenced, fenced.Me(), Proposals.Waiting(config, fenced, today), _ => { });
            var setting = Delegation.Read(fenced);
            if (args.Json)
            {
                var json = Proposals.Json(proposal);
                json["already_on"] = setting.On;
                Cli.Print(host.Out, PyJson.Dump(json, indent: 1));
                return 0;
            }
            foreach (var line in Proposals.Text(proposal))
                Cli.Print(host.Out, line);
            if (setting.On)
                Cli.Print(host.Out, "Delegation is already on" + (setting.EndDate is { } e ? $" until {Day(e)}" : "") + ": delegate status says to whom.");
            return 0;
        }
        finally
        {
            (api as IDisposable)?.Dispose();
        }
    }

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
