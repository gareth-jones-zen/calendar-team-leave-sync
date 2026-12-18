using System.Text.Json.Nodes;
using PyCompat;
using WinBackground;
using static TeamLeave.Tests.Fixtures;

namespace TeamLeave.Tests;

/// <summary>People First with a delegation setting and a delegate search, over FakePeopleFirst's team and absences.
/// The setting answers as People First's does (its shape read live, 18 Dec 2026, with the ids made up); a PUT is
/// applied unless the test says otherwise. Everyone here is made up.</summary>
public sealed class DelegationFake(FakePeopleFirst? inner = null) : IPeopleFirstApi
{
    public readonly FakePeopleFirst Inner = inner ?? new FakePeopleFirst();
    public bool Enabled;
    public string Person = "";
    public string End = "";
    public int Version = 5;
    public bool SettingFails;
    public readonly List<(string Path, JsonObject Body, Dictionary<string, string> Headers)> Puts = [];
    public Func<string, JsonObject, JsonNode?>? OnPut;
    public readonly List<string> Searches = [];

    public readonly List<JsonObject> Directory =
    [
        Someone("S1", "Samuel", "Sam", "Rivers", "Engineering Manager"),
        Someone("S2", "Casey", "Casey", "Moor", "Engineering Manager"),
        Someone("S3", "Morgan", "Morgan", "Vale", "Engineering Manager"),
        Someone("S4", "Pat", "Pat", "Quinn", "Technology Director"),
        Someone("S5", "Casey", "Casey", "Moorland", "Developer"),
    ];

    public static JsonObject Someone(string id, string first, string known, string last, string title) => new()
    {
        ["_links"] = new JsonObject { ["self"] = new JsonObject { ["href"] = $"/hrm/peopleextended/{id}" } },
        ["personId"] = id, ["firstName"] = first, ["knownAs"] = known, ["lastName"] = last, ["occupancyTitle"] = title,
    };

    public DelegationFake On(string person, string end)
    {
        (Enabled, Person, End) = (true, person, end);
        return this;
    }

    public string ETag => $"\"v{Version}\"";

    public JsonObject Reply() => new()
    {
        ["meta"] = new JsonObject
        {
            ["links"] = new JsonObject { ["self"] = new JsonObject { ["href"] = "/hrm/delegationsettings" } },
            ["delegationSetting.absenceDelegatePersonId"] = new JsonObject { ["values"] = new JsonArray() },
        },
        ["data"] = new JsonObject
        {
            ["delegationSetting"] = new JsonObject
            {
                ["_links"] = new JsonObject
                {
                    ["self"] = new JsonObject { ["href"] = "/hrm/people/ME/delegationsettings" },
                    ["search"] = new JsonObject { ["href"] = "/hrm/people/ME/delegatesearch" },
                },
                ["absenceDelegatePersonId"] = Person,
                ["isDelegationEnabled"] = Enabled,
                ["endDate"] = End,
            },
        },
    };

    public string Me() => Inner.Me();

    public IReadOnlyList<JsonNode?> TeamMembers(string person) => Inner.TeamMembers(person);

    public JsonNode? Events(string person, DateOnly start, DateOnly end) =>
        person.StartsWith('S') ? throw new PeopleFirstClient.PeopleFirstException($"People First answered 404 to /hrm/people/{person}/events") { Status = 404 }
            : Inner.Events(person, start, end);

    public (JsonNode? Body, string? ETag) GetWithEtag(string path)
    {
        if (path != "/hrm/delegationsettings")
            throw new PeopleFirstClient.PeopleFirstException($"People First answered 404 to {path}") { Status = 404 };
        if (SettingFails)
            throw new PeopleFirstClient.PeopleFirstException("People First answered 500 to /hrm/delegationsettings") { Status = 500 };
        return (Reply(), ETag);
    }

    public JsonNode? Get(string path)
    {
        const string search = "/hrm/people/ME/delegatesearch?q=";
        if (path.StartsWith(search, StringComparison.Ordinal))
        {
            var q = Uri.UnescapeDataString(path[search.Length..].Replace('+', ' ')).ToUpperInvariant();
            Searches.Add(q);
            var found = Directory.Where(p => $"{Py.Str(p["firstName"])} {Py.Str(p["lastName"])}".ToUpperInvariant().Contains(q)
                                             || $"{Py.Str(p["knownAs"])} {Py.Str(p["lastName"])}".ToUpperInvariant().Contains(q));
            return new JsonObject { ["data"] = new JsonObject { ["person"] = new JsonArray(found.Select(p => (JsonNode?)p.DeepClone()).ToArray()) } };
        }
        if (path.StartsWith("/hrm/peopleextended/", StringComparison.Ordinal))
        {
            var id = path["/hrm/peopleextended/".Length..];
            var p = Directory.FirstOrDefault(d => Py.Str(d["personId"]) == id)
                    ?? throw new PeopleFirstClient.PeopleFirstException($"People First answered 404 to {path}") { Status = 404 };
            return new JsonObject { ["data"] = new JsonObject { ["peopleextended"] = p.DeepClone() } };
        }
        return Inner.Get(path);
    }

    public JsonNode? Post(string path, JsonObject body) => Inner.Post(path, body);

    public JsonNode? Put(string path, JsonObject body, IReadOnlyDictionary<string, string> headers)
    {
        Puts.Add((path, (JsonObject)body.DeepClone(), new Dictionary<string, string>(headers)));
        if (OnPut is not null)
            return OnPut(path, body);
        Apply(body);
        return new JsonObject();
    }

    public void Apply(JsonObject body)
    {
        var r = body["delegationSetting"]!;
        Enabled = r["isDelegationEnabled"]!.GetValue<bool>();
        Person = Py.Str(r["absenceDelegatePersonId"]);
        End = Py.Str(r["endDate"]);
        Version++;
    }
}

/// <summary>The owner's calendar and colleagues' free/busy, for proposals: the owner's own entries answer the
/// proposal's calendarView (by its $select), nothing else does; getSchedule answers from Busy.</summary>
public sealed class ProposalGraph : IGraph
{
    public readonly List<JsonObject> Own = [];
    public readonly Dictionary<string, List<JsonObject>> Busy = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Calls = [];

    public static JsonObject Entry(string subject, string start, string end, bool allDay = true, string[]? categories = null) => new()
    {
        ["subject"] = subject,
        ["start"] = new JsonObject { ["dateTime"] = start.Length == 10 ? start + "T00:00:00.0000000" : start },
        ["end"] = new JsonObject { ["dateTime"] = end.Length == 10 ? end + "T00:00:00.0000000" : end },
        ["isAllDay"] = allDay, ["showAs"] = "oof", ["isOrganizer"] = true, ["attendees"] = new JsonArray(),
        ["categories"] = new JsonArray((categories ?? []).Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
    };

    public ProposalGraph Away(string email, string start, string end, string status = "oof", bool isPrivate = false)
    {
        if (!Busy.TryGetValue(email, out var list))
            Busy[email] = list = [];
        list.Add(new JsonObject
        {
            ["status"] = status, ["isPrivate"] = isPrivate,
            ["start"] = new JsonObject { ["dateTime"] = start + "T00:00:00.0000000" },
            ["end"] = new JsonObject { ["dateTime"] = end + "T00:00:00.0000000" },
        });
        return this;
    }

    public IEnumerable<JsonObject> Pages(string url, IReadOnlyList<string> scopes, IReadOnlyDictionary<string, string> headers)
    {
        Calls.Add("GET " + url);
        return url.Contains("$select=" + Proposals.Select, StringComparison.Ordinal) ? Own.Select(e => (JsonObject)e.DeepClone()).ToList() : [];
    }

    public JsonObject Send(string method, string url, JsonObject? body, IReadOnlyList<string> scopes, IReadOnlyDictionary<string, string> headers)
    {
        Calls.Add($"{method} {url}");
        if (method == "POST" && url == ReadOnlyGraph.GetSchedule)
            return new JsonObject
            {
                ["value"] = new JsonArray(body!["schedules"]!.AsArray().Select(s => (JsonNode?)(Unreadable.Contains(Py.Str(s))
                    ? new JsonObject { ["scheduleId"] = Py.Str(s), ["error"] = new JsonObject { ["responseCode"] = "ErrorMailRecipientNotFound" } }
                    : new JsonObject
                    {
                        ["scheduleId"] = Py.Str(s),
                        ["scheduleItems"] = new JsonArray(Busy.GetValueOrDefault(Py.Str(s), []).Select(i => (JsonNode?)i.DeepClone()).ToArray()),
                    })).ToArray()),
            };
        return method == "POST" ? new JsonObject { ["id"] = "new" } : [];
    }

    public void Token()
    {
    }
}

/// <summary>[delegation] and [leave]: off without them, every key, and strict checks.</summary>
public sealed class DelegationSettingsTests
{
    private const string People = """
        [delegation]
        propose = true
        propose_days = 10
        return_check = true
        candidates = [ { name = "Sam Rivers", email = "sam@example.com" }, { name = "Casey Moor", email = "casey@example.com" } ]
        fallback = [ { name = "Pat Quinn", email = "pat@example.com" } ]

        """;

    [Fact]
    public void no_section_is_off_and_leave_has_the_shared_defaults()
    {
        var c = Config();
        Assert.Null(c.Delegation);
        Assert.Equal(5, c.MinWorkingDays);
        Assert.Equal(CalendarDays.LeaveSettings.DefaultSubjects, c.Leave.Subjects.ToString());
        Assert.False(DelegationRun.Wanted(c));
    }

    [Fact]
    public void an_empty_section_is_still_off()
    {
        var d = Config(Settings + "[delegation]\n").Delegation!;
        Assert.Equal((false, 14, false), (d.Propose, d.ProposeDays, d.ReturnCheck));
        Assert.Empty(d.Candidates);
        Assert.False(DelegationRun.Wanted(Config(Settings + "[delegation]\n")));
    }

    [Fact]
    public void every_setting()
    {
        var c = Config(Settings + People + "[leave]\nmin_working_days = 3\nsubjects = '^Away'\n");
        var d = c.Delegation!;
        Assert.Equal((true, 10, true), (d.Propose, d.ProposeDays, d.ReturnCheck));
        Assert.Equal([new DelegateCandidate("Sam Rivers", "sam@example.com"), new DelegateCandidate("Casey Moor", "casey@example.com")], d.Candidates);
        Assert.Equal([new DelegateCandidate("Pat Quinn", "pat@example.com")], d.Fallback);
        Assert.Equal(3, c.MinWorkingDays);
        Assert.Equal("^Away", c.Leave.Subjects.ToString());
        Assert.True(DelegationRun.Wanted(c));
    }

    [Theory]
    [InlineData("propose = \"yes\"", "propose")]
    [InlineData("return_check = 1", "return_check")]
    [InlineData("propose_days = 0", "propose_days")]
    [InlineData("propose_day = 5", "propose_day")]
    [InlineData("propose = true", "needs someone to propose")]
    [InlineData("candidates = \"Sam Rivers\"", "candidates")]
    [InlineData("candidates = [ { name = \"Sam Rivers\" } ]", "email")]
    [InlineData("candidates = [ { email = \"sam@example.com\" } ]", "name")]
    [InlineData("candidates = [ { name = \"Sam Rivers\", email = \"sam@example.com\", rank = 1 } ]", "rank")]
    [InlineData("candidates = [ { name = \"Sam Rivers\", email = \"a@example.com\" }, { name = \"sam rivers\", email = \"b@example.com\" } ]", "twice")]
    [InlineData("candidates = [ { name = \"Pat Quinn\", email = \"a@example.com\" } ]\nfallback = [ { name = \"Pat Quinn\", email = \"a@example.com\" } ]", "both")]
    public void bad_settings_are_errors_that_say_which(string line, string named)
    {
        var error = Assert.Throws<PyValueError>(() => Config(Settings + "[delegation]\n" + line + "\n"));
        Assert.Contains(named, error.Message);
    }

    [Theory]
    [InlineData("min_working_days = 0", "min_working_days")]
    [InlineData("min_hours = 30", "min_hours")]
    [InlineData("out_of_office = true", "out_of_office")]
    public void bad_leave_settings_say_which(string line, string named)
    {
        var error = Assert.Throws<PyValueError>(() => Config(Settings + "[leave]\n" + line + "\n"));
        Assert.Contains(named, error.Message);
    }

    [Fact]
    public void the_base_leave_rules_come_in_with_a_leave_section()
    {
        var c = Config(Settings);
        var folder = Path.GetDirectoryName(c.Path)!;
        File.WriteAllText(Path.Combine(folder, "base-config.toml"), "[leave]\nsubjects = '^Away'\nmin_hours = 4\n");
        var own = Path.Combine(folder, "own.toml");
        File.WriteAllText(own, "base = \"base-config.toml\"\n" + Settings + "[leave]\nmin_working_days = 2\n");
        var loaded = TeamLeave.Config.Load(own);
        Assert.Equal(("^Away", 4.0, 2.0), (loaded.Leave.Subjects.ToString(), loaded.Leave.MinHours, loaded.MinWorkingDays));
        File.WriteAllText(own, "base = \"base-config.toml\"\n" + Settings);
        Assert.Equal(CalendarDays.LeaveSettings.DefaultSubjects, TeamLeave.Config.Load(own).Leave.Subjects.ToString());
    }
}

/// <summary>Reading, writing and checking the delegation setting.</summary>
public sealed class DelegationTests
{
    private readonly List<string> lines = [];

    [Fact]
    public void the_setting_reads_as_people_first_gives_it()
    {
        var pf = new DelegationFake();
        var off = Delegation.Read(pf);
        Assert.False(off.On);
        Assert.Null(off.PersonId);
        Assert.Null(off.EndDate);
        Assert.Equal("\"v5\"", off.ETag);
        var on = Delegation.Read(pf.On("S1", "2027-01-04T00:00:00"));
        Assert.True(on.On);
        Assert.Equal(("S1", D("2027-01-04")), (on.PersonId, on.EndDate));
    }

    [Fact]
    public void a_reply_without_the_setting_is_refused_not_guessed()
    {
        Assert.Throws<LeaveError>(() => Delegation.Parse(new JsonObject { ["data"] = new JsonObject() }, "\"v1\""));
        Assert.Throws<LeaveError>(() => Delegation.Parse(new JsonObject { ["isDelegationEnabled"] = "yes" }, "\"v1\""));
    }

    [Fact]
    public void the_body_is_the_records_own_fields_in_the_old_format()
    {
        var before = Delegation.Read(new DelegationFake());
        Assert.Equal("""{"delegationSetting":{"absenceDelegatePersonId":"S1","isDelegationEnabled":true,"endDate":"2027-01-04"}}""",
            PyJson.Dump(Delegation.Body(before, "S1", D("2027-01-04"))).Replace(" ", ""));
        Assert.Equal("""{"delegationSetting":{"absenceDelegatePersonId":"","isDelegationEnabled":false,"endDate":""}}""",
            PyJson.Dump(Delegation.Body(before, null, null)).Replace(" ", ""));
    }

    [Fact]
    public void a_write_is_one_put_to_the_records_own_link_with_if_match_then_read_back()
    {
        var pf = new DelegationFake();
        var result = Delegation.Write(Delegation.Read(pf), "S1", D("2027-01-04"), new ReadOnlyPeopleFirst(pf),
            WriteDoor.PeopleFirstOnly(WriteMode.Live, "Europe/London", _ => { }).PeopleFirst(pf), WriteMode.Live, lines.Add);
        Assert.Equal(DelegationOutcome.Done, result.Outcome);
        var (path, _, headers) = Assert.Single(pf.Puts);
        Assert.Equal("/hrm/people/ME/delegationsettings?annotate=t", path);
        Assert.Equal(new Dictionary<string, string> { ["If-Match"] = "\"v5\"" }, headers);
        Assert.True(pf.Enabled);
        Assert.Contains("delegation: on", lines);
    }

    [Fact]
    public void an_answer_lost_is_unconfirmed_and_never_resent()
    {
        var pf = new DelegationFake { OnPut = (_, _) => throw new PeopleFirstClient.PeopleFirstDeliveryUnknownException("PUT may or may not have happened") };
        var result = Delegation.Write(Delegation.Read(pf), "S1", D("2027-01-04"), new ReadOnlyPeopleFirst(pf),
            WriteDoor.PeopleFirstOnly(WriteMode.Live, "Europe/London", _ => { }).PeopleFirst(pf), WriteMode.Live, lines.Add);
        Assert.Equal(DelegationOutcome.Unknown, result.Outcome);
        Assert.Single(pf.Puts);
        Assert.Contains("isn't sent again", result.Message);
    }

    [Fact]
    public void sent_but_not_shown_is_unconfirmed()
    {
        var pf = new DelegationFake { OnPut = (_, _) => new JsonObject() };   // accepted, but nothing changes
        var result = Delegation.Write(Delegation.Read(pf), "S1", D("2027-01-04"), new ReadOnlyPeopleFirst(pf),
            WriteDoor.PeopleFirstOnly(WriteMode.Live, "Europe/London", _ => { }).PeopleFirst(pf), WriteMode.Live, lines.Add);
        Assert.Equal(DelegationOutcome.Unknown, result.Outcome);
        Assert.Contains("doesn't show it yet", result.Message);
    }

    [Theory]
    [InlineData(412, "changed since it was read")]
    [InlineData(400, "refused it (400)")]
    public void a_refusal_changes_nothing(int status, string said)
    {
        var pf = new DelegationFake { OnPut = (_, _) => throw new PeopleFirstClient.PeopleFirstException($"People First answered {status}") { Status = status } };
        var result = Delegation.Write(Delegation.Read(pf), "S1", D("2027-01-04"), new ReadOnlyPeopleFirst(pf),
            WriteDoor.PeopleFirstOnly(WriteMode.Live, "Europe/London", _ => { }).PeopleFirst(pf), WriteMode.Live, lines.Add);
        Assert.Equal(DelegationOutcome.Failed, result.Outcome);
        Assert.Contains(said, result.Message);
    }

    [Fact]
    public void a_changed_link_or_no_etag_sends_nothing()
    {
        var pf = new DelegationFake();
        var reply = pf.Reply();
        reply["data"]!["delegationSetting"]!["_links"]!["self"]!["href"] = "/hrm/somewhere/else";
        var writer = WriteDoor.PeopleFirstOnly(WriteMode.Live, "Europe/London", _ => { }).PeopleFirst(pf);
        Assert.Equal(DelegationOutcome.Failed, Delegation.Write(Delegation.Parse(reply, "\"v5\""), "S1", D("2027-01-04"), pf, writer, WriteMode.Live, lines.Add).Outcome);
        Assert.Equal(DelegationOutcome.Failed, Delegation.Write(Delegation.Parse(pf.Reply(), null), "S1", D("2027-01-04"), pf, writer, WriteMode.Live, lines.Add).Outcome);
        Assert.Empty(pf.Puts);
    }

    [Fact]
    public void journal_mode_records_the_put_and_sends_nothing()
    {
        var pf = new DelegationFake();
        var journal = new List<string>();
        var door = WriteDoor.PeopleFirstOnly(WriteMode.Journal, "Europe/London", call => journal.Add(call.Text));
        var result = Delegation.Write(Delegation.Read(pf), "S1", D("2027-01-04"), pf, door.PeopleFirst(pf), door.Mode, lines.Add);
        Assert.Equal(DelegationOutcome.Journaled, result.Outcome);
        Assert.Empty(pf.Puts);
        Assert.StartsWith("PUT people-first:/hrm/people/ME/delegationsettings?annotate=t {", Assert.Single(journal));
    }

    [Fact]
    public void the_fences_and_a_refusing_door_never_put()
    {
        var pf = new DelegationFake();
        Assert.Throws<WriteRefusedException>(() => new ReadOnlyPeopleFirst(pf).Put("/x", [], new Dictionary<string, string>()));
        Assert.Throws<WriteRefusedException>(() => WriteDoor.PeopleFirstOnly(WriteMode.Refuse, "Europe/London", _ => { }).PeopleFirst(pf)
            .Put("/x", [], new Dictionary<string, string>()));
        Assert.Empty(pf.Puts);
    }

    [Fact]
    public void a_people_first_not_opened_to_write_it_refuses_a_put_before_sending()
    {
        using var http = new HttpClient(new RefusingHandler());
        using var api = new PeopleFirstApi(new PeopleFirstClient.Api(new PeopleFirstClient.Settings(url: "https://example.people-first.com"), "token", http));
        Assert.Throws<NotSupportedException>(() => api.Put("/hrm/people/ME/delegationsettings", [], new Dictionary<string, string>()));
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("nothing should be sent");
    }

    [Fact]
    public void the_method_swap_makes_a_marked_post_a_put_and_nothing_else()
    {
        var post = new HttpRequestMessage(HttpMethod.Post, "https://example.people-first.com/api/v1/x");
        post.Headers.TryAddWithoutValidation(DelegationHttp.Marker, "PUT");
        post.Headers.TryAddWithoutValidation("If-Match", "\"v5\"");
        DelegationHttp.MethodSwap.Swap(post);
        Assert.Equal(HttpMethod.Put, post.Method);
        Assert.False(post.Headers.Contains(DelegationHttp.Marker));
        Assert.True(post.Headers.Contains("If-Match"));

        var plain = new HttpRequestMessage(HttpMethod.Post, "https://example.people-first.com/api/v1/y");
        DelegationHttp.MethodSwap.Swap(plain);
        Assert.Equal(HttpMethod.Post, plain.Method);

        var get = new HttpRequestMessage(HttpMethod.Get, "https://example.people-first.com/api/v1/z");
        get.Headers.TryAddWithoutValidation(DelegationHttp.Marker, "PUT");
        Assert.Throws<InvalidOperationException>(() => DelegationHttp.MethodSwap.Swap(get));
    }

    [Fact]
    public void the_read_only_graph_passes_free_busy_and_no_other_post()
    {
        var inner = new RecordingGraph();
        var fence = new ReadOnlyGraph(inner);
        fence.Send("POST", ReadOnlyGraph.GetSchedule, [], Calendar.Scopes, Calendar.Headers("UTC"));
        Assert.Throws<WriteRefusedException>(() => fence.Send("POST", "/me/calendar/getSchedule/x", [], Calendar.Scopes, Calendar.Headers("UTC")));
        Assert.Throws<WriteRefusedException>(() => fence.Send("PATCH", ReadOnlyGraph.GetSchedule, [], Calendar.Scopes, Calendar.Headers("UTC")));
        Assert.Single(inner.Calls);
    }

    [Fact]
    public void a_name_resolves_to_one_person_or_says_why_not()
    {
        var pf = new DelegationFake();
        Assert.Equal("S1", Delegation.Resolve(pf, "ME", "Sam Rivers").Person?.PersonId);
        Assert.Equal("S1", Delegation.Resolve(pf, "ME", "samuel rivers").Person?.PersonId);   // the formal name too
        Assert.Equal("S2", Delegation.Resolve(pf, "ME", "Casey Moor").Person?.PersonId);       // exact beats Casey Moorland
        var (none, why) = Delegation.Resolve(pf, "ME", "Robin Nobody");
        Assert.Null(none);
        Assert.Contains("finds no one called 'Robin Nobody'", why);
        var (many, which) = Delegation.Resolve(pf, "ME", "Casey");
        Assert.Null(many);
        Assert.Contains("Casey Moor (Engineering Manager); Casey Moorland (Developer)", which);
    }

    [Fact]
    public void a_delegates_name_comes_from_their_record()
    {
        var pf = new DelegationFake();
        Assert.Equal("Sam Rivers", Delegation.NameById(pf, "S1"));
        Assert.Null(Delegation.NameById(pf, "S9"));
    }
}

/// <summary>Your leave from your calendar, by the shared [leave] rules, and who to propose.</summary>
public sealed class ProposalTests
{
    private static Config Proposing(string extra = "") => Config(Settings + """
        [delegation]
        propose = true
        candidates = [ { name = "Sam Rivers", email = "sam@example.com" }, { name = "Casey Moor", email = "casey@example.com" }, { name = "Lee Absent", email = "lee@example.com" } ]
        fallback = [ { name = "Pat Quinn", email = "pat@example.com" } ]

        """ + extra);

    private static List<CalendarDays.DayEvent> Events(params JsonObject[] entries)
    {
        var graph = new ProposalGraph();
        graph.Own.AddRange(entries);
        return Proposals.OwnEvents(Proposing(), graph, D("2026-11-01"), D("2027-01-31"));
    }

    [Fact]
    public void a_week_of_leave_joined_to_weekends_and_a_bank_holiday_is_one_period()
    {
        // Entries end at midnight after their last day, as Outlook's all-day entries do.
        static JsonObject Bank(string day) => ProposalGraph.Entry("Bank holiday", day + "T09:00:00", day + "T17:00:00", allDay: false, categories: ["Bank holiday"]);
        var events = Events(ProposalGraph.Entry("Annual leave", "2026-12-21", "2026-12-25"), Bank("2026-12-25"), Bank("2026-12-28"),
            ProposalGraph.Entry("Annual leave", "2026-12-29", "2027-01-01"), Bank("2027-01-01"));
        var period = Assert.Single(Proposals.Periods(Proposing(), events, D("2026-11-01"), D("2027-01-31")));
        Assert.Equal((D("2026-12-21"), D("2027-01-01"), D("2026-12-18"), D("2027-01-04")), (period.First, period.Last, period.BeforeDay, period.ReturnDay));
        Assert.Equal(10, period.Weekdays);
        Assert.Equal(7, period.CoverDays.Count);   // not the bank holidays
    }

    [Fact]
    public void short_leave_half_days_and_a_run_at_the_edge_are_left_out()
    {
        var c = Proposing();
        Assert.Empty(Proposals.Periods(c, Events(ProposalGraph.Entry("Annual leave", "2026-12-01", "2026-12-04")), D("2026-11-01"), D("2027-01-31")));
        var halfDay = Events(ProposalGraph.Entry("Annual leave", "2026-12-01", "2026-12-05"),
            ProposalGraph.Entry("Annual leave (half day)", "2026-12-07T09:00:00", "2026-12-07T12:30:00", allDay: false));
        Assert.Empty(Proposals.Periods(c, halfDay, D("2026-11-01"), D("2027-01-31")));   // 4.5: under 5
        var half = Assert.Single(Proposals.Periods(Proposing("[leave]\nmin_working_days = 4\n"), halfDay, D("2026-11-01"), D("2027-01-31")));
        Assert.Equal((4.5, D("2026-12-07")), (half.Weekdays, half.ReturnDay));   // back for the afternoon
        Assert.Empty(Proposals.Periods(c, Events(ProposalGraph.Entry("Annual leave", "2026-10-26", "2026-11-07")), D("2026-11-01"), D("2027-01-31")));
        // The team's own leave entries (this tool's) are never the owner's.
        var team = ProposalGraph.Entry("Annual leave", "2026-12-01", "2026-12-12");
        team["singleValueExtendedProperties"] = new JsonArray(new JsonObject { ["id"] = Calendar.AbsenceProp, ["value"] = "A1" });
        Assert.Empty(Proposals.Periods(c, Events(team), D("2026-11-01"), D("2027-01-31")));
    }

    private static (Proposal Proposal, ProposalGraph Graph) Propose(Action<ProposalGraph> busy)
    {
        var c = Proposing();
        var graph = new ProposalGraph();
        graph.Own.Add(ProposalGraph.Entry("Annual leave", "2026-11-23", "2026-11-28"));   // Mon 23 to Fri 27 Nov
        busy(graph);
        var period = Proposals.Next(c, graph, Today, 14)!;
        return (Proposals.Propose(c, period, graph, new DelegationFake(), "ME", [], _ => { }), graph);
    }

    [Fact]
    public void whoever_is_in_most_is_recommended_and_someone_the_search_cant_find_never_is()
    {
        var (p, graph) = Propose(g => g.Away("sam@example.com", "2026-11-23", "2026-11-26"));   // Sam out 3 days
        Assert.Equal("Casey Moor", p.Recommended!.Person!.Name);
        Assert.Equal(D("2026-11-30"), p.Until);   // the day back
        Assert.Equal(["Casey Moor", "Pat Quinn", "Sam Rivers", "Lee Absent"], p.Ranked.Select(c => c.Candidate.Name));
        Assert.Equal(2.0, p.Ranked.Single(c => c.Candidate.Name == "Sam Rivers").DaysIn);
        Assert.Contains("can't be chosen", p.Ranked.Single(c => c.Candidate.Name == "Lee Absent").Note);
        Assert.Contains("POST /me/calendar/getSchedule", graph.Calls);
        var text = string.Join("\n", Proposals.Text(p));
        Assert.Contains("To set it: calendar-team-leave-sync delegate set \"Casey Moor\" --until 2026-11-30 --yes", text);
        Assert.Contains("Casey Moor, Engineering Manager: in 5 of 5 days", text);
    }

    [Fact]
    public void a_tie_goes_to_the_one_listed_first_and_a_fallback_only_when_no_candidate_is_in_most_of_it()
    {
        var (tie, _) = Propose(_ => { });
        Assert.Equal("Sam Rivers", tie.Recommended!.Candidate.Name);
        var (away, _) = Propose(g => g.Away("sam@example.com", "2026-11-23", "2026-11-26").Away("casey@example.com", "2026-11-24", "2026-11-28"));
        Assert.Equal("Pat Quinn", away.Recommended!.Candidate.Name);   // Sam in 2, Casey in 1, of 5
        var (privately, _) = Propose(g => g.Away("sam@example.com", "2026-11-23", "2026-11-28", status: "busy", isPrivate: true));
        Assert.Equal("Casey Moor", privately.Recommended!.Candidate.Name);   // a private all-day entry is out too
    }

    [Fact]
    public void an_unreadable_calendar_is_said_and_ranked_after_the_known()
    {
        var (p, _) = Propose(g => g.Unreadable.Add("sam@example.com"));
        Assert.Equal("Casey Moor", p.Recommended!.Candidate.Name);
        var sam = p.Ranked.Single(c => c.Candidate.Name == "Sam Rivers");
        Assert.Null(sam.DaysIn);
        Assert.Contains("their calendar couldn't be read", sam.Note);
    }
}

/// <summary>A sync's delegation step: approvals stand down, the return check, and the proposal.</summary>
public sealed class DelegationSyncTests
{
    private const string Rules = "[approvals]\nact = true\ntypes = [\"Holiday\", \"My Birthday\"]\n";
    private static readonly DateTime Now = new(2026, 11, 12, 10, 0, 0);
    private readonly List<string> lines = [];

    private static Config Settings(string extra = Rules)
    {
        var c = Config(Fixtures.Settings.Replace("max_deletes = 3",
            "max_deletes = 3\nstate_file = \"state.json\"\nlog_file = \"log.txt\"\npause_file = \"pause.json\"") + extra
            + "[review]\nfile = \"review.json\"\nsource = \"team-leave\"\n");
        return TeamLeave.Config.Load(c.Path);
    }

    private static DelegationFake Team() => new(new FakePeopleFirst()
        .Add(Jordan, Event("A1", "2026-12-01", "2026-12-02", state: "AwaitingApproval"))
        .Add(Jordan, Event("A9", "2026-11-20", "2026-11-20"))
        .Add(Robin, Event("B3", "2026-12-15", "2026-12-15")));

    private JsonObject Sync(Config c, DelegationFake pf, IGraph? graph = null, bool dryRun = false)
    {
        graph ??= new RecordingGraph();
        return Runner.Run(c, graph, dryRun ? WriteDoor.Refusing("Europe/London") : WriteDoor.Live(graph, "Europe/London"),
            (_, _, _) => throw new InvalidOperationException("opened, not read"), lines.Add, dryRun: dryRun, hook: true, now: () => Now, today: Today,
            alert: (_, _) => { }, open: (_, _) => pf)!;
    }

    private static List<JsonObject> Items(Config c, string source = "team-leave") =>
        new ReviewQueue.QueueFile(Path.Combine(Path.GetDirectoryName(c.Path)!, "review.json")).Items(source).ToList();

    private static void Record(Config c, string outcome, string until = "2026-11-12", string person = "S1")
    {
        var state = Runner.LoadState(c);
        state["delegation"] = Delegation.NewRecord(person, D(until), D("2026-11-02"), outcome, Now.AddDays(-10), "hand");
        Runner.SaveState(c, state);
    }

    [Fact]
    public void approvals_by_rule_stand_down_while_delegation_is_on_and_resume_after()
    {
        var c = Settings();
        var pf = Team().On("S1", "2026-11-20");
        var report = Sync(c, pf);
        Assert.Empty(pf.Inner.Posts);
        var approvals = report["approvals"]!;
        Assert.Equal("A1", Py.Str(Assert.Single(approvals["delegated"]!.AsArray())!["id"]));
        Assert.Empty(approvals["asked"]!.AsArray());
        Assert.Contains("left to your delegate", Py.Str(approvals["summary"]));
        Assert.Null(TeamLeave.Approvals.Records(Runner.LoadState(c))["A1"]);   // nothing recorded: decided afresh after
        Assert.True(report["delegation"]!["stood_down"]!.GetValue<bool>());
        Assert.DoesNotContain(Items(c), i => Py.Str(i["type"]).StartsWith("approval", StringComparison.Ordinal));   // the calendar's items only

        pf.Enabled = false;
        report = Sync(c, pf);
        Assert.Single(pf.Inner.Posts);
        Assert.Equal("A1", Py.Str(Assert.Single(report["approvals"]!["approved"]!.AsArray())!["id"]));
        Assert.Null(report["delegation"]);   // nothing to say: no [delegation], no record, not on
    }

    [Fact]
    public void approvals_carry_on_if_the_setting_cant_be_read_and_none_of_ours_is_on()
    {
        var c = Settings();
        var pf = Team();
        pf.SettingFails = true;
        Sync(c, pf);
        Assert.Single(pf.Inner.Posts);
        Assert.Contains(lines, l => l.StartsWith("delegation: the setting couldn't be read", StringComparison.Ordinal));

        Record(c, Delegation.Set, until: "2026-11-30");
        var other = Team();
        other.SettingFails = true;
        var report = Sync(c, other);
        Assert.Empty(other.Inner.Posts);   // ours may be on: stand down
        Assert.True(report["delegation"]!["stood_down"]!.GetValue<bool>());
    }

    [Fact]
    public void the_return_check_switches_ours_off_and_raises_what_the_delegate_approved()
    {
        var c = Settings(Rules + "[delegation]\nreturn_check = true\n");
        var pf = Team().On("S1", "2026-11-12");
        pf.Inner.Histories["A9"] = new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["absenceChanges"] = new JsonArray(
                    new JsonObject { ["changeType"] = "creation", ["dateTime"] = "2026-11-03T09:00:00", ["firstName"] = "Jordan", ["lastName"] = "Lee", ["isDelegate"] = false },
                    new JsonObject { ["changeType"] = "approval", ["dateTime"] = "2026-11-05T11:18:38.7491301", ["firstName"] = "Samuel", ["knownAs"] = "Sam", ["lastName"] = "Rivers", ["isDelegate"] = true }),
            },
        };
        Record(c, Delegation.Set);
        var report = Sync(c, pf);

        var (path, body, _) = Assert.Single(pf.Puts);
        Assert.Equal("/hrm/people/ME/delegationsettings?annotate=t", path);
        Assert.False(body["delegationSetting"]!["isDelegationEnabled"]!.GetValue<bool>());
        Assert.False(pf.Enabled);
        var record = Delegation.Mine(Runner.LoadState(c))!;
        Assert.Equal(Delegation.Ended, Delegation.Outcome(record));
        Assert.True(record["returned"]!.GetValue<bool>());
        Assert.Single(pf.Inner.Posts);   // off now, so A1 is approved by rule in the same run
        var item = Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-approved");
        Assert.Contains("Sam Rivers approved Jordan Lee annual leave 20/11 (05/11)", Py.Str(item["changes"]));

        Sync(c, pf);   // once only
        Assert.Single(pf.Puts);
        Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-approved");
    }

    [Fact]
    public void the_return_check_waits_for_the_end_date_is_held_while_paused_and_skipped_on_a_dry_run()
    {
        var c = Settings(Rules + "[delegation]\nreturn_check = true\n");
        var pf = Team().On("S1", "2026-11-20");
        Record(c, Delegation.Set, until: "2026-11-20");
        Sync(c, pf);
        Assert.Empty(pf.Puts);

        Record(c, Delegation.Set);
        File.WriteAllBytes(c.PauseFile!, PauseState.Empty.With("all", new DateTimeOffset(Now.AddHours(-1)), null, "Kestrel week", false).ToBytes());
        Sync(c, pf);
        Assert.Empty(pf.Puts);
        Assert.Contains("delegation: switching it off is held while paused; the first sync after the pause does it", lines);
        File.Delete(c.PauseFile!);

        var report = Sync(c, pf, dryRun: true);
        Assert.Empty(pf.Puts);
        Assert.True(report["delegation"]!["would_clear"]!.GetValue<bool>());
        Assert.Equal(Delegation.Set, Delegation.Outcome(Delegation.Mine(Runner.LoadState(c))));
    }

    [Fact]
    public void the_return_check_leaves_a_delegation_it_didnt_set_alone()
    {
        var c = Settings(Rules + "[delegation]\nreturn_check = true\n");
        var pf = Team().On("S2", "2026-11-30");   // someone else, set by hand in People First
        Record(c, Delegation.Set);
        Sync(c, pf);
        Assert.Empty(pf.Puts);
        Assert.True(pf.Enabled);
        Assert.Contains("set outside calendar-team-leave-sync: left alone", Py.Str(Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-not-off")["title"]));
    }

    [Fact]
    public void an_unconfirmed_delegation_is_confirmed_when_people_first_shows_it_and_never_resent()
    {
        var c = Settings();
        var pf = Team().On("S1", "2026-11-30");
        Record(c, Delegation.SetUnknown, until: "2026-11-30");
        Sync(c, pf);
        Assert.Empty(pf.Puts);
        Assert.Equal(Delegation.Set, Delegation.Outcome(Delegation.Mine(Runner.LoadState(c))));
        Assert.Contains("delegation: the delegation sent earlier went through", lines);
    }

    [Fact]
    public void a_run_that_stopped_while_sending_is_raised_as_unconfirmed()
    {
        var c = Settings();
        Record(c, Delegation.Sending, until: "2026-11-30");
        Sync(c, Team());
        Assert.Equal(Delegation.SetUnknown, Delegation.Outcome(Delegation.Mine(Runner.LoadState(c))));
        Assert.Contains("may or may not have gone through", Py.Str(Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-unconfirmed")["title"]));
    }

    [Fact]
    public void a_proposal_is_raised_once_per_leave_with_whats_waiting()
    {
        var c = Settings(Rules + """
            [delegation]
            propose = true
            candidates = [ { name = "Sam Rivers", email = "sam@example.com" }, { name = "Casey Moor", email = "casey@example.com" } ]

            """);
        var graph = new ProposalGraph().Away("sam@example.com", "2026-11-23", "2026-11-25");
        graph.Own.Add(ProposalGraph.Entry("Annual leave", "2026-11-23", "2026-11-28"));
        var pf = Team();
        pf.Inner.Listings[Jordan.Id][0]["eventTypeId"] = "T4";   // not a type the rules approve, so it's still waiting
        var report = Sync(c, pf, graph);
        var item = Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-proposed");
        Assert.Equal("Leave 23/11 to 27/11: delegate your approvals to Casey Moor until 30/11?", Py.Str(item["title"]));
        Assert.Equal("calendar-team-leave-sync delegate set \"Casey Moor\" --until 2026-11-30 --yes", Py.Str(item["command"]));
        Assert.Equal("none", Py.Str(item["waiting"]));   // an Appointment: not a type it reads
        Assert.Equal("Casey Moor", Py.Str(report["delegation"]!["proposal"]!["recommended"]));
        Assert.Empty(pf.Puts);

        Sync(c, pf, graph);
        Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-proposed");
    }

    [Fact]
    public void no_proposal_on_a_dry_run_or_while_delegation_is_already_on()
    {
        var c = Settings("[delegation]\npropose = true\ncandidates = [ { name = \"Sam Rivers\", email = \"sam@example.com\" } ]\n");
        var graph = new ProposalGraph();
        graph.Own.Add(ProposalGraph.Entry("Annual leave", "2026-11-23", "2026-11-28"));
        Sync(c, Team(), graph, dryRun: true);
        Sync(c, Team().On("S1", "2026-11-30"), graph);
        Assert.DoesNotContain(Items(c), i => Py.Str(i["type"]) == "delegation-proposed");
        Assert.DoesNotContain("POST " + ReadOnlyGraph.GetSchedule, graph.Calls);
    }
}

/// <summary>The delegate command: reads, previews, and set and clear with --yes.</summary>
public sealed class DelegateCliTests
{
    private static readonly DateTime Now = new(2026, 11, 12, 10, 0, 0);

    private static Config Settings(string extra = "")
    {
        var c = Config(Fixtures.Settings.Replace("max_deletes = 3",
            "max_deletes = 3\nstate_file = \"state.json\"\nlog_file = \"log.txt\"\npause_file = \"pause.json\"") + extra
            + "[review]\nfile = \"review.json\"\nsource = \"team-leave\"\n");
        return TeamLeave.Config.Load(c.Path);
    }

    private static (int Code, string Out, string Err) Cli(Config c, DelegationFake pf, params string[] argv) => Cli(c, pf, null, argv);

    private static (int Code, string Out, string Err) Cli(Config c, DelegationFake pf, IGraph? graph, params string[] argv)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = TeamLeave.Cli.Run(["--config", c.Path, .. argv], new CliHost
        {
            Out = output,
            Err = error,
            Graph = (_, _) => graph ?? new RecordingGraph(),
            ReadPeopleFirst = (_, _, _) => throw new InvalidOperationException("opened, not read"),
            OpenPeopleFirst = (_, _) => pf,
            OpenPeopleFirstToWrite = (_, _) => pf,
            Notify = (_, _) => { },
            Now = () => Now,
        });
        return (code, output.ToString(), error.ToString());
    }

    private static List<JsonObject> Items(Config c) =>
        new ReviewQueue.QueueFile(Path.Combine(Path.GetDirectoryName(c.Path)!, "review.json")).Items("team-leave").ToList();

    [Fact]
    public void status_says_whether_its_on_to_whom_and_whose()
    {
        var c = Settings();
        Assert.Equal("Delegation is off: your approvals aren't delegated in People First.\n", Cli(c, new DelegationFake(), "delegate", "status").Out.ReplaceLineEndings("\n"));
        var (code, output, _) = Cli(c, new DelegationFake().On("S1", "2027-01-04"), "delegate", "status");
        Assert.Equal(0, code);
        Assert.Contains("Delegation is on: your approvals go to Sam Rivers until 04/01/2027 (not set by calendar-team-leave-sync).", output);
        var json = JsonNode.Parse(Cli(c, new DelegationFake().On("S1", "2027-01-04"), "delegate", "status", "--json").Out)!;
        Assert.Equal(("Sam Rivers", "2027-01-04", false), (Py.Str(json["delegate"]), Py.Str(json["until"]), json["mine"]!.GetValue<bool>()));
    }

    [Fact]
    public void search_lists_who_people_first_offers()
    {
        var (code, output, _) = Cli(Settings(), new DelegationFake(), "delegate", "search", "Casey");
        Assert.Equal(0, code);
        Assert.Contains("  Casey Moor, Engineering Manager", output);
        Assert.Contains("  Casey Moorland, Developer", output);
        Assert.Contains("  Sam Rivers (Samuel Rivers), Engineering Manager", Cli(Settings(), new DelegationFake(), "delegate", "search", "Sam").Out);
    }

    [Fact]
    public void set_without_yes_is_a_preview_that_changes_nothing()
    {
        var c = Settings();
        var pf = new DelegationFake();
        var (code, output, _) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30");
        Assert.Equal(0, code);
        Assert.Contains("Would delegate your approvals in People First to Sam Rivers (Engineering Manager) until 30/11/2026.", output);
        Assert.Contains("Nothing was changed: run it again with --yes to do it.", output);
        Assert.Empty(pf.Puts);
        Assert.Null(Delegation.Mine(Runner.LoadState(c)));
    }

    [Fact]
    public void set_yes_writes_once_reads_back_and_records_it()
    {
        var c = Settings();
        var pf = new DelegationFake();
        var (code, output, _) = Cli(c, pf, "delegate", "set", "sam rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(0, code);
        Assert.Contains("Delegated: your approvals go to Sam Rivers until 30/11/2026.", output);
        Assert.Single(pf.Puts);
        var record = Delegation.Mine(Runner.LoadState(c))!;
        Assert.Equal((Delegation.Set, "S1", "2026-11-30", "2026-11-12"), (Delegation.Outcome(record), Py.Str(record["person"]), Py.Str(record["until"]), Py.Str(record["since"])));
        Assert.DoesNotContain("Sam", Runner.LoadState(c).ToJsonString());   // no names in the state file

        (code, output, _) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(0, code);
        Assert.Contains("Nothing to do", output);
        Assert.Single(pf.Puts);

        (code, output, _) = Cli(c, pf, "delegate", "status");
        Assert.Contains("(set by calendar-team-leave-sync)", output);

        (code, _, _) = Cli(c, pf, "delegate", "clear", "--yes");
        Assert.Equal(0, code);
        Assert.Equal(2, pf.Puts.Count);
        Assert.False(pf.Enabled);
        Assert.Equal(Delegation.Ended, Delegation.Outcome(Delegation.Mine(Runner.LoadState(c))));
    }

    [Fact]
    public void a_delegation_it_didnt_set_is_never_replaced_or_cleared_without_replace()
    {
        var c = Settings();
        var pf = new DelegationFake().On("S2", "2026-11-20");
        var (code, _, error) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(2, code);
        Assert.Contains("didn't set this delegation, so it leaves it alone; nothing was sent. To replace it anyway, add --replace.", error);
        (code, _, error) = Cli(c, pf, "delegate", "clear", "--yes");
        Assert.Equal(2, code);
        Assert.Empty(pf.Puts);
        Assert.Contains("didn't set this delegation", Cli(c, pf, "delegate", "clear").Out);

        (code, _, _) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes", "--replace");
        Assert.Equal(0, code);
        Assert.Equal("S1", pf.Person);
    }

    [Fact]
    public void a_hard_pause_refuses_set_and_a_soft_one_says_and_goes()
    {
        var c = Settings();
        var pf = new DelegationFake();
        File.WriteAllBytes(c.PauseFile!, PauseState.Empty.With("all", new DateTimeOffset(Now.AddHours(-1)), null, "Kestrel week", true).ToBytes());
        var (code, _, error) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(2, code);
        Assert.Contains("held, nothing sent", error);
        Assert.Empty(pf.Puts);
        Assert.Null(Delegation.Mine(Runner.LoadState(c)));

        File.WriteAllBytes(c.PauseFile!, PauseState.Empty.With("all", new DateTimeOffset(Now.AddHours(-1)), null, "Kestrel week", false).ToBytes());
        string output;
        (code, output, _) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(0, code);
        Assert.Contains("this goes because you ran it by hand", output);
        Assert.Single(pf.Puts);
    }

    [Fact]
    public void an_unconfirmed_set_is_recorded_and_raised_and_a_refused_one_leaves_no_record()
    {
        var c = Settings();
        var pf = new DelegationFake { OnPut = (_, _) => throw new PeopleFirstClient.PeopleFirstDeliveryUnknownException("PUT may or may not have happened") };
        var (code, _, error) = Cli(c, pf, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(2, code);
        Assert.Contains("Not confirmed:", error);
        Assert.Equal(Delegation.SetUnknown, Delegation.Outcome(Delegation.Mine(Runner.LoadState(c))));
        Assert.Contains("wasn't confirmed", Py.Str(Assert.Single(Items(c), i => Py.Str(i["type"]) == "delegation-unconfirmed")["title"]));

        var c2 = Settings();
        var refused = new DelegationFake { OnPut = (_, _) => throw new PeopleFirstClient.PeopleFirstException("People First answered 400") { Status = 400 } };
        (code, _, error) = Cli(c2, refused, "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(2, code);
        Assert.Contains("Not changed: People First refused it (400), so nothing changed.", error);
        Assert.Null(Delegation.Mine(Runner.LoadState(c2)));
    }

    [Fact]
    public void one_of_your_team_is_never_a_delegate()
    {
        var pf = new DelegationFake();
        pf.Directory.Add(DelegationFake.Someone(Jordan.Id, "Jordan", "Jordan", "Lee", "Developer"));
        var (code, _, error) = Cli(Settings(), pf, "delegate", "set", "Jordan Lee", "--until", "2026-11-30", "--yes");
        Assert.Equal(2, code);
        Assert.Contains("Jordan Lee is one of your team", error);
        Assert.Empty(pf.Puts);
        Assert.Equal(2, Cli(Settings(), pf, "delegate", "set", "Jordan Lee", "--until", "2026-11-30").Code);

        var c = Settings("[delegation]\ncandidates = [ { name = \"Jordan Lee\", email = \"jordan@example.com\" }, { name = \"Sam Rivers\", email = \"sam@example.com\" } ]\n");
        var graph = new ProposalGraph();
        graph.Own.Add(ProposalGraph.Entry("Annual leave", "2026-12-07", "2026-12-12"));
        var output = Cli(c, pf, graph, "delegate", "propose").Out;
        Assert.Contains("one of your team, so never a delegate", output);
        Assert.Contains("delegate set \"Sam Rivers\"", output);
    }

    [Fact]
    public void journal_mode_sends_and_records_nothing()
    {
        var c = Settings();
        var pf = new DelegationFake();
        var (code, output, _) = Cli(c, pf, "--writes", "journal", "delegate", "set", "Sam Rivers", "--until", "2026-11-30", "--yes");
        Assert.Equal(0, code);
        Assert.Contains("Not sent (journal mode).", output);
        Assert.Empty(pf.Puts);
        Assert.Null(Delegation.Mine(Runner.LoadState(c)));
    }

    [Theory]
    [InlineData("Robin Nobody", "2026-11-30", "finds no one called 'Robin Nobody'")]
    [InlineData("Casey", "2026-11-30", "could be any of 2 people")]
    [InlineData("Sam Rivers", "2026-11-01", "is in the past")]
    public void a_name_or_date_it_cant_use_is_refused_before_anything_is_sent(string name, string until, string said)
    {
        var pf = new DelegationFake();
        var (code, _, error) = Cli(Settings(), pf, "delegate", "set", name, "--until", until, "--yes");
        Assert.Equal(2, code);
        Assert.Contains(said, error);
        Assert.Empty(pf.Puts);
    }

    [Theory]
    [InlineData("the following arguments are required: action", "delegate")]
    [InlineData("invalid choice: 'on'", "delegate", "on")]
    [InlineData("required: name", "delegate", "set")]
    [InlineData("required: --until", "delegate", "set", "Sam Rivers")]
    [InlineData("required: --since", "delegate", "approved")]
    [InlineData("--until: only for set", "delegate", "status", "--until", "2026-11-30")]
    [InlineData("--yes: only for set and clear", "delegate", "status", "--yes")]
    [InlineData("--replace: only for set and clear", "delegate", "propose", "--replace")]
    [InlineData("invalid date", "delegate", "set", "Sam Rivers", "--until", "30/11/2026")]
    public void usage_errors(string said, params string[] argv)
    {
        var (code, _, error) = Cli(Settings(), new DelegationFake(), argv);
        Assert.Equal(2, code);
        Assert.Contains(said, error);
    }

    [Fact]
    public void approved_lists_only_what_a_delegate_did()
    {
        var pf = new DelegationFake(new FakePeopleFirst()
            .Add(Jordan, Event("A9", "2026-11-20", "2026-11-20"))
            .Add(Robin, Event("B9", "2026-11-23", "2026-11-24", state: "Rejected")));
        pf.Inner.Histories["A9"] = new JsonObject
        {
            ["data"] = new JsonObject { ["absenceChanges"] = new JsonArray(
                new JsonObject { ["changeType"] = "approval", ["dateTime"] = "2026-11-05T11:00:00", ["firstName"] = "Sam", ["lastName"] = "Rivers", ["isDelegate"] = true }) },
        };
        pf.Inner.Histories["B9"] = new JsonObject
        {
            ["data"] = new JsonObject { ["absenceChanges"] = new JsonArray(
                new JsonObject { ["changeType"] = "rejection", ["dateTime"] = "2026-11-06T09:30:00", ["firstName"] = "Alex", ["lastName"] = "Example", ["isDelegate"] = false }) },
        };
        var (code, output, _) = Cli(Settings(), pf, "delegate", "approved", "--since", "2026-11-02");
        Assert.Equal(0, code);
        Assert.Contains("  05/11 11:00 Sam Rivers approved Jordan Lee annual leave 20/11", output);
        Assert.DoesNotContain("Robin", output);
        Assert.Contains("No change to your team's leave was made by a delegate since 06/11/2026.",
            Cli(Settings(), pf, "delegate", "approved", "--since", "2026-11-06").Out);
    }

    [Fact]
    public void propose_reads_and_says_who()
    {
        var c = Settings("[delegation]\ncandidates = [ { name = \"Sam Rivers\", email = \"sam@example.com\" } ]\n");
        var graph = new ProposalGraph();
        graph.Own.Add(ProposalGraph.Entry("Annual leave", "2026-12-07", "2026-12-12"));
        var pf = new DelegationFake();
        var (code, output, _) = Cli(c, pf, graph, "delegate", "propose");
        Assert.Equal(0, code);
        Assert.Contains("Your leave: 07/12 to 11/12 (5 working days away; last day in 04/12, back 14/12).", output);
        Assert.Contains("To set it: calendar-team-leave-sync delegate set \"Sam Rivers\" --until 2026-12-14 --yes", output);
        Assert.Contains("Your leave: 07/12 to 11/12", Cli(c, pf, graph, "delegate", "propose", "--from", "2026-12-09").Out);
        Assert.Empty(pf.Puts);
        Assert.Contains("No one to propose", Cli(Settings(), pf, graph, "delegate", "propose").Out);
    }
}
