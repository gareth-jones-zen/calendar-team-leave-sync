using System.Text.Json.Nodes;
using PeopleFirstClient;
using PyCompat;
using ReviewQueue;

namespace TeamLeave;

/// <summary>What a sync's delegation step gives: its report (with review items) and, while delegation is on, why the
/// rules' approvals stand down (null: they don't).</summary>
public sealed record DelegationStep(JsonObject Report, string? StandDown);

/// <summary>
/// A sync's delegation step (1.18.0), run with People First open, <b>before</b> approvals:
/// <list type="number">
/// <item><b>Read the setting</b> (one GET): whenever [approvals] is on, or calendar-team-leave-sync set a delegation, or
/// [delegation] proposes or checks returns. A delegation sent but not confirmed is confirmed here if People First now
/// shows it; it's never sent again.</item>
/// <item><b>Stand down</b>: while delegation is on in People First (whoever set it), the rules approve nothing, so two
/// approvers never act on one request. If the setting can't be read and calendar-team-leave-sync's own delegation may
/// be on, they stand down too.</item>
/// <item><b>The return check</b> ([delegation] return_check): on or after the end date of a delegation
/// calendar-team-leave-sync set, switch it off if it's still on to the same person (through the pause gate, as an
/// automatic write; never one it didn't set), then raise what the delegate approved (<c>delegation-approved</c>).</item>
/// <item><b>The proposal</b> ([delegation] propose): once per leave period, a <c>delegation-proposed</c> item.</item>
/// </list>
/// Its report goes under "delegation": the setting as read, whether it's calendar-team-leave-sync's, and the run's
/// items (each with "type" and "new"). A dry run or journal mode changes no record and raises nothing.
/// </summary>
public static class DelegationRun
{
    /// <summary>Whether a sync needs People First for delegation (open it even without [approvals]).</summary>
    public static bool Wanted(Config config) => config.Delegation is { Propose: true } or { ReturnCheck: true };

    /// <summary>Whether a sync reads the setting at all: [delegation] wants it, approvals by rule are acting (so they
    /// can stand down), or calendar-team-leave-sync set a delegation that may be on.</summary>
    public static bool Reads(Config config, JsonObject? state) =>
        Wanted(config) || config.Approvals is { Act: true } || Delegation.Live(state is null ? null : Delegation.Mine(state));

    public static DelegationStep Run(Config config, IGraph graph, IPeopleFirstApi api, IPeopleFirstApi fenced, WriteDoor door, LeaveRead found,
        JsonObject state, DateOnly today, DateTime now, bool dryRun, Action<string> log, Pausing? gate, Action<JsonObject>? save)
    {
        var recording = !dryRun && door.Mode == WriteMode.Live;
        var record = Delegation.Mine(state);
        var items = new List<JsonObject>();
        var report = new JsonObject();

        void Persist()
        {
            if (!recording)
                return;
            if (record is null)
                state.Remove(Delegation.StateKey);
            else
                state[Delegation.StateKey] = record.DeepClone();
            save?.Invoke(state);
        }

        void Raise(string type, JsonObject fields)
        {
            fields["type"] = type;
            fields["new"] = true;
            items.Add(fields);
        }

        // 1. The setting.
        DelegationSetting? setting = null;
        try
        {
            setting = Delegation.Read(fenced);
        }
        catch (Exception error) when (error is PeopleFirstException or LeaveError or System.Text.Json.JsonException or NotSupportedException)
        {
            log($"delegation: the setting couldn't be read ({PyStr.Head(error.Message, 200)})");
        }
        if (setting is not null && record is not null)
        {
            var person = Delegation.PersonOf(record);
            var until = Delegation.UntilOf(record);
            switch (Delegation.Outcome(record))
            {
                case Delegation.Sending or Delegation.SetUnknown when person is not null && Delegation.Shows(setting, person, until):
                    log("delegation: the delegation sent earlier went through");
                    Delegation.Mark(record, Delegation.Set, now);
                    Persist();
                    break;
                case Delegation.Clearing or Delegation.ClearUnknown when !Delegation.IsMine(setting, record):
                    log("delegation: the switch-off sent earlier went through");
                    Delegation.Mark(record, Delegation.Ended, now);
                    Persist();
                    break;
                case Delegation.Sending:   // a run stopped while sending it, and People First doesn't show it
                    Delegation.Mark(record, Delegation.SetUnknown, now);
                    Raise("delegation-unconfirmed", new JsonObject
                    {
                        ["title"] = "Delegating your approvals may or may not have gone through (the run stopped while sending it); check People First (it isn't sent again)",
                        ["until"] = until is { } su ? PyTime.Iso(su) : "",
                    });
                    Persist();
                    break;
                case Delegation.Clearing:   // a run stopped while switching it off, and it's still on
                    Delegation.Mark(record, Delegation.ClearUnknown, now);
                    Raise("delegation-unconfirmed", new JsonObject
                    {
                        ["title"] = "Switching delegation off may not have gone through (the run stopped while sending it), and it's still on; switch it off in People First",
                        ["until"] = until is { } cu ? PyTime.Iso(cu) : "",
                    });
                    Persist();
                    break;
            }
        }
        var mine = setting is not null && Delegation.IsMine(setting, record);
        report["read"] = setting is not null;
        report["on"] = setting?.On;
        report["mine"] = mine;
        report["until"] = setting?.EndDate is { } end ? PyTime.Iso(end) : null;

        // 2. Stand down.
        string? standDown = null;
        if (setting is { On: true })
            standDown = $"your approvals are delegated in People First{(setting.EndDate is { } e ? $" until {PyTime.Strftime(e, "%d/%m")}" : "")}, so the rules stand down";
        else if (setting is null && Delegation.Live(record) && Delegation.Outcome(record) is not (Delegation.Clearing or Delegation.ClearUnknown))
            standDown = "the delegation setting couldn't be read, and the one calendar-team-leave-sync set may still be on, so the rules stand down";
        report["stood_down"] = standDown is not null;

        // 3. The return check.
        if (config.Delegation is { ReturnCheck: true } && record is not null && setting is not null)
        {
            var until = Delegation.UntilOf(record);
            var person = Delegation.PersonOf(record);
            if (Delegation.Live(record) && until is { } u && u <= today)
            {
                if (mine && Delegation.Outcome(record) is Delegation.Set or Delegation.SetUnknown or Delegation.Sending)
                {
                    if (dryRun)
                        report["would_clear"] = true;
                    else if (door.Mode == WriteMode.Live && gate?.HoldsDelegationClear() == true)
                        log("delegation: switching it off is held while paused; the first sync after the pause does it");
                    else
                    {
                        var before = Delegation.Outcome(record)!;
                        if (recording)
                        {
                            Delegation.Mark(record, Delegation.Clearing, now);
                            Persist();
                        }
                        var result = Delegation.Write(setting, null, null, fenced, door.PeopleFirst(api), door.Mode, log);
                        var name = person is null ? null : Delegation.NameById(fenced, person, setting.Reply);
                        switch (result.Outcome)
                        {
                            case DelegationOutcome.Done:
                                Delegation.Mark(record, Delegation.Ended, now);
                                standDown = null;
                                break;
                            case DelegationOutcome.Unknown:
                                Delegation.Mark(record, Delegation.ClearUnknown, now);
                                Raise("delegation-unconfirmed", new JsonObject
                                {
                                    ["title"] = $"Delegation to {name ?? "your delegate"}: switching it off wasn't confirmed; check People First (it isn't sent again)",
                                    ["delegate"] = name ?? "", ["until"] = PyTime.Iso(u), ["why"] = result.Message,
                                });
                                break;
                            case DelegationOutcome.Failed:
                                Delegation.Mark(record, before, now);
                                if (record["clear_failed"] is not JsonValue f || Py.Str(f) != PyTime.Iso(today))
                                    Raise("delegation-not-off", new JsonObject
                                    {
                                        ["title"] = $"Delegation to {name ?? "your delegate"} is still on after {PyTime.Strftime(u, "%d/%m")}: switching it off failed ({result.Message}); switch it off in People First",
                                        ["delegate"] = name ?? "", ["until"] = PyTime.Iso(u), ["why"] = result.Message,
                                    });
                                record["clear_failed"] = PyTime.Iso(today);
                                break;
                            default:   // journal mode: nothing sent, nothing recorded
                                break;
                        }
                        if (recording && result.Outcome is DelegationOutcome.Done or DelegationOutcome.Unknown)
                            Activity.Write(config, log, "undelegate", ActivityJournal.By.Auto, $"approvals delegated to {name ?? "your delegate"}",
                                "[delegation] return_check", result.Outcome == DelegationOutcome.Done
                                    ? $"its end date ({PyTime.Strftime(u, "%d/%m")}) had come; People First shows it off"
                                    : result.Message, null, unconfirmed: result.Outcome == DelegationOutcome.Unknown);
                        Persist();
                    }
                }
                else if (!setting.On)
                {
                    Delegation.Mark(record, Delegation.Ended, now);
                    Persist();
                }
                else if (!mine)
                {
                    var name = Delegation.NameById(fenced, setting.PersonId!, setting.Reply);
                    Raise("delegation-not-off", new JsonObject
                    {
                        ["title"] = $"Delegation is on to {name ?? "someone"}, set outside calendar-team-leave-sync: left alone, so check it's meant to be",
                        ["delegate"] = name ?? "", ["until"] = setting.EndDate is { } se ? PyTime.Iso(se) : "",
                    });
                    Delegation.Mark(record, Delegation.Ended, now);
                    Persist();
                }
            }
            if (Delegation.Outcome(record) == Delegation.Ended && record["returned"] is not JsonValue && recording
                && Delegation.SinceOf(record) is { } since)
            {
                try
                {
                    var actions = Delegation.DelegateActions(config, fenced, since, today, log);
                    log($"delegation: {actions.Count} change(s) made by your delegate since {PyTime.Iso(since)}");
                    if (actions.Count > 0)
                        Raise("delegation-approved", new JsonObject
                        {
                            ["title"] = $"While you were away your delegate made {actions.Count} change{(actions.Count == 1 ? "" : "s")} to your team's leave",
                            ["since"] = PyTime.Iso(since),
                            ["changes"] = string.Join("; ", actions.Select(a => $"{a.By} {Delegation.Verb(a.Change)} {a.Text} ({PyTime.Strftime(a.At, "%d/%m")})")),
                        });
                    record["returned"] = true;
                    Persist();
                }
                catch (Exception error) when (error is PeopleFirstException or LeaveError)
                {
                    log($"delegation: what the delegate did couldn't be read ({PyStr.Head(error.Message, 200)}); the next sync tries again");
                }
            }
        }

        // 4. The proposal.
        if (config.Delegation is { Propose: true } settings && !dryRun)
        {
            try
            {
                var period = Proposals.Next(config, graph, today, settings.ProposeDays);
                var proposed = state[Delegation.ProposedKey] as JsonObject ?? [];
                foreach (var (key, _) in proposed.ToList())
                    if (Delegation.Date(JsonValue.Create(key)) is not { } day || day < today)
                        proposed.Remove(key);
                if (period is not null && !proposed.ContainsKey(PyTime.Iso(period.First)) && setting is not { On: true })
                {
                    var waiting = config.Approvals is not null
                        ? found.Requests.Select(r => $"{r.Person.Name} {Sync.Fmt(r.Start, r.End)}").ToList()
                        : Proposals.Waiting(config, fenced, today);
                    var proposal = Proposals.Propose(config, period, graph, fenced, fenced.Me(), waiting, log);
                    Raise("delegation-proposed", Proposals.Item(proposal));
                    report["proposal"] = Proposals.Json(proposal);
                    if (recording)
                    {
                        proposed[PyTime.Iso(period.First)] = now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                        state[Delegation.ProposedKey] = proposed.DeepClone();
                        save?.Invoke(state);
                    }
                    else
                        items[^1]["new"] = false;   // journal mode: shown, not raised
                }
            }
            catch (Exception error) when (error is not (WriteRefusedException or OutOfMemoryException or M365Graph.SignInNeededException))
            {
                log($"delegation: the proposal couldn't be worked out ({error.GetType().Name}: {PyStr.Head(error.Message, 200)})");
            }
        }

        if (!recording)
            foreach (var item in items)
                item["new"] = false;
        report["items"] = new JsonArray(items.Cast<JsonNode?>().ToArray());
        report["summary"] = Summary(report, standDown);
        return new DelegationStep(report, standDown);
    }

    public static string Summary(JsonObject report, string? standDown)
    {
        var parts = new List<string>();
        if (report["read"] is JsonValue r && r.GetValue<bool>() is false)
            parts.Add("the setting couldn't be read");
        else if (report["on"] is JsonValue on && on.GetValue<bool>())
            parts.Add((report["mine"] is JsonValue m && m.GetValue<bool>() ? "on (set by calendar-team-leave-sync)" : "on")
                      + (report["until"] is JsonValue u ? $" until {Py.Str(u)}" : ""));
        else
            parts.Add("off");
        if (standDown is not null)
            parts.Add("approvals by rule stand down");
        foreach (var item in report["items"] as JsonArray ?? [])
            parts.Add(Py.Str(item!["type"]));
        return "delegation " + string.Join(", ", parts);
    }

    /// <summary>Whether the step raised anything new (for the after-run hook and the review queue).</summary>
    public static bool HasNews(JsonObject? report) =>
        report?["items"] is JsonArray items && items.Any(i => i?["new"] is JsonValue v && v.GetValue<bool>());

    /// <summary>The step's review items: one per new item, its fields without type and new.</summary>
    public static IEnumerable<ReviewItem> ReviewItems(JsonObject? report)
    {
        foreach (var item in (report?["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (item["new"] is not JsonValue v || !v.GetValue<bool>())
                continue;
            var fields = (JsonObject)item.DeepClone();
            var type = Py.Str(fields["type"]);
            fields.Remove("type");
            fields.Remove("new");
            yield return new ReviewItem(type, fields);
        }
    }

    /// <summary>A review item raised outside a sync (delegate set or clear by hand, not confirmed): straight into
    /// [review]'s queue, if there is one. Never fails the command.</summary>
    public static void RaiseNow(Config config, string type, JsonObject fields, Action<string> log)
    {
        if (config.Review is not { } review)
            return;
        try
        {
            review.Open().Add(review.Source, type, fields);
            log($"review: queued a {type} item under {review.Source}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"review queue failed: {error.Message}");
        }
    }
}
