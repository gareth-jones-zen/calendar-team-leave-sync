# calendar-team-leave-sync

**Your direct reports' approved leave, copied from People First (MHR) into your Outlook calendar, and
kept in step**, so you no longer type it in by hand. Leave that's approved appears; leave that's
changed is updated; leave that's cancelled or rejected disappears. **Optionally, routine leave requests
are approved by rules you set**, and the rest are raised with you, with who's in each day.

People First's own calendar link (Cronofy) only puts each person's leave in *their own* calendar, not
their manager's, so a manager otherwise copies it by hand.

```
calendar-team-leave-sync sync --dry-run        what it would add, change and remove
calendar-team-leave-sync sync                  do it
calendar-team-leave-sync autostart on          every 15 minutes during the day, and at logon
calendar-team-leave-sync approvals             with [approvals]: what the rules make of each waiting request
calendar-team-leave-sync approve ID            what approving one request yourself would do (writes nothing)
calendar-team-leave-sync approve ID --yes      approve it
calendar-team-leave-sync leave-left            each report's annual leave this year: taken, booked, waiting, left to book
calendar-team-leave-sync delegate status       whether your approvals are delegated in People First, to whom, until when
calendar-team-leave-sync delegate set "NAME" --until DATE --yes
                                 delegate them while you're away (without --yes, a preview); delegate clear --yes ends it
calendar-team-leave-sync delegate propose      who to delegate to for your next leave, from who's in (reads only)
calendar-team-leave-sync digest                People First's notifications email (JSON on stdin): 0 if it's only leave requests
                                 calendar-team-leave-sync has seen (and likes), 75 if one isn't seen yet, 1 for anything else
calendar-team-leave-sync capabilities          what it honours, one per line (pause)
```

## Install

Windows (x64) with Microsoft Edge, which Windows has; nothing else.

1. Download `calendar-team-leave-sync-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/calendar-team-leave-sync/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\calendar-team-leave-sync`. The scheduled task (`autostart`) runs the program from there.
3. Run the commands below from that folder, or add it to your `PATH`.

It holds two programs: `calendar-team-leave-sync.exe`, for a console, and `calendar-team-leave-sync-background.exe`, the same program with no
window, which the scheduled task runs.

### Upgrading from team-leave (1.6.x and earlier)

The tool was called `team-leave` until 1.7.0. Its calendar entries keep their hidden `team-leave.absence` and
`team-leave.hash` properties, so the renamed tool recognises them and never duplicates them. To move an install:
`team-leave autostart off`; unzip 1.7.0 to `%LOCALAPPDATA%\Programs\calendar-team-leave-sync`; point `log_file` and
`state_file` at the new names (or move the files; the state also holds the leave requests already seen); run
`calendar-team-leave-sync sync --dry-run`, which should show nothing to add, change or remove; then
`calendar-team-leave-sync autostart on` and delete the old folder. The default body text still names team-leave, so no entry is rewritten.

## Getting started

```
calendar-team-leave-sync config                # creates %APPDATA%\calendar-team-leave-sync\config.toml; edit it
calendar-team-leave-sync sign-in               # Microsoft (a browser), then People First (a window)
calendar-team-leave-sync sync --dry-run        # check the plan
calendar-team-leave-sync sync --adopt --dry-run   # ...if you've been entering leave by hand
calendar-team-leave-sync sync                  # or sync --adopt
calendar-team-leave-sync autostart on
```

A minimal settings file:

```toml
login_hint = "you@example.com"

[people_first]
url = "https://yourorg.people-first.com"
```

## What it reads, and what it keeps

- **People First, as you**: your direct reports (`/hrm/people/{you}/team`), then each one's absences from today to the end of the look-ahead window (`days_ahead`, or `long_range_months_ahead` calendar months) (`/hrm/people/{id}/events`). **Nothing else.** It never reads `/hrm/absences/{id}`, which carries the reason, or the Calendar API, which carries free text.
- **Only the absence types in `[types]` and the states in `states` are kept** (by default "Holiday" and "Approved"). Everything else (sickness, appointments, pending requests) is dropped as it's read, and never logged, stored or reported.
- **The type never reaches your calendar.** Each type maps to a title template; include a birthday day off, say, and give it the annual-leave title, and nobody can tell.
- **Nothing about anyone's leave is stored on disk.** The calendar is the record. The state file holds the failure count and the last run's counts; the log holds counts and People First absence ids, never names, dates or types.
- **`leave-left`** (below) reads a little more, by hand only and never in a sync: each report's occupancy, allowance
  summary and allowance details, and their listing for the leave year (and the next). Its figures are printed and
  nothing else: never logged, stored or notified.
- **Delegation** (`delegate`, `[delegation]`, below): your own delegation setting (`/hrm/delegationsettings`), People
  First's delegate search, a delegate's name (`/hrm/peopleextended/{id}`), and for a proposal your own calendar and
  your candidates' free/busy (status and times only). The state file records the delegation it set as People First
  ids and dates, never a name.
- **With `[approvals]`** (below), the same listings give a little more, kept in memory only: the requests waiting for approval of its types, and who's away when (any absence that isn't rejected, as person and dates: never its type or state), for the cover rule. Each waiting request's history (`/hrm/absences/{id}/absenceChanges`) and approval template are read too. While a request is waiting, the state file records its id, the person's People First id, its dates and what was decided; the record goes once it's no longer waiting.

## What it writes

One entry per absence, in your own calendar: **all day, no attendees, shown as free, no reminder, the
"Planned" category, normal sensitivity**, and a one-line body: *"Synced from People First by
team-leave. Changes made here are overwritten."* (the old name, kept: the body is part of each entry's hash). All of
these are settings.

| Leave | Title |
|---|---|
| Whole days | `Alex Example annual leave` |
| A morning, or an afternoon | `Alex Example annual leave (AM)` / `(PM)` |
| Several days, starting in the afternoon | `Alex Example annual leave (from PM)` |
| Several days, ending at midday | `Alex Example annual leave (to AM)` |

The titles are built by background-tools-lib's `ReportLeaveTitles` (`CalendarDays`), the one definition of these
entries: mail-triage reads them back with the same code for its 1:1 rules, so the two can't drift apart. They're byte
for byte what earlier versions wrote, so upgrading rewrites nothing.

Names are People First's first and last names; `[names]` maps any to the name you use ("Robert
Example" = "Bob Example").

## How it keeps in step

- **Each entry carries two hidden properties** (Outlook single-value extended properties): the People First absence id, and a hash of what was written. **Only entries with them are calendar-team-leave-sync's.** It never changes or deletes anything else.
- **Every run recomputes the whole window and compares it with your calendar**: missing entries are created, ones that differ are rewritten (including a title or dates you edited by hand), and ones whose absence has gone are deleted. There's no local list to go stale: lose the state file and nothing happens.
- **The past is never touched.** Entries that ended before today are left as they are, even if the leave changes in People First.
- **A run with nothing to change makes only the reads.**

**Leave you've already entered by hand isn't duplicated.** An entry you organise, with no attendees,
all day, titled `<Name> annual leave` or `<Name> on leave` (half-day marks allowed), on exactly the
same days, stops calendar-team-leave-sync creating its own, and so do several such entries that between them cover
every weekday of the leave (entered in pieces around a weekend). **`sync --adopt` takes over the exact
ones** that start today or later: they're stamped as calendar-team-leave-sync's and retitled to the settings, so later
changes in People First reach them. Entries in pieces are never adopted; delete them by hand and
calendar-team-leave-sync writes one entry. A dry run also lists hand-made entries that match no approved leave.

## Safety stops

**Nothing is written at all** if:
- **any People First read fails**: a failed read must never look like cancelled leave;
- **People First gives no leave at all while calendar-team-leave-sync has future entries** ("everything vanished");
- **more than `max_deletes` (default 5) entries would be removed** in one run.

The stop is notified. If the removals are real, check with `sync --dry-run`, then run `sync --max-deletes N` once.

## Leave approvals: `[approvals]`

**Routine leave requests are approved by rules, and the rest are raised with you**, with every reason and who's in on
each working day. **Nothing is ever rejected.** With no `[approvals]` section, none of this happens.

```toml
[approvals]
act = false                # false (the default): preview, approving nothing
max_per_run = 5            # never more approvals than this in one run
types = ["Holiday", "My Birthday"]
min_in = 1                 # at least this many of the team in on every working day it covers
max_working_days = 10      # longer: ask
notice_days = 7            # less notice than this: ask...
short_notice_ok_days = 2   # ...unless it's this many working days or fewer
protected = [ { start = "2027-02-08", end = "2027-02-09", why = "cutover" } ]   # overlapping: ask
no_cover_needed = [ { start = "2026-12-24", end = "2027-01-01", why = "Christmas" } ]   # min_in not checked on these days
notify = true              # a notification when a request needs you, once per request
```

**A request is approved only if every rule holds:**
- its type is one of `types`;
- it doesn't change leave already approved: its history has no approval, auto-approval or modification;
- on every working day it covers, at least `min_in` of the team are in. **Anyone with an absence that isn't rejected
  counts as away**, approved or still waiting (so two requests that together leave nobody in are both asked), sickness
  included, and a half day counts as a whole one. Working days are Monday to Friday; bank holidays aren't left out,
  which only makes this stricter. **Days in a `no_cover_needed` range aren't checked** (Christmas, when it doesn't
  matter if no one is in), though the cover is still shown;
- it's no more than `max_working_days` working days;
- it's at least `notice_days`' notice (calendar days from today to its first day), **or** `short_notice_ok_days`
  working days or fewer;
- it doesn't overlap a `protected` range;
- its cover can be checked: it doesn't start before today or run past the look-ahead window.

**Each run, before the calendar:** every waiting request is decided. With `act = true`, those the rules approve are
approved, through the write door, up to `max_per_run`: the absence's approval template is read
(`/hrm/absences/{id}/approved/resourcetemplate`), its id filled in, and it's posted back to the template's own link.
Then that person's listing is read again, and **only an absence People First now shows as Approved counts as
approved**. It gets its calendar entry in the same run.

- **An approval is never sent twice.** If the answer is lost (a timeout, a dropped connection, a 5xx), it's recorded
  as unconfirmed and the next run reads it back: approved, it's done; still waiting, it's raised with you ("the
  approval may not have gone through"), and never posted again.
- **A request is raised with you once**, and again only if its dates change. Once raised, it's yours: the rules don't
  approve it later.
- **A failure that certainly didn't happen** (People First refused it, or couldn't be reached) is raised with you too.
- **Preview (`act = false`)** reports what it would approve, once each, and raises the rest; it approves nothing.

`calendar-team-leave-sync approvals` shows what the rules make of each waiting request, its id and who's in each day, and writes
nothing.

**`calendar-team-leave-sync approve ID --yes` approves one yourself**, whatever the rules say (any type), through the
write door, and reads it back. **Once People First shows it approved, it starts the sync task** (1.16.0), so it's in
your calendar in a minute or so rather than at the next scheduled sync. **Without `--yes` it only shows what it would
do**, and writes nothing, whatever `--writes` says: no approval, no state, no log line. Either way it refuses an
absence that isn't waiting for approval in your team, with the same message.

```
Would approve: Robin Example annual leave 08/12  [B1]
  Person:   Robin Example
  Dates:    Tue 08/12, 1 working day
  Type:     Holiday
  Rules:    they wouldn't approve it, so approving it overrides them:
      - it leaves nobody in on 08/12
      Tue 08/12 in: nobody
  People First records the approval as yours, and Robin Example sees it.
Nothing approved. Run again with --yes to approve it.
```

- **Rules** is what `[approvals]` would make of it, and why ("they'd approve it too", or every reason they wouldn't,
  and who's in each working day), so it's plain when approving overrides them. With no `[approvals]` section, there's
  nothing to compare with. The type is shown here, on screen only, because you're deciding on it; it's never logged
  or stored.
- **An approval sent earlier and never confirmed** (its answer was lost) is flagged: People First still shows the
  request waiting, so check it there first. `--yes` is then your call; nothing sends it again on its own.
- `--yes` goes through `--writes` as every write does: `--writes journal` records the approval and sends nothing,
  `--writes refuse` refuses it. The unattended approvals in `sync` (`act = true`) don't need `--yes`: they're put in
  the calendar by the same run.

**After `--yes`, the sync (1.16.0).** It starts the **task** `autostart on` registered, never a sync of its own, so the
run has everything a scheduled one has: the run lock, the 20-minute limit, one at a time, and the watchdog seeing a
normal run. It does so only once People First shows the request approved (not for one sent but unconfirmed, refused,
journalled or previewed), and after letting go of the run lock it held while approving, so the sync reads People
First after the approval. The last line says which:

| When | The line ends |
|---|---|
| The task started | `Syncing now: it'll be in your calendar in a minute or so.` |
| A sync was already running | It waits for it to finish (looking every 3 s, up to a minute), then starts the task: `A sync was already running, so another has started now it's finished: ...`. Task Scheduler drops a start while the task runs, and that sync may have read People First before the approval, so it isn't relied on; if it started after, the second run finds nothing to do |
| Still running after a minute | `A sync is running now and may have read People First before the approval: that sync or the next puts it in your calendar.` |
| No task (`autostart` off) | `It goes into your calendar at the next sync (there's no scheduled sync to start: ...)` |
| `RIGHT_HAND_TASKS=off` | `... (tasks are off here: RIGHT_HAND_TASKS=off).` The task isn't even looked at |
| Outside `[schedule]`'s hours or days | `... (the scheduled sync doesn't run at this time).` Its run would do nothing |
| The task syncs other settings | `... (the scheduled sync is for other settings).` A copy run on test settings never starts the installed task |
| Turned off in Task Scheduler, or the start refused | `... (the scheduled sync is turned off in Task Scheduler)` or `(... couldn't be started: <why>)` |

Whichever it is, the approval stands and the exit is 0; the log gets one line (`approve: sync task started`, or
`approve: sync not started (<why>)`).

**Before turning `act` on, clear it with HR**: People First records the approval as yours.

## How much leave is left: `leave-left`

**`calendar-team-leave-sync leave-left`** shows, for each report (in People First's team order), how much annual
leave they have left to book this leave year. It **reads only** (every call a GET, through the same read-only fence as
`approvals`), and it never runs on its own: it's for you, at a console, or for a script with `--json`.

```
calendar-team-leave-sync leave-left              this leave year, as of today
calendar-team-leave-sync leave-left --year 2027  the leave year People First has on 1 January 2027
calendar-team-leave-sync leave-left --json       the same as JSON, for other tools
```

```
Leave left to book, 1 Jan 2026 to 31 Dec 2026 (as of Thu 12 Nov)

  Name          Allowance  Taken  Booked  Waiting  Left to book  2027 booked  Notes
  Alex Example         33      9       9        1            15            3  more than 5 left to book
  Sam Example          33     11       2        0            21            0  more than 5 left to book; part year; doesn't reconcile (below)

  Sam Example: doesn't reconcile: allowance less taken and booked is 20, People First says 21 left.

Leave year 1 Jan 2026 to 31 Dec 2026; figures from People First.
Left to book is People First's own balance. Taken (to today) and booked (still to come) are approved Holiday days, bank holidays included as used (GOV.UK's list); waiting for approval isn't in the balance.
From 1 Oct, more than 5 days left to book (less any waiting) is flagged: 2 people.
```

| Column | What it is |
|---|---|
| **Allowance** | People First's allowance for the year, in days: whatever it adds up (base, length of service, bank holidays, any adjustments), as one figure |
| **Taken** | Approved leave of the allowance's type (`type`, default "Holiday") on working days up to and including today, **plus the year's bank holidays so far** |
| **Booked** | Approved leave still to come this leave year, **plus the bank holidays still to come** |
| **Waiting** | Leave waiting for approval in the year: shown, but in neither taken, booked nor the balance |
| **Left to book** | **People First's own remaining balance**, as it gives it |
| **_next year_ booked** | Approved leave already in the next leave year (only when the year shown is the current one) |
| **Notes** | "part year" or "allowance overridden" when People First says so; the flag; "doesn't reconcile" |

- **Bank holidays count as used.** People First adds the year's bank holidays to the allowance and counts each one as
  taken on the day, so taken and booked include them. The dates are GOV.UK's list for `region`; for a year it doesn't
  list, or if it can't be read, England and Wales's are worked out by rule (the footer says which).
- **Working days** are Monday to Friday, not bank holidays; a half day (People First's AM or PM) is half a day. Leave
  across the year end counts in each year for its own days.
- **The check:** if People First's balance isn't the allowance less taken and booked, within half a day, its figure is
  still shown, with a one-line "doesn't reconcile" note (and whether counting the waiting days would explain it). The
  command carries on.
- **The flag:** from `flag_from` in the leave year, anyone with more than `flag_days` left to book, less anything
  waiting for approval, is flagged.
- Exit 0; 2 if anyone couldn't be read (the others are still shown, and the reason is on their line), a sign-in is
  needed, or the arguments are wrong.

```toml
[leave_left]                 # optional: these are the defaults
flag_from = "10-01"          # from 1 October in the leave year...
flag_days = 5                # ...flag more than this many days left to book
type = "Holiday"             # the People First absence type the allowance is for: the only one counted or shown
region = "england-and-wales" # GOV.UK's bank holidays (or scotland, northern-ireland)
```

**Privacy, as for the rest of the tool:** the figures are held in memory and printed to the console, and that's all:
**never logged, stored in the state file, written to disk or notified**. The log gets one line of counts (how many
people, how many reconciled, how many flagged, how many couldn't be read). Only the allowance's type is read from the
listing (approved or waiting, as dates and half days); other types, states and reasons are dropped unread.

**What it reads (GET only):**

| Endpoint | For |
|---|---|
| `/hrm/people/{you}/team` | your reports, as a sync reads them |
| `/hrm/people/{id}/occupancies` | the occupancy (job) covering the day asked about: `occupancyId` |
| `/hrm/occupancies/{occ}/absenceallowancesummary/effdate/{date}` | the leave year's `startDate` and `endDate`, `allowance`, `remainingBalance` (days), `overridden` |
| `/hrm/occupancies/{occ}/absenceallowancedetails/effdate/{date}` | `isPartYear` only: the rest (adjustments included) is dropped as it's read |
| `/hrm/people/{id}/events?viewStartDate&viewEndDate&annotate=t` | the leave year's absences (and the next year's), as a sync reads them |
| `https://www.gov.uk/bank-holidays.json` | the bank holidays (not People First) |

It never reads the person-level `/hrm/people/{id}/absenceallowance*` endpoints (they leave out length of service and
carry-over), `/hrm/absences/{id}` (it carries the reason), or the allowance adjustments (they show bought leave).

## Delegating your approvals while you're away: `delegate` and `[delegation]` (1.18.0)

People First lets you **"delegate your manager rights to a colleague whilst you're away"**: one person who can create
and approve absence, time and claims requests on your behalf. It's your own setting, so no administrator is involved.
**There's no start date** (it starts when it's saved) and **one delegate covers everything** (leave, time and claims).
Only an end date can be set.

| Command | What it does |
|---|---|
| `delegate status [--json]` | Whether it's on, to whom, until when, and whether calendar-team-leave-sync set it. Reads only |
| `delegate search NAME [--json]` | Who People First's delegate search offers for a name (only these can be chosen). Reads only |
| `delegate propose [--from DATE] [--json]` | Your next leave of at least `[leave] min_working_days` in the next 90 days (or the one holding `DATE`), who of `[delegation]`'s candidates is in for how much of it, who to delegate to and until when, what's already waiting for your approval, and the command that sets it. Reads only |
| `delegate set NAME --until DATE` | A preview: who, until when, and what's on now. Changes nothing |
| `delegate set NAME --until DATE --yes` | Delegates to `NAME` (exactly one person in People First's search: a full name as People First shows it, known-as or formal) until `DATE`. **Never one of your team** (to `depth`): a delegate approves, and sees, their colleagues' leave, so it's refused (and a candidate who is one is never proposed) |
| `delegate clear [--yes]` | Switches it off (a preview without `--yes`) |
| `delegate approved --since DATE [--json]` | What a delegate changed in your team's leave since `DATE` (each absence's history marks a delegate's changes with `isDelegate`). Reads only |

**`set` and `clear` with `--yes`**, under the run lock:

1. **Read the setting** with its version (ETag).
2. **Never replace or clear a delegation it didn't set** (one you set in People First, or one set before the state file
   knew about it): it says so and exits 2, unless you add `--replace`.
3. **The pause gate** (by hand): a soft pause goes with a line saying so; a hard pause, or a pause file that won't
   read, refuses it (exit 2, nothing sent).
4. **Record it, then write it once**: `PUT /hrm/people/{you}/delegationsettings?annotate=t` with `If-Match`, the body
   `{"delegationSetting": {"isDelegationEnabled": true, "absenceDelegatePersonId": "...", "endDate": "2027-01-04"}}`
   (switching off sends `false` and the person and date empty). That's how People First's web app saves the form, read
   from its code; it hasn't been sent to People First by this tool yet (see "Not yet tried" below).
5. **Read it back.** People First showing it is the only "done". **A write that can't be confirmed (a 5xx, a timeout,
   or not shown on reading back) is recorded as unconfirmed, raised as a `delegation-unconfirmed` item, and never sent
   again**; the next sync reads it back and confirms it if it went through. A refusal (4xx; 412 if the setting changed
   since it was read) changes nothing and records nothing.

`--writes journal` records the PUT (`PUT people-first:/hrm/people/.../delegationsettings?annotate=t {...}`) and sends
and records nothing. Each change sent is a journal line (`delegate`, `undelegate`), restricted, as approvals are.

**People First's PUT**: PeopleFirstClient writes only with a POST, so `set` and `clear` open People First with an
HttpClient of their own (`DelegationHttp`) that sends a POST carrying a marker header as a PUT, and takes the marker
off. Everything else the library does is unchanged (the headers, one try, what each failure means); a People First
opened any other way refuses the PUT. A `PutAsync` in the library would replace this.

### Approvals by rule stand down while it's on

**While delegation is on in People First, whoever set it, `[approvals]` approves nothing**, so two approvers never act
on one request: every waiting request is listed as `delegated` in the report ("left to your delegate"), and nothing is
approved, recorded, raised or notified. The first sync after it's off decides them as usual. With `act = true` a sync
reads the setting each run (one GET); if it can't be read, approvals carry on unless the delegation
calendar-team-leave-sync set may still be on, when they stand down too. `approve ID --yes` by hand still works.

### `[delegation]`: the proposal and the check on return

With no section, or every key at its default, nothing happens by itself.

```toml
[delegation]
propose = false          # true: a sync raises a delegation-proposed item, once per leave period
propose_days = 14        # ... when the last working day before the leave is this many days away or fewer (1 to 90)
return_check = false     # true: the check on your return (below)
# Who may be proposed, in order of preference: whoever is in for most of your leave is recommended, a tie going to the
# one listed first. name: as People First's delegate search finds them; email: their free/busy says if they're in.
candidates = [
  { name = "Sam Example", email = "sam.example@example.com" },
]
# Proposed last (your manager, say): recommended only when no candidate is in for more than half of the leave.
fallback = [ { name = "Pat Example", email = "pat.example@example.com" } ]

[leave]                  # what counts as your own leave: the shared rules (CalendarDays), as out-of-office and
min_working_days = 5     # meeting-preps use them; a base's [leave] fills in when this section is here (even empty)
```

**The proposal** (`propose = true`, and `delegate propose` by hand):

- **Your leave** is read from your calendar by the shared `[leave]` rules: your own entries (no one invited) whose
  subject matches `subjects` (or that carry a `categories` category) covering `min_hours` of a day; a half day counts
  0.5; weekends and bank holidays join a run but aren't days needing cover. A run of at least `min_working_days`
  weekdays is a leave period, as meeting-preps' before-you-go pack finds it. The team's entries this tool writes are
  never yours.
- **Who's in**: each candidate's free/busy (Graph `getSchedule`, the one POST the calendar's read-only fence lets
  through: out of office covering `min_hours` of the day, half for half that, or a private entry over the whole day),
  and their leave in People First where it lets you see it (it shows only your own reporting line; for anyone else the
  listing is refused, which is fine). Only status, privacy and times are read, never subjects.
- **Someone People First's delegate search can't find is listed, with why, and never recommended.** An unreadable
  calendar is said and ranked after those that are known.
- **Until** is the day you're back: People First ends it then whether its end date is inclusive or not, and the check on
  your return switches it off if it's still on.
- The item (`delegation-proposed`) has `start`, `end`, `until`, `delegate`, `cover` (each person's days in),
  `waiting` (requests already waiting for you: approve them before you go, or they're the delegate's) and `command`
  (`delegate set "..." --until ... --yes`, for you to run on your last day in). Raised once per leave period, never on
  a dry run, and not while delegation is already on.

**The check on return** (`return_check = true`), each sync on or after the end date of a delegation
calendar-team-leave-sync set:

- **Still on to the same person: switched off** (an automatic write: held while paused, and the first sync after the
  pause does it; on a dry run, reported as `would_clear`). Unconfirmed: `delegation-unconfirmed`. Refused:
  `delegation-not-off` ("switch it off in People First"), once a day.
- **On to someone else** (you changed it in People First): left alone, and raised as `delegation-not-off`.
- **Then, once**, `delegation-approved`: what the delegate changed in your team's leave since it was set (`changes`:
  "Sam Example approved Alex Example annual leave 20/11 (05/11)"), if anything. Only the types in `[types]` and
  `[approvals]`, by name and dates.

**Not yet tried with People First** (the first supervised use settles them): the PUT itself (verb, body and date
format, as read from the web app); whether the end date is inclusive; whether requests already waiting move to the
delegate; whether you still get them too; whether the delegate is told; and how much of an absence the delegate sees.

## People First's daily email: `digest`

People First emails a daily "Today's notifications" digest, and once calendar-team-leave-sync reads leave requests itself, a digest
of nothing but leave requests tells you nothing new. **`calendar-team-leave-sync digest`** checks one: give it the email as JSON on
standard input (`body` as text), as a [mail-triage](https://github.com/gareth-jones-zen/mail-triage) handler does,
and it answers with an exit code:

- **0:** every notification is a leave request calendar-team-leave-sync has seen, by person and dates, or someone liking a post
  ("… liked: \"Happy Anniversary\"", People First's social notices: noise, but counted so the total adds up), so the
  email can go;
- **75:** one isn't seen yet (try again later: the next sync may read it);
- **1:** anything else (an HR action, your own leave, a cancellation, a count that doesn't add up), so it's raised.

**What a sync has seen** is kept in the state file as `seen`: each waiting request and each approved absence it read,
for 30 days after it last read it. **Only a fingerprint of who and when is kept** (a SHA-256 of the name and the dates,
cut to 16 characters), as the state file never holds names or dates; `digest` makes the same fingerprint from the
email, trying People First's formal name and its `[names]` override. A fingerprint isn't encryption: someone with the
file who guesses a name and dates could confirm them, but nothing in it can be read as it stands.

```toml
[[handler]]                       # in mail-triage's settings
name = 'people-first-digest'
command = ['C:\Users\you\AppData\Local\Programs\calendar-team-leave-sync\calendar-team-leave-sync.exe', '--config', 'calendar-team-leave-sync.toml', 'digest']
then = 'delete'
max_attempts = 8                  # a sync every 15 minutes: two hours to catch up, then it's raised
```

## Running it: `autostart`

`calendar-team-leave-sync autostart on` creates a Windows Task Scheduler task, **"calendar-team-leave-sync sync"**, that runs
`sync --hook --scheduled` as you, with no window and no admin rights, when `[schedule]` says. One run at a time
per settings file. `autostart status` and `calendar-team-leave-sync status` say how it's going.

The task lives in Task Scheduler's `\right-hand\<your username>\` folder (1.15.0; one registered earlier keeps
working in the root until the next `autostart on` moves it), and `autostart on` or `off` changes only a task that
runs this copy's exe, so a test copy can't replace or remove the installed one's. With `RIGHT_HAND_TASKS=off` set,
`autostart` changes nothing (for test machines). A change Task Scheduler refuses, or another copy's task, is one line
and exit 1 (1.15.1; exit 2 before), with "Run `autostart on` again in a minute." where trying again may help.

### `[schedule]`

When it runs is background-tools-lib's shared `[schedule]` table (the library's README, "[schedule]: the shared
scheduling settings", has every key and rule). This tool's defaults, used for any key you leave out:

```toml
[schedule]
every_minutes = 15        # the task's interval, and at logon
hours = "07:00-19:00"     # a scheduled run outside these hours does nothing
days = "Mon-Fri"          # ...nor on other days
# at_logon = true, after_unlock_minutes = 0, end_date: as the library describes
```

`autostart on` records the schedule in the task; **after changing `[schedule]`, run `autostart on` again**:
`autostart status` says when the task no longer matches. `every_minutes`, `hours` and `weekdays` at the top level
are the old form: still read (each run logs a line asking to move them), but not together with `[schedule]`.

**It notifies only problems, once each:** a sign-in needed (Microsoft or People First), People First or
Graph failing three runs in a row, or a safety stop. The next success clears it. A calendar entry Graph didn't
confirm (see [Writes, and dry runs](#writes-and-dry-runs)) counts as a failure, logged as `sync failed
(unconfirmed)`, and is notified on the third in a row as "couldn't confirm a calendar entry ... it may have gone".

**Quieter just after a wake (1.15.0).** A scheduled run that fails in the first minutes after the laptop wakes or
you log on, for a reason that passes by itself (People First's or Microsoft's sign-in not ready, the network, Edge
not ready, a file held open, or, from 1.15.2, Graph throttling: a 429, or a 503 with a `Retry-After`, as every tool
runs at once on a wake), isn't counted or notified: the log says `settle: held, not notified: ...`, and the run
tries again after 15 seconds, then every 30 seconds. Only a failure still there once the window has passed is
notified, with "(also failing since 08:44, just after waking)". The window is **`settle_minutes`** (top level,
usually in the base file; a whole number from 0 to 60, **default 5**, 0 turns it off). People First's sign-in gets 45
seconds per try inside the window instead of 3 minutes, and Graph's own tries wait at most a minute for a
`Retry-After` (1.15.2). A held line in the log is the retry working, not a fault. From 1.15.3 that throttling is
mostly avoided: at most three Outlook requests are in flight at once across all the tools (background-tools-lib's
cap; Exchange allows about four per app per mailbox), so the calendar reads and writes each wait for a slot, held for
the call alone; a wait over 5 seconds is logged, and after 2 minutes the call goes ahead anyway.

## After-run hook

`after_run = ["powershell", "-File", "hook.ps1"]` (any command) runs after a run that changed the calendar, or had
something new about approvals, from the settings file's folder, with a JSON report on stdin:

```json
{"config": "...", "dry_run": false, "summary": "1 added, 0 changed, 0 removed, 5 unchanged",
 "added": [{"name": "Alex Example", "title": "Alex Example annual leave", "start": "2026-12-24",
            "end": "2026-12-31", "text": "Alex Example annual leave 24/12 to 31/12"}],
 "changed": [{"...": "...", "was": "Alex Example annual leave 23/12 to 31/12"}],
 "adopted": [], "removed": [{"title": "...", "start": "...", "end": "...", "text": "..."}]}
```

With `[approvals]`, the report also has `approvals`:

```json
"approvals": {"act": true, "summary": "1 approved, 1 with you (1 new)",
  "approved": [{"id": "...", "name": "Alex Example", "start": "2026-12-01", "end": "2026-12-02",
                "text": "Alex Example annual leave 01/12 to 02/12", "working_days": 2, "new": true,
                "reasons": [], "cover": [{"date": "2026-12-01", "in": ["Sam Example"]}]}],
  "would_approve": [], "deferred": [],
  "asked": [{"...": "...", "new": true, "reasons": ["it leaves nobody in on 02/12"]}],
  "unknown": []}
```

`new` is false for anything already reported (a request still with you, a preview already listed); `deferred` is
over `max_per_run` and approved by the next run; `unknown` was sent and isn't confirmed yet. An approval confirmed late
is in `approved` with `"confirmed_late": true`. Journal mode marks what it would have sent `"journal": true`.

## Review queue: `[review]`

With a `[review]` section, the same runs (`sync --hook`, not a dry run, the calendar changed or something new about
approvals) also put what happened in a **review queue**: one JSON file that whatever starts your day (a script, an
assistant's session) reads, shows you and clears. It's
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s `ReviewQueue`, so other tools can
share the file.

```toml
[review]
file = "%LOCALAPPDATA%/my-tools/review.json"   # the queue file
source = "calendar-team-leave-sync"                          # the name its items go under
# lock = "my-tools-review"                     # optional: the writers' lock (default: the folder and file name)
```

**One item per change**, each with `start` and `end`:

| Type | Title |
|---|---|
| `added` | `Alex Example annual leave 24/12 to 31/12 added` |
| `changed` | `... changed (was Alex Example annual leave 23/12 to 31/12)` |
| `adopted` | `... taken over from the hand-made entry` |
| `removed` | `... removed (no longer approved in People First)` |

**And with `[approvals]`, one per approval reported for the first time** (`new`), also with `absence` (its People
First id) and `cover` (who's in each working day, as `2026-12-01: Sam Example; 2026-12-02: nobody`):

| Type | Title |
|---|---|
| `approval` | `Alex Example annual leave 01/12 to 02/12: approved by rule` |
| `approval-preview` | `...: would be approved (preview)` |
| `approval-needed` | `...: needs your decision (it leaves nobody in on 02/12)` |
| `approval-unconfirmed` | `...: approval sent, not confirmed yet` |

**And for delegation** (1.18.0; see "Delegating your approvals"):

| Type | Title |
|---|---|
| `delegation-proposed` | `Leave 23/11 to 27/11: delegate your approvals to Sam Example until 30/11?` |
| `delegation-unconfirmed` | `Delegating your approvals to Sam Example until 30/11 wasn't confirmed; check People First (it isn't sent again)` |
| `delegation-not-off` | `Delegation to Sam Example is still on after 30/11: switching it off failed (...)`, or one set outside the tool |
| `delegation-approved` | `While you were away your delegate made 2 changes to your team's leave` |

- **The same item twice is kept once**, so a change reported again doesn't queue it again.
- **The items name people and dates**, so keep the queue file out of any repo. The log only counts them.
- Writes take a lock between processes and replace the file atomically. If the queue can't be written, the log says
  why and the run carries on; a journal run (`--writes journal`) writes none.
- `[review]` and `after_run` are independent: use either, or both.

## Sharing settings with other tools: `base`

Several tools built on the shared library can keep their common settings in one file, named at the top of each
tool's settings: `base = "base-config.toml"` (relative to the settings file). Then:

- **the base's `[paths]` are variables** for this tool's paths (`log_file = "%EA_LOCAL%/calendar-team-leave-sync.log"`,
  `edge_profile = "%EDGE_PEOPLE_FIRST%"`), looked up before the environment;
- **its other settings that this tool knows and doesn't set itself are used**: typically `login_hint`, `tenant`,
  `msal_cache` and `time_zone` (the calendar entries' time zone when `[event]` doesn't set its own);
- **a table such as `[review]` applies only if this file has that section too** (even empty); its keys fill in
  the section, this file's own winning.

A missing or unreadable base is a settings error. The loader is background-tools-lib's `PyCompat.BaseSettings`.

## The shared activity journal (1.14.0)

With **`journal_file`** set (top level, or in the base file so every tool shares it: by convention
`journal_file = "%EA_LOCAL%/journal.jsonl"`), each calendar entry it writes and each approval it sends is also **one
JSON line in a journal shared by the tools**, written through background-tools-lib's
[ActivityJournal](https://github.com/gareth-jones-zen/background-tools-lib#activityjournal), for a "while you were
away" view. Without it, nothing is written (the default).

```json
{"id":"0b5e7c3d91a2","when":"2026-11-12T10:00:04.731+00:00","tool":"calendar-team-leave-sync","what":"add","by":"auto","subject":"Jordan Lee annual leave 24/12 to 31/12","rule":"sync","why":"approved leave in People First","item":"AAMkAD...","sensitivity":"restricted"}
```

| `what` | When | `by`, `rule` | `why` |
|---|---|---|---|
| `add` | a sync created an entry | `auto`, `sync` | `approved leave in People First` |
| `update` | a sync rewrote one | `auto`, `sync` | `changed in People First, or edited by hand (was: ...)` |
| `adopt` | `sync --adopt` took over one of yours | `hand`, `sync` | `your own entry taken over (...)` |
| `remove` | a sync deleted one | `auto`, `sync` | `no longer approved leave in People First`, or `a second entry for one absence` |
| `approve` | `[approvals]` with `act = true` approved a request; `approve ID --yes` | `auto`, `[approvals]`; `hand`, `by hand` | the rules held (or by hand), and People First shows it approved |

- **Only what a live door sent**: never a dry run, `--writes journal` or `refuse`, an approval preview (`act = false`,
  `approve` without `--yes`), or an approval that failed (nothing was sent). A create or an approval whose answer was
  lost has `"outcome": "unconfirmed"`; as always, the next run reads it back and never sends it again.
- **Every line is `"sensitivity": "restricted"`**: each names a person's leave, so a screen shown to others hides the
  whole line. The journal is the one place this tool writes names and dates outside your calendar (the log and the
  state file stay names-free); the leave's type is never written, only the title your `[types]` give it.
- `subject` is the entry's title and dates; `item` is the event id (the People First absence id for an approval).
- **No undo**: the next sync puts the calendar back as People First says, and an approval can't be taken back from
  here.
- **Writing it never fails the run**: a problem is logged (`journal: couldn't write to ...`, no names) and the run
  carries on.

## Settings

Everything else is optional:

```toml
base = "base-config.toml"   # optional: settings shared with other tools
login_hint = "you@example.com"
tenant = "organizations"          # or your tenant id
msal_cache = "..."                # share another tool's Microsoft sign-in
journal_file = "..."              # the shared activity journal (1.14.0; usually from the base file)
pause_file = "..."                # right-hand's pause file, read before every live write (usually from the base file); none: never paused
settle_minutes = 5                # quiet retries for this long after a wake or logon (1.15.0; 0 to 60, 0 off; usually from the base file)
after_run = ["powershell", "-File", "hook.ps1"]
days_ahead = 365                  # how far ahead to copy leave; if unset, long_range_months_ahead (calendar months,
                                  # usually from the base file, shared with other tools), else 365 days
max_deletes = 5

[schedule]                        # when it runs: see "Running it: autostart"
every_minutes = 15
hours = "07:00-19:00"
days = "Mon-Fri"

[people_first]
url = "https://yourorg.people-first.com"
edge_profile = "..."              # share another tool's People First sign-in: the profile's lock makes them take turns
depth = 1                         # 2 includes your reports' reports
states = ["Approved"]             # add "AwaitingApproval" for pending requests

[types]                           # People First absence type -> title
"Holiday" = "{name} annual leave"

[titles]
am = "{title} (AM)"
pm = "{title} (PM)"
from_pm = "{title} (from PM)"
to_am = "{title} (to AM)"

[event]
categories = ["Planned"]
reminder = false                  # or minutes before
sensitivity = "normal"            # or private
show_as = "free"
time_zone = "Europe/London"       # default: the top-level time_zone (from a base), else Europe/London

[names]
"Robert Example" = "Bob Example"

[approvals]                       # see "Leave approvals"; no section: off
act = false

[delegation]                      # see "Delegating your approvals"; no section: nothing by itself
propose = false
return_check = false

[leave]                           # your own leave, the shared rules; with this section a base's [leave] fills in
min_working_days = 5

[leave_left]                      # see "How much leave is left"; these are the defaults
flag_from = "10-01"
flag_days = 5
type = "Holiday"
region = "england-and-wales"

[review]                          # see "Review queue"; no section: off
file = "%LOCALAPPDATA%/my-tools/review.json"
source = "calendar-team-leave-sync"
```

**Microsoft permissions:** `Calendars.ReadWrite` (delegated; it also covers colleagues' free/busy for a delegation proposal), signed in as Microsoft's own Graph
Command Line Tools app unless you set your own.

## Before sharing it

It reads People First with a token taken from the web app, in a hidden Edge window that closes as soon as it has it. That's fine for
your own use; **clear it with your HR system's owners and information security before others use it.**
A central alternative is People First's webhooks, set up by its administrator, feeding a small service
that writes to managers' calendars.

## Pause

**Before every live write it asks the pause gate** (background-tools-lib's
[WriteDoor](https://github.com/gareth-jones-zen/background-tools-lib#writedoor-v01-11-dec-2026)), so `right-hand pause`
stops it without touching the scheduled task. It reads `pause_file` (top level, usually from the base file: by
convention `pause_file = "%EA_LOCAL%/pause.json"`) afresh before each calendar entry and each approval. Without
`pause_file` it's never paused. Journal and refuse (`--writes`), and dry runs, send nothing, so they're never asked.

| Write | Who | Soft pause (`all` or `calendar-team-leave-sync`) | Hard pause, or a pause file that won't read |
|---|---|---|---|
| A calendar entry added, changed, adopted or removed by `sync` (the task, or the same rules by hand) | `auto` | Held: not written | Held |
| An approval by the rules in `sync` (`act = true`) | `auto` | Held: the request is left with you | Held: the same |
| `approve ID --yes` | `hand` | Goes, with one line saying so | Refused, exit 2, nothing sent |
| `delegate set ... --yes`, `delegate clear --yes` | `hand` | Goes, with one line saying so | Refused, exit 2, nothing sent |
| The check on return switching off a delegation it set (`return_check`) | `auto` | Held: the first sync after the pause does it | Held |

- **Calendar entries are re-derived.** Each held entry is logged (`leave entry: held, nothing sent (paused (all) since
  ...; by auto)`) and taken out of the run's report, so the console, the after-run hook and `[review]` see only what
  was written; the summary ends `paused: would add 2, remove 1, nothing written`. The first sync after the pause writes
  what's true then. No review item for them: nothing is lost.
- **An approval held is raised, never replayed.** The request becomes a "needs you" item (`approval-needed`, and the
  usual notification) with the reason "it came in while approvals by rule were paused (...), so it's yours to decide,
  even after the pause", and is recorded as with you, so the rules never approve it, then or later. The door also
  keeps one `pause/held` item in `[review]`'s queue counting them ("calendar-team-leave-sync: 2 leave approvals held
  while paused"). A request first read after the pause has ended is judged by the rules as usual: what "arrived
  while paused" means here is "read by a sync while paused", as People First's listing gives no time it was made.
- **`approve ID` without `--yes`** says what the pause means for `--yes`. After an approval by hand while syncs are
  paused, the sync task isn't started: "It goes into your calendar at the next sync (calendar writes are paused: the
  first sync after the pause puts it in)".
- **No outbound guard**: an approval and the delegation setting carry no text (People First takes no reason), and the
  calendar entries are your own.
- **`calendar-team-leave-sync capabilities`** prints `pause`, one capability a line, for right-hand's `pause status`.

## Writes, and dry runs

**Every calendar write, and every People First approval, goes through one door** (`--writes live|journal|refuse`,
default live; `--journal FILE`).
A dry run always refuses, so a bug that tried to write would fail loudly rather than write. **Journal mode records
what a real sync would send, and sends nothing**, which is the way to watch it for a while before trusting it.
**A new entry is never sent twice:** a create (POST) is resent only after a 429 or when it never connected. If Graph
might have made it (a 5xx, a timeout, a dropped connection), it isn't resent: the run stops there as unconfirmed, and
the next run reads the calendar back, where an entry that was made is found by its absence id (and a second entry
for one absence would be tidied). Rewrites (PATCH) and removals (DELETE) do retry a 5xx or a dropped connection: a
rewrite touches only your own entry, which has no attendees, so a second try notifies nobody, and a removal that
finds the entry already gone counts as done. Nor is an approval ever sent twice. In journal mode an approval is
recorded as `POST people-first:/hrm/absences/approved?...`, and nothing about approvals is recorded or notified.
Nor is a change to the delegation setting (1.18.0): one PUT, read back, and an unconfirmed one is raised, never resent.

## Building

It's .NET 11, published as Native AOT. It needs [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)
checked out beside this repository (or set the `BackgroundToolsLib` property to a checkout elsewhere), then:

```
dotnet test -c Release
dotnet publish src/TeamLeave.Console -c Release -r win-x64 -o out
dotnet publish src/TeamLeave.Background -c Release -r win-x64 -o out
```

A tag `v*` builds and publishes a release.
