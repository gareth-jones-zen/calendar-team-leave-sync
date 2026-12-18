using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CalendarDays;
using PeopleFirstClient;
using PyCompat;

namespace TeamLeave;

/// <summary>A run of your days away holding leave (weekends and bank holidays joined): its first and last weekdays away,
/// the last working day before it, the day you're back, the weekdays it counts (half days 0.5), and the days someone
/// needs to cover (your days of leave and half days: not weekends or bank holidays).</summary>
public sealed record LeavePeriod(DateOnly First, DateOnly Last, DateOnly BeforeDay, DateOnly ReturnDay, double Weekdays, IReadOnlyList<DateOnly> CoverDays);

/// <summary>One person who could be your delegate, and how much of your leave they'll be in: People First's person
/// (null if its delegate search doesn't find them, so they can't be chosen), the days in (null if neither their
/// free/busy nor People First could say) and out, and a note.</summary>
public sealed record CandidateCover(DelegateCandidate Candidate, bool Fallback, Candidate? Person, double? DaysIn, List<DateOnly> Out, string Note)
{
    public bool Eligible => Person is not null;
}

/// <summary>A proposal for one leave period: everyone considered, best first, the one recommended (null if no one can
/// be), the end date to give People First, and the leave requests already waiting for you.</summary>
public sealed record Proposal(LeavePeriod Period, List<CandidateCover> Ranked, CandidateCover? Recommended, DateOnly Until, List<string> Waiting);

/// <summary>
/// Proposing a delegate (1.18.0, [delegation] propose): your own leave from your calendar by the shared [leave] rules
/// (CalendarDays, as meeting-preps' before-you-go pack finds it), then each candidate's free/busy (Graph getSchedule:
/// out of office, or a private entry over the whole day) and, where People First lets you see it, their leave there.
/// <b>Whoever is in for most of the leave is recommended</b>, a tie going to the one listed first; a fallback (your
/// manager, say) only when no candidate is in for more than half of it. Someone People First's delegate search can't
/// find is listed but never recommended. Reads only.
/// </summary>
public static class Proposals
{
    public const string Select = "subject,start,end,isAllDay,showAs,categories,isOrganizer,attendees,isCancelled,responseStatus";

    /// <summary>How far past the proposal window the calendar is read, so a long leave's end is found.</summary>
    public const int ReadPastDays = 70;

    private enum Kind { Working, Weekend, BankHoliday, Leave, HalfDay }

    /// <summary>Your own entries from first to last (inclusive), as the day rules see them: not the leave entries this
    /// tool writes for your team (they carry its property), and not cancelled or declined ones.</summary>
    public static List<DayEvent> OwnEvents(Config config, IGraph graph, DateOnly first, DateOnly last)
    {
        var reads = new ReadOnlyGraph(graph);
        var expand = PyBits.Quote($"singleValueExtendedProperties($filter=id eq '{Calendar.AbsenceProp}')");
        var url = $"/me/calendarView?startDateTime={PyTime.Iso(first)}T00:00:00&endDateTime={PyTime.Iso(last.AddDays(1))}T00:00:00"
                  + $"&$expand={expand}&$select={Select}&$top=500";
        var output = new List<DayEvent>();
        foreach (var e in reads.Pages(url, Calendar.Scopes, Calendar.Headers(config.Event.TimeZone)))
        {
            if (e["singleValueExtendedProperties"] is JsonArray { Count: > 0 })
                continue;   // one of the team's leave entries this tool wrote
            if (Py.Truthy(e["isCancelled"]) || (e["responseStatus"]?["response"] is JsonValue r && Py.Str(r) == "declined"))
                continue;
            if (e["start"]?["dateTime"] is not JsonValue s || e["end"]?["dateTime"] is not JsonValue f)
                continue;
            var attendees = (e["attendees"] as JsonArray ?? []).Count(a => a?["type"] is not JsonValue t || Py.Str(t) != "resource");
            var categories = e["categories"] is JsonArray c ? c.Select(x => x is JsonValue cv ? Py.Str(cv) : "").ToList() : [];
            output.Add(new DayEvent(Py.Truthy(e["subject"]) ? Py.Str(e["subject"]) : "",
                PyTime.FromIso(PyStr.Head(Py.Str(s), 19)), PyTime.FromIso(PyStr.Head(Py.Str(f), 19)), Py.Truthy(e["isAllDay"]),
                e["showAs"] is JsonValue sa ? Py.Str(sa) : "busy", categories,
                e["isOrganizer"] is not JsonValue o || o.GetValueKind() != JsonValueKind.False, attendees));
        }
        return output;
    }

    /// <summary>The leave periods in [from, to): runs of days that aren't working days (weekends and bank holidays
    /// joined) holding leave, of at least [leave] min_working_days weekdays (meeting-preps' rule). A run touching
    /// either edge of what was read is left out (its length isn't known). Pure.</summary>
    public static List<LeavePeriod> Periods(Config config, IReadOnlyList<DayEvent> events, DateOnly from, DateOnly to)
    {
        var days = new List<(DateOnly Date, Kind Kind)>();
        for (var d = from; d < to; d = d.AddDays(1))
            days.Add((d, Classify(config.Leave, events, d)));
        var periods = new List<LeavePeriod>();
        var i = 0;
        while (i < days.Count)
        {
            if (days[i].Kind == Kind.Working)
            {
                i++;
                continue;
            }
            var j = i;
            while (j < days.Count && days[j].Kind != Kind.Working)
                j++;
            var run = days.GetRange(i, j - i);
            var open = i == 0 || j == days.Count;
            i = j;
            if (open || !run.Any(d => d.Kind is Kind.Leave or Kind.HalfDay))
                continue;
            var weekdays = run.Sum(d => d.Kind switch { Kind.Leave or Kind.BankHoliday => 1.0, Kind.HalfDay => 0.5, _ => 0.0 });
            if (weekdays < config.MinWorkingDays - 1e-9)
                continue;
            var firstAway = run.FindIndex(d => d.Kind != Kind.Weekend);
            var lastAway = run.FindLastIndex(d => d.Kind != Kind.Weekend);
            var first = run[firstAway];
            var last = run[lastAway];
            var before = first.Kind == Kind.HalfDay ? first.Date : run[0].Date.AddDays(-1);
            var back = last.Kind == Kind.HalfDay && lastAway > firstAway ? last.Date : run[^1].Date.AddDays(1);
            var cover = run.Where(d => d.Kind is Kind.Leave or Kind.HalfDay).Select(d => d.Date).ToList();
            periods.Add(new LeavePeriod(first.Date, last.Date, before, back, weekdays, cover));
        }
        return periods;
    }

    private static Kind Classify(CalendarDays.LeaveSettings settings, IReadOnlyList<DayEvent> events, DateOnly day)
    {
        if (DayRules.Weekend(day))
            return Kind.Weekend;
        return DayOffRules.Classify(settings, events, day).Kind switch
        {
            DayOffKind.BankHoliday => Kind.BankHoliday,
            DayOffKind.Leave => Kind.Leave,
            DayOffKind.HalfDay => Kind.HalfDay,
            _ => Kind.Working,
        };
    }

    /// <summary>The next leave period worth a proposal: the first that starts after today and whose last working day
    /// before is within <paramref name="withinDays"/>; or, given <paramref name="first"/>, the one that holds that day.</summary>
    public static LeavePeriod? Next(Config config, IGraph graph, DateOnly today, int withinDays, DateOnly? first = null)
    {
        // Read from three weeks before, so a run of days away that's already started is seen whole (one that started
        // before today is never proposed, but one holding --from may be).
        var from = (first is { } f && f < today ? f : today).AddDays(-21);
        var to = (first ?? today).AddDays(withinDays + ReadPastDays);
        var periods = Periods(config, OwnEvents(config, graph, from, to.AddDays(-1)), from, to);
        return first is { } day
            ? periods.FirstOrDefault(p => p.BeforeDay < day && day < p.ReturnDay)
            : periods.FirstOrDefault(p => p.First > today && p.BeforeDay.DayNumber - today.DayNumber <= withinDays);
    }

    /// <summary>Graph's name for a time zone that getSchedule takes (the settings' Europe/London is GMT Standard Time).</summary>
    internal static string ScheduleZone(string zone) => zone == "Europe/London" ? "GMT Standard Time" : zone;

    /// <summary>Each candidate's share of each cover day away, from free/busy: (email: day: share), or the address's
    /// error. Only status, privacy and times are read; subjects never are.</summary>
    public static Dictionary<string, (Dictionary<DateOnly, double>? Away, string Error)> FreeBusy(Config config, IGraph graph,
        IEnumerable<string> emails, LeavePeriod period)
    {
        var output = new Dictionary<string, (Dictionary<DateOnly, double>?, string)>(StringComparer.OrdinalIgnoreCase);
        var addresses = emails.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (addresses.Count == 0)
            return output;
        var zone = ScheduleZone(config.Event.TimeZone);
        var body = new JsonObject
        {
            ["schedules"] = new JsonArray(addresses.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
            ["startTime"] = new JsonObject { ["dateTime"] = $"{PyTime.Iso(period.First)}T00:00:00", ["timeZone"] = zone },
            ["endTime"] = new JsonObject { ["dateTime"] = $"{PyTime.Iso(period.Last.AddDays(1))}T00:00:00", ["timeZone"] = zone },
            ["availabilityViewInterval"] = 60,
        };
        var answer = new ReadOnlyGraph(graph).Send("POST", ReadOnlyGraph.GetSchedule, body, Calendar.Scopes, Calendar.Headers(config.Event.TimeZone));
        foreach (var schedule in (answer["value"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var email = schedule["scheduleId"] is JsonValue id ? Py.Str(id) : "";
            if (Py.Truthy(schedule["error"]))
            {
                output[email] = (null, "their calendar couldn't be read");
                continue;
            }
            var oof = new List<DayEvent>();
            var away = new Dictionary<DateOnly, double>();
            foreach (var item in (schedule["scheduleItems"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (item["start"]?["dateTime"] is not JsonValue s || item["end"]?["dateTime"] is not JsonValue f)
                    continue;
                var start = PyTime.FromIso(PyStr.Head(Py.Str(s), 19));
                var end = PyTime.FromIso(PyStr.Head(Py.Str(f), 19));
                var status = item["status"] is JsonValue st ? Py.Str(st) : "";
                if (status == "oof")
                    oof.Add(new DayEvent("", start, end, false, "oof", [], true, 0));
                if (status is "oof" or "busy" && Py.Truthy(item["isPrivate"]))
                    foreach (var day in period.CoverDays)
                        if (start <= day.ToDateTime(TimeOnly.MinValue) && end >= day.AddDays(1).ToDateTime(TimeOnly.MinValue))
                            away[day] = 1;
            }
            foreach (var day in period.CoverDays)
            {
                var midnight = day.ToDateTime(TimeOnly.MinValue);
                var hours = DayRules.Hours(oof, midnight, midnight.AddDays(1));
                var share = hours >= config.Leave.MinHours - 1e-9 ? 1 : hours >= config.Leave.MinHours / 2 - 1e-9 ? 0.5 : 0;
                if (share > away.GetValueOrDefault(day))
                    away[day] = share;
            }
            output[email] = (away, "");
        }
        foreach (var email in addresses)
            output.TryAdd(email, (null, "no free/busy answer for them"));
        return output;
    }

    /// <summary>Their leave in People First, if People First lets you see it (it shows only your own reporting line:
    /// for anyone else the listing is refused, and that's not a problem). Any absence not rejected, approved or
    /// waiting, counts as away: who and when only.</summary>
    public static Dictionary<DateOnly, double>? PeopleFirstAway(IPeopleFirstApi api, string personId, LeavePeriod period)
    {
        JsonNode? body;
        try
        {
            body = api.Events(personId, period.First, period.Last);
        }
        catch (Exception error) when (error is PeopleFirstException or LeaveError or JsonException)
        {
            return null;
        }
        if (body?["data"]?["events"] is not JsonArray events)
            return null;
        var away = new Dictionary<DateOnly, double>();
        foreach (var e in events.OfType<JsonObject>())
        {
            if (e["state"] is JsonValue st && Py.Str(st) == "Rejected")
                continue;
            if (Delegation.Date(e["startDate"]) is not { } start || Delegation.Date(e["endDate"]) is not { } end)
                continue;
            foreach (var day in period.CoverDays)
                if (start <= day && day <= end)
                    away[day] = 1;
        }
        return away;
    }

    /// <summary>The proposal for one period: each candidate and fallback looked up in People First's delegate search,
    /// their days in worked out, ranked and one recommended. <paramref name="waiting"/>: the leave requests already
    /// waiting for you, as text.</summary>
    public static Proposal Propose(Config config, LeavePeriod period, IGraph graph, IPeopleFirstApi api, string me, List<string> waiting,
        Action<string> log)
    {
        var settings = config.Delegation ?? new DelegationSettings();
        var people = settings.Candidates.Select(c => (Candidate: c, Fallback: false))
            .Concat(settings.Fallback.Select(c => (Candidate: c, Fallback: true))).ToList();
        Dictionary<string, (Dictionary<DateOnly, double>? Away, string Error)> busy;
        try
        {
            busy = FreeBusy(config, graph, people.Select(p => p.Candidate.Email), period);
        }
        catch (Exception error) when (error is not (WriteRefusedException or OutOfMemoryException))
        {
            log($"delegation: free/busy couldn't be read ({error.GetType().Name})");
            busy = new(StringComparer.OrdinalIgnoreCase);
        }
        var covers = new List<CandidateCover>();
        var team = Leave.Team(config, api).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (candidate, fallback) in people)
        {
            var (person, why) = Delegation.Resolve(api, me, candidate.Name);
            if (person is not null && team.Contains(person.PersonId))
                (person, why) = (null, "one of your team, so never a delegate");
            var notes = new List<string>();
            if (person is null)
                notes.Add($"can't be chosen: {why}");
            var free = busy.TryGetValue(candidate.Email, out var b) ? b : (null, "their free/busy wasn't read");
            var pf = person is null ? null : PeopleFirstAway(api, person.PersonId, period);
            if (free.Away is null)
                notes.Add(free.Error);
            double? daysIn = null;
            var outDays = new List<DateOnly>();
            if (free.Away is not null || pf is not null)
            {
                double total = 0;
                foreach (var day in period.CoverDays)
                {
                    var share = Math.Max(free.Away?.GetValueOrDefault(day) ?? 0, pf?.GetValueOrDefault(day) ?? 0);
                    total += 1 - share;
                    if (share > 0)
                        outDays.Add(day);
                }
                daysIn = total;
            }
            covers.Add(new CandidateCover(candidate, fallback, person, daysIn, outDays, string.Join("; ", notes.Where(n => n.Length > 0))));
        }
        var index = covers.Select((c, n) => (c, n)).ToDictionary(x => x.c, x => x.n);
        var ranked = covers.OrderByDescending(c => c.Eligible).ThenByDescending(c => c.DaysIn.HasValue)
            .ThenByDescending(c => c.DaysIn ?? 0).ThenBy(c => c.Fallback).ThenBy(c => index[c]).ToList();
        var half = period.CoverDays.Count / 2.0;
        var known = ranked.Where(c => c.Eligible && c.DaysIn.HasValue).ToList();
        var best = known.FirstOrDefault(c => !c.Fallback && c.DaysIn > half + 1e-9)
                   ?? known.FirstOrDefault()
                   ?? ranked.FirstOrDefault(c => c.Eligible && !c.Fallback)
                   ?? ranked.FirstOrDefault(c => c.Eligible);
        if (best is not null)
            ranked = [best, .. ranked.Where(c => c != best)];
        return new Proposal(period, ranked, best, period.ReturnDay, waiting);
    }

    /// <summary>Leave requests of the types calendar-team-leave-sync reads waiting for your approval, from today to
    /// days_ahead: "Name 12/01 to 14/01" each (names and dates only).</summary>
    public static List<string> Waiting(Config config, IPeopleFirstApi api, DateOnly today)
    {
        var types = config.Types.Select(t => t.Key).Concat(config.Approvals?.Types ?? []).ToHashSet(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var person in Leave.Team(config, api))
        {
            var body = api.Events(person.Id, today, config.WindowEnd(today));
            var typeNames = Leave.Lookup(body?["meta"], "events.eventTypeId");
            foreach (var e in (body?["data"]?["events"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var type = typeNames.FirstOrDefault(t => t.Key == PyBits.Key(e["eventTypeId"])).Value;
                if (type is null || !types.Contains(type) || e["state"] is not JsonValue st || Py.Str(st) != Approvals.PendingState)
                    continue;
                if (Delegation.Date(e["startDate"]) is { } start && Delegation.Date(e["endDate"]) is { } end)
                    output.Add($"{person.Name} {Sync.Fmt(start, end)}");
            }
        }
        return output;
    }

    private static string Days(double days) => days.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>One line on a candidate: "Alex Example: in 6 of 6 days" (or why not).</summary>
    public static string Line(CandidateCover c, int coverDays)
    {
        var who = c.Fallback ? $"{c.Candidate.Name} (fallback)" : c.Candidate.Name;
        var role = c.Person?.Role is { Length: > 0 } r ? $", {r}" : "";
        var days = c.DaysIn is { } d
            ? $"in {Days(d)} of {coverDays} day{(coverDays == 1 ? "" : "s")}"
              + (c.Out.Count > 0 ? $" (out {string.Join(", ", c.Out.Select(o => PyTime.Strftime(o, "%d/%m")))})" : "")
            : "not known whether they're in";
        return $"{who}{role}: {days}" + (c.Note.Length > 0 ? $"; {c.Note}" : "");
    }

    /// <summary>The command that sets it (for the owner to run, with --yes, on their OK).</summary>
    public static string Command(CandidateCover c, DateOnly until) =>
        $"calendar-team-leave-sync delegate set \"{c.Person?.Name ?? c.Candidate.Name}\" --until {PyTime.Iso(until)}";

    /// <summary>The proposal as text: the leave, who's recommended and why, everyone considered, what's waiting, and
    /// the command.</summary>
    public static List<string> Text(Proposal p)
    {
        var period = p.Period;
        var lines = new List<string>
        {
            $"Your leave: {Sync.Fmt(period.First, period.Last)} ({Days(period.Weekdays)} working days away; last day in {PyTime.Strftime(period.BeforeDay, "%d/%m")}, back {PyTime.Strftime(period.ReturnDay, "%d/%m")}).",
        };
        if (p.Recommended is { } best)
            lines.Add($"Proposed delegate: {best.Person?.Name ?? best.Candidate.Name}, until {PyTime.Strftime(p.Until, "%d/%m/%Y")} (the day you're back: People First ends it then, and the check on your return switches it off if it's still on).");
        else
            lines.Add("No one can be proposed: People First's delegate search finds none of the candidates.");
        lines.Add("Who's in while you're away:");
        lines.AddRange(p.Ranked.Select(c => "  " + Line(c, period.CoverDays.Count)));
        lines.Add(p.Waiting.Count == 0
            ? "Nothing is waiting for your approval now."
            : $"Waiting for your approval now ({p.Waiting.Count}): {string.Join("; ", p.Waiting)}. Approve these before you go, or they're the delegate's.");
        lines.Add("It starts when it's saved (People First has no start date), so set it on your last day in. It covers leave, time and claims together.");
        if (p.Recommended is { } chosen)
            lines.Add($"To set it: {Command(chosen, p.Until)} --yes");
        return lines;
    }

    /// <summary>The proposal as a review item's fields.</summary>
    public static JsonObject Item(Proposal p)
    {
        var period = p.Period;
        var best = p.Recommended;
        return new JsonObject
        {
            ["title"] = best is null
                ? $"Leave {Sync.Fmt(period.First, period.Last)}: no delegate can be proposed for your approvals"
                : $"Leave {Sync.Fmt(period.First, period.Last)}: delegate your approvals to {best.Person?.Name ?? best.Candidate.Name} until {PyTime.Strftime(p.Until, "%d/%m")}?",
            ["start"] = PyTime.Iso(period.First),
            ["end"] = PyTime.Iso(period.Last),
            ["until"] = PyTime.Iso(p.Until),
            ["delegate"] = best?.Person?.Name ?? "",
            ["cover"] = string.Join("; ", p.Ranked.Select(c => Line(c, period.CoverDays.Count))),
            ["waiting"] = p.Waiting.Count == 0 ? "none" : string.Join("; ", p.Waiting),
            ["command"] = best is null ? "" : Command(best, p.Until) + " --yes",
        };
    }

    public static JsonObject Json(Proposal p) => new()
    {
        ["first"] = PyTime.Iso(p.Period.First),
        ["last"] = PyTime.Iso(p.Period.Last),
        ["before"] = PyTime.Iso(p.Period.BeforeDay),
        ["return"] = PyTime.Iso(p.Period.ReturnDay),
        ["weekdays"] = JsonValue.Create(p.Period.Weekdays),
        ["cover_days"] = p.Period.CoverDays.Count,
        ["until"] = PyTime.Iso(p.Until),
        ["recommended"] = p.Recommended is { } best ? best.Person?.Name ?? best.Candidate.Name : null,
        ["command"] = p.Recommended is { } c ? Command(c, p.Until) + " --yes" : null,
        ["candidates"] = new JsonArray(p.Ranked.Select(c => (JsonNode?)new JsonObject
        {
            ["name"] = c.Candidate.Name,
            ["fallback"] = c.Fallback,
            ["found"] = c.Eligible,
            ["days_in"] = c.DaysIn is { } d ? JsonValue.Create(d) : null,
            ["out"] = new JsonArray(c.Out.Select(o => (JsonNode?)JsonValue.Create(PyTime.Iso(o))).ToArray()),
            ["note"] = c.Note,
        }).ToArray()),
        ["waiting"] = new JsonArray(p.Waiting.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
    };
}
