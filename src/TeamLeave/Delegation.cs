using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PeopleFirstClient;
using PyCompat;

namespace TeamLeave;

/// <summary>The owner's delegation setting in People First, as read: whether it's on, who to, until when, the record's
/// ETag (a write sends it back as If-Match) and the whole reply (a write sends the record's own fields back).</summary>
public sealed record DelegationSetting(bool Enabled, string? PersonId, DateOnly? EndDate, string? ETag, JsonNode? Reply)
{
    public bool On => Enabled && !string.IsNullOrEmpty(PersonId);
}

/// <summary>Someone People First's delegate search found: their person id, their name as People First shows it
/// ("Known-as Last"), their formal name ("First Last") and their job title.</summary>
public sealed record Candidate(string PersonId, string Name, string FormalName = "", string Role = "")
{
    /// <summary>Whether a name someone typed is this person (either name, ignoring case and extra spaces).</summary>
    public bool Is(string name)
    {
        var wanted = Delegation.Squash(name);
        return wanted.Length > 0 && (wanted == Delegation.Squash(Name) || wanted == Delegation.Squash(FormalName));
    }
}

public enum DelegationOutcome
{
    /// <summary>People First shows the setting as asked.</summary>
    Done,

    /// <summary>Sent, but not confirmed: never sent again; the next sync reads it back.</summary>
    Unknown,

    /// <summary>Not sent, or refused: nothing changed.</summary>
    Failed,

    /// <summary>Journal mode: recorded, not sent.</summary>
    Journaled,
}

public sealed record DelegationResult(DelegationOutcome Outcome, string Message, DelegationSetting? After = null);

/// <summary>What the delegate did to one of your team's absences while it was delegated: whose, when, what (People
/// First's change type) and when they did it. Never the type of leave or its reason.</summary>
public sealed record DelegateAction(Person Person, string AbsenceId, DateOnly Start, DateOnly End, string Change, DateTime At, string By, string Text);

/// <summary>
/// People First delegation (1.18.0): the owner's own setting, "Delegate your manager rights to a colleague whilst
/// you're away", which hands one person authority to create and approve absence, time and claims requests on the
/// owner's behalf. One delegate for everything, no start date (it starts when it's saved), and an end date.
/// <list type="bullet">
/// <item><c>GET /hrm/delegationsettings</c>: <c>isDelegationEnabled</c>, <c>absenceDelegatePersonId</c>,
/// <c>endDate</c>, with an ETag. The record's own link is <c>/hrm/people/{me}/delegationsettings</c>.</item>
/// <item><c>GET /hrm/people/{me}/delegatesearch?q=</c>: who can be chosen (without q it's a 404).</item>
/// <item><b>The write</b>, as People First's web app saves the form (read from its code, 18 Dec 2026; not yet sent
/// live): <c>PUT /hrm/people/{me}/delegationsettings?annotate=t</c> with <c>If-Match</c> and the old-format body
/// <c>{"delegationSetting": {"isDelegationEnabled": true, "absenceDelegatePersonId": "...", "endDate": "2027-01-04"}}</c>;
/// switching off sends enabled false and the person and date empty. Through the write door, once, never resent, then
/// read back.</item>
/// <item><b>What a delegate did</b>: an absence's change history (<c>/hrm/absences/{id}/absenceChanges</c>) marks each
/// change made as a delegate with <c>isDelegate</c>.</item>
/// </list>
/// </summary>
public static partial class Delegation
{
    public const string SettingsPath = "/hrm/delegationsettings";
    public const string EnabledKey = "isDelegationEnabled";
    public const string PersonKey = "absenceDelegatePersonId";
    public const string EndKey = "endDate";
    public const string RecordType = "delegationSetting";

    /// <summary>The state file's key: the delegation calendar-team-leave-sync set, if any (person id and dates, no name).</summary>
    public const string StateKey = "delegation";

    /// <summary>The state file's key for the leave periods a delegation has been proposed for (first day: when).</summary>
    public const string ProposedKey = "delegation_proposed";

    // The record's outcome, in the state file.
    public const string Sending = "sending";
    public const string Set = "set";
    public const string SetUnknown = "unknown";
    public const string Clearing = "clearing";
    public const string ClearUnknown = "clear-unknown";
    public const string Ended = "ended";

    [GeneratedRegex(@"\A/hrm/people/[A-Za-z0-9-]{1,64}/delegationsettings\z", RegexOptions.CultureInvariant)]
    private static partial Regex SelfLink();

    /// <summary>The search, with the name quoted as a form value (a space as +), as the team listing's dates are.</summary>
    public static string SearchPath(string me, string query) =>
        $"/hrm/people/{me}/delegatesearch?q={Uri.EscapeDataString(query).Replace("%20", "+", StringComparison.Ordinal)}";

    internal static string Squash(string text) => string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToUpperInvariant();

    // ---- reading ---------------------------------------------------------------------------------------------------

    /// <summary>The setting, read with its ETag. Throws LeaveError if the reply has no delegation record in it, rather
    /// than guess (a guess could mistake "on" for "off").</summary>
    public static DelegationSetting Read(IPeopleFirstApi api)
    {
        var (reply, etag) = api.GetWithEtag(SettingsPath);
        return Parse(reply, etag);
    }

    public static DelegationSetting Parse(JsonNode? reply, string? etag)
    {
        var record = Record(reply) ?? throw new LeaveError("People First's delegation settings have changed shape (no isDelegationEnabled).");
        if (record[EnabledKey] is not JsonValue e || e.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new LeaveError("People First's delegation settings have changed shape (isDelegationEnabled isn't true or false).");
        var enabled = e.GetValueKind() == JsonValueKind.True;
        return new DelegationSetting(enabled, Id(record[PersonKey]), Date(record[EndKey]), etag, reply);
    }

    /// <summary>The object holding isDelegationEnabled: under data (data.{type}), or at the top.</summary>
    internal static JsonObject? Record(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            if (o.ContainsKey(EnabledKey))
                return o;
            foreach (var (key, value) in o)
                if (key is not ("_links" or "links" or "meta") && Record(value) is { } found)
                    return found;
        }
        else if (node is JsonArray a)
            foreach (var item in a)
                if (Record(item) is { } found)
                    return found;
        return null;
    }

    /// <summary>The key the record sits under in data (delegationSetting), which the write uses as its type.</summary>
    internal static string TypeOf(JsonNode? reply)
    {
        if (reply?["data"] is JsonObject data)
            foreach (var (key, value) in data)
                if (value is JsonObject o && o.ContainsKey(EnabledKey))
                    return key;
        return RecordType;
    }

    /// <summary>The record's own link (where the web app saves it): the record's _links.self, else the reply's.</summary>
    internal static string? SelfOf(JsonNode? reply)
    {
        static string? Href(JsonNode? links) => links?["self"]?["href"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        return Href(Record(reply)?["_links"]) ?? Href(reply?["meta"]?["links"]);
    }

    /// <summary>A date People First gives as "2027-01-04" or "2027-01-04T00:00:00..."; null if none.</summary>
    internal static DateOnly? Date(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: >= 10 } text
        && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private static string? Id(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String when v.GetValue<string>() is { Length: > 0 } s => s,
            JsonValueKind.Number => v.ToJsonString(),
            _ => null,
        }
        : null;

    private static string Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? PyStr.Strip(v.GetValue<string>()) : "";

    /// <summary>Who People First's delegate search finds for a name: each object in the reply with a person id.</summary>
    public static List<Candidate> Search(IPeopleFirstApi api, string me, string query)
    {
        var reply = api.Get(SearchPath(me, query));
        var found = new List<Candidate>();
        Collect(reply, found);
        return found;
    }

    private static void Collect(JsonNode? node, List<Candidate> found)
    {
        if (node is JsonObject o)
        {
            if (Id(o["personId"]) is { } id)
            {
                if (!found.Any(c => c.PersonId == id))
                    found.Add(new Candidate(id, NameOf(o), FormalNameOf(o), Text(o["occupancyTitle"])));
                return;
            }
            foreach (var (key, value) in o)
                if (key is not ("_links" or "links" or "meta"))
                    Collect(value, found);
        }
        else if (node is JsonArray a)
            foreach (var item in a)
                Collect(item, found);
    }

    /// <summary>"Known-as Last" (as People First shows people), else a full or display name.</summary>
    internal static string NameOf(JsonObject o)
    {
        var first = Text(o["knownAs"]) is { Length: > 0 } known ? known : Text(o["firstName"]);
        var full = string.Join(' ', new[] { first, Text(o["lastName"]) }.Where(p => p.Length > 0));
        if (full.Length > 0)
            return full;
        foreach (var key in new[] { "fullName", "displayName", "name", "personName" })
            if (Text(o[key]) is { Length: > 0 } name)
                return name;
        return "";
    }

    private static string FormalNameOf(JsonObject o) => string.Join(' ', new[] { Text(o["firstName"]), Text(o["lastName"]) }.Where(p => p.Length > 0));

    /// <summary>The one person a name means: those the search finds whose name is the one given (either name, any
    /// case), else the only one it finds. Otherwise null, with why (no one, or several: named, so the owner can be
    /// more exact).</summary>
    public static (Candidate? Person, string Why) Resolve(IPeopleFirstApi api, string me, string name)
    {
        var found = Search(api, me, name);
        var exact = found.Where(c => c.Is(name)).ToList();
        if (exact.Count == 1)
            return (exact[0], "");
        if (exact.Count == 0 && found.Count == 1)
            return (found[0], "");
        if (found.Count == 0)
            return (null, $"People First's delegate search finds no one called {Py.ReprString(name)}: they may not be someone you can delegate to, or their name may be spelt differently there");
        var listed = string.Join("; ", (exact.Count > 0 ? exact : found).Take(10).Select(c => c.Role.Length > 0 ? $"{c.Name} ({c.Role})" : c.Name));
        return (null, $"{Py.ReprString(name)} could be any of {(exact.Count > 0 ? exact.Count : found.Count)} people ({listed}): give their full name as People First shows it");
    }

    /// <summary>Whether someone is one of your team (to [people_first] depth): never a delegate, as they'd approve and
    /// see their colleagues' leave.</summary>
    public static bool IsReport(Config config, IPeopleFirstApi api, string personId) =>
        Leave.Team(config, api).Any(p => p.Id == personId);

    /// <summary>A delegate's name from their id: the setting's own annotation if it names them, else their People First
    /// record (/hrm/peopleextended/{id}, which People First lets anyone read for the name). Null if neither answers.</summary>
    public static string? NameById(IPeopleFirstApi api, string personId, JsonNode? reply = null)
    {
        foreach (var (key, value) in Leave.Lookup(reply?["meta"], $"{TypeOf(reply)}.{PersonKey}"))
            if (key == PyBits.Key(JsonValue.Create(personId)) && value.Length > 0)
                return value;
        if (!Approvals.SafeId().IsMatch(personId))
            return null;
        try
        {
            var record = api.Get($"/hrm/peopleextended/{personId}");
            var o = record?["data"] is JsonObject data ? data.Select(p => p.Value).OfType<JsonObject>().FirstOrDefault() : null;
            return o is null ? null : NameOf(o) is { Length: > 0 } name ? name : null;
        }
        catch (Exception error) when (error is PeopleFirstException or LeaveError or JsonException)
        {
            return null;
        }
    }

    // ---- writing ---------------------------------------------------------------------------------------------------

    /// <summary>The body People First's web app sends for this setting: the record's own fields (its links left out)
    /// with the three changed, under its type, with no "data" wrapper (the old format, as approving leave is).</summary>
    public static JsonObject Body(DelegationSetting before, string? personId, DateOnly? until)
    {
        var fields = new JsonObject();
        if (Record(before.Reply) is { } record)
            foreach (var (key, value) in record)
                if (key is not ("_links" or "links" or "meta"))
                    fields[key] = value?.DeepClone();
        fields[EnabledKey] = personId is not null;
        fields[PersonKey] = personId ?? "";
        fields[EndKey] = until is { } day ? PyTime.Iso(day) : "";
        return new JsonObject { [TypeOf(before.Reply)] = fields };
    }

    /// <summary>Whether a setting is what a write asked for: on to this person until this day, or off.</summary>
    public static bool Shows(DelegationSetting setting, string? personId, DateOnly? until) =>
        personId is null ? !setting.On : setting.On && setting.PersonId == personId && setting.EndDate == until;

    /// <summary>Change the setting: on to <paramref name="personId"/> until <paramref name="until"/>, or off (null).
    /// One PUT to the record's own link with If-Match, through the writer (the door's), never resent; then read back.
    /// Never throws for People First's answers (they become the outcome), except a WriteRefusedException, a bug.</summary>
    public static DelegationResult Write(DelegationSetting before, string? personId, DateOnly? until, IPeopleFirstApi reads,
        IPeopleFirstWriter writer, WriteMode mode, Action<string> log)
    {
        var self = SelfOf(before.Reply);
        if (self is null || !SelfLink().IsMatch(self))
        {
            log("delegation: the setting's own link has changed shape; nothing sent");
            return new(DelegationOutcome.Failed, "People First's delegation setting has changed shape, so nothing was sent");
        }
        if (string.IsNullOrEmpty(before.ETag))
        {
            log("delegation: the setting came without an ETag; nothing sent");
            return new(DelegationOutcome.Failed, "People First didn't give the setting's version (ETag), so nothing was sent");
        }
        if (personId is not null && !Approvals.SafeId().IsMatch(personId))
            return new(DelegationOutcome.Failed, "the delegate's id isn't one calendar-team-leave-sync can use, so nothing was sent");
        var what = personId is null ? "switching delegation off" : "delegating";
        try
        {
            writer.Put(self + "?annotate=t", Body(before, personId, until), new Dictionary<string, string> { ["If-Match"] = before.ETag });
        }
        catch (PeopleFirstException error) when (error is not PeopleFirstDeliveryUnknownException
                                                 && (error.NeverSent || error.Status is >= 400 and <= 499))
        {
            log($"delegation: {what} failed{StatusOf(error)}");
            return new(DelegationOutcome.Failed, error.NeverSent
                ? "People First couldn't be reached, so nothing was sent"
                : error.Status == 412
                    ? "People First refused it (412): the setting changed since it was read, so nothing changed"
                    : $"People First refused it ({error.Status}), so nothing changed");
        }
        catch (Exception error) when (error is not (WriteRefusedException or NotSupportedException))
        {
            log($"delegation: {what} may not have gone through{StatusOf(error)}; not sent again");
            return new(DelegationOutcome.Unknown, "it was sent, but its answer was lost: it isn't sent again, and the next sync reads it back");
        }
        if (mode == WriteMode.Journal)
            return new(DelegationOutcome.Journaled, "journal mode: recorded, not sent");
        DelegationSetting after;
        try
        {
            after = Read(reads);
        }
        catch (Exception error) when (error is not (WriteRefusedException or NotSupportedException))
        {
            log($"delegation: {what} sent, but couldn't be read back{StatusOf(error)}");
            return new(DelegationOutcome.Unknown, "it was sent, but People First couldn't be read back to confirm it: the next sync reads it back");
        }
        if (!Shows(after, personId, until))
        {
            log($"delegation: {what} sent, but People First doesn't show it yet");
            return new(DelegationOutcome.Unknown, "it was sent, but People First doesn't show it yet: it isn't sent again, and the next sync reads it back", after);
        }
        log(personId is null ? "delegation: switched off" : "delegation: on");
        return new(DelegationOutcome.Done, "done", after);
    }

    private static string StatusOf(Exception error) => error is PeopleFirstException { Status: { } status } ? $" ({status})" : "";

    // ---- the record in the state file ------------------------------------------------------------------------------

    /// <summary>The delegation calendar-team-leave-sync set, from the state file (a copy), or null.</summary>
    public static JsonObject? Mine(JsonObject state) => state[StateKey] is JsonObject o ? (JsonObject)o.DeepClone() : null;

    public static string? Outcome(JsonObject? record) => record?["outcome"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static string? PersonOf(JsonObject? record) => record?["person"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static DateOnly? UntilOf(JsonObject? record) => Date(record?["until"]);

    public static DateOnly? SinceOf(JsonObject? record) => Date(record?["since"]);

    /// <summary>Whether the record is a delegation calendar-team-leave-sync set that may still be on (set, or sent and
    /// not confirmed either way).</summary>
    public static bool Live(JsonObject? record) => Outcome(record) is Sending or Set or SetUnknown or Clearing or ClearUnknown;

    /// <summary>Whether a delegation on in People First is the one calendar-team-leave-sync set.</summary>
    public static bool IsMine(DelegationSetting setting, JsonObject? record) =>
        setting.On && Live(record) && PersonOf(record) == setting.PersonId;

    /// <summary>The record for a delegation set, or being set: who (People First's id), until when, since when, the
    /// outcome and when. No name.</summary>
    public static JsonObject NewRecord(string personId, DateOnly until, DateOnly since, string outcome, DateTime now, string by) => new()
    {
        ["person"] = personId,
        ["until"] = PyTime.Iso(until),
        ["since"] = PyTime.Iso(since),
        ["outcome"] = outcome,
        ["at"] = Stamp(now),
        ["by"] = by,
    };

    public static void Mark(JsonObject record, string outcome, DateTime now)
    {
        record["outcome"] = outcome;
        record["at"] = Stamp(now);
    }

    private static string Stamp(DateTime now) => now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    // ---- what the delegate did -------------------------------------------------------------------------------------

    /// <summary>Changes made as a delegate (isDelegate in an absence's history) since <paramref name="since"/> to your
    /// team's absences of the types calendar-team-leave-sync reads ([types] and [approvals] types), in the listings
    /// from <paramref name="since"/> to days_ahead. One history read per absence that's been decided (approved or
    /// rejected) or cancelled; still-waiting requests have nothing to show. Names, dates and what was done only.</summary>
    public static List<DelegateAction> DelegateActions(Config config, IPeopleFirstApi api, DateOnly since, DateOnly today, Action<string> log)
    {
        var types = config.Types.Select(t => t.Key).Concat(config.Approvals?.Types ?? []).ToHashSet(StringComparer.Ordinal);
        var end = config.WindowEnd(today);
        var output = new List<DelegateAction>();
        foreach (var person in Leave.Team(config, api))
        {
            var body = api.Events(person.Id, since, end);
            if (body?["data"] is not JsonObject data || data["events"] is not JsonArray events)
                throw new LeaveError("People First's events listing has changed shape (no data.events).");
            var meta = body["meta"];
            var typeNames = Leave.Lookup(meta, "events.eventTypeId");
            foreach (var e in events.OfType<JsonObject>())
            {
                var type = typeNames.FirstOrDefault(t => t.Key == PyBits.Key(e["eventTypeId"])).Value;
                if (type is null || !types.Contains(type))
                    continue;   // dropped unread
                if (Text(e["state"]) == Approvals.PendingState)
                    continue;
                var id = Text(e["eventId"]);
                if (!Approvals.SafeId().IsMatch(id) || Date(e["startDate"]) is not { } start || Date(e["endDate"]) is not { } last)
                    continue;
                JsonNode? history;
                try
                {
                    history = api.Get($"/hrm/absences/{id}/absenceChanges");
                }
                catch (Exception error) when (error is PeopleFirstException or JsonException)
                {
                    log($"delegation: history of absence {id} couldn't be read{StatusOf(error)}");
                    continue;
                }
                foreach (var change in (history?["data"]?["absenceChanges"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (change["isDelegate"] is not JsonValue d || d.GetValueKind() != JsonValueKind.True)
                        continue;
                    if (!DateTime.TryParse(Text(change["dateTime"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                        || DateOnly.FromDateTime(at) < since)
                        continue;
                    var request = new LeaveRequest(id, person, type, start, last, Leave.Full, Leave.Full);
                    output.Add(new DelegateAction(person, id, start, last, Text(change["changeType"]), at, NameOf(change),
                        $"{request.AsAbsence(config).Title(config)} {Sync.Fmt(start, last)}"));
                }
            }
        }
        return output.OrderBy(a => a.At).ToList();
    }

    /// <summary>A change type as a verb: "approval" approved, "rejection" rejected, and so on.</summary>
    public static string Verb(string change) => change switch
    {
        "approval" => "approved",
        "rejection" => "rejected",
        "cancellation" => "cancelled",
        "modification" => "changed",
        "creation" => "booked",
        "creationAndAutoApproval" => "booked and approved",
        _ => change.Length > 0 ? change : "changed",
    };
}
