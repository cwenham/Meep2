# Interval on a calendar

Questions Q733–Q746, written 19 December 2026, on the branch `interval-calendar`, and built to your answers on 21 December 2026 (see "After your answers"). New questions Q788–Q790 are at the end, answered and built on 21 December 2026 too. They were first numbered Q747–Q749, which other work had taken meanwhile, and were renumbered when merged.

## The problem

`Interval` only knows a period: `Interval 1m` ticks every minute from when it starts. "Things noticed along the way" in [ideas.md](ideas.md) says nearly every personal pipeline wants a time of day or a calendar rule instead, such as:

- `07:00 on weekdays`
- `every other Thursday at 10am beginning Jan 1st, 2027`
- `every 15m between 09:00 and 17:00 on weekdays`
- `at 09:00 on the last day of the month`

Idea 4's "now board" needs it too.

There's also a trap today. The lexer reads `07:00` as a `TimeSpan`, so `Interval 07:00` loads without a word and ticks every **seven hours**. Anyone who tries the obvious thing gets something quietly wrong.

## The idea

Interval's positional takes either a duration, as now, or a schedule written as a short phrase in quotes:

```
Interval "07:00 on weekdays"
    Fetch "http://blackberry.local/lights/on"

Interval "every other Thursday at 10am from 2027-01-01" payload="bins"
    WriteLine "Put the bins out"

Interval "every 15m between 09:00 and 17:00 on weekdays" zone="Europe/London"
    Fetch "https://status.example.com"
```

The phrase is read by a small, fixed grammar, not free natural language, so the same words always mean the same times and a word it can't read is an error that points at the word. It compiles to a rule much like an iCalendar `RRULE` (a frequency, a step, days, times, a start and an end), which is well understood and easy to test.

Because a phrase can be read in ways you didn't mean, the editor and `meep check` show the next few times it will tick, as the reading's proof:

```
Interval "07:00 on weekdays"      next: Mon 21 Dec 07:00, Tue 22 Dec 07:00, Wed 23 Dec 07:00 (Europe/London)
```

## The grammar, as I'd start it

Clauses can come in any order; each may appear once. Words are case-insensitive.

| Clause | Examples | Meaning |
|---|---|---|
| `every …` | `every day`, `every week`, `every other Thursday`, `every 2 weeks`, `every 3rd month`, `every 15m` | How often. A duration is elapsed time; a calendar unit is wall-clock. |
| `at …` | `at 07:00`, `at 7am`, `at 10:30pm`, `at noon`, `at 07:00 and 19:00` | Times of day. `at` can be left out before a time that starts the phrase. |
| `on …` | `on weekdays`, `on weekends`, `on Mon, Wed and Fri`, `on the 1st`, `on the 1st and 15th`, `on the last day`, `on the first Monday`, `on the last Friday` | Which days. Ordinals count within the month. |
| `in …` | `in December`, `in Jun, Jul and Aug` | Which months. |
| `between … and …` | `between 09:00 and 17:00` | A window for `every <duration>`. |
| `from …` | `from 2027-01-01`, `from Jan 1st, 2027`, `from 1 January 2027` | The first day it can tick. `beginning` and `starting` mean the same. |
| `until …` | `until 2027-06-30` | The last day it can tick; then it finishes, as `count=` does. |

Dates are ISO (`2027-01-01`) or written with the month's name. Numeric dates such as `01/02/2027` are an error, since they mean different days in different countries.

## Questions

**Q733.** How is a schedule written on the verb line?

- **A quoted phrase as the positional,** as above. The parser needs no change: the positional is text or a duration, and Interval tells them apart.
- **Unquoted words,** `Interval at 07:00 on weekdays`. Reads best, but the verb line's grammar (`Verb positional name=value … as Name @modifier`) would need a rest-of-line form for one verb, and `as`, `on` and `at` start to collide with keywords.
- **Parameters,** `Interval 1d at=07:00 on=weekdays`. Structured and easy to complete in the editor, but "every other Thursday from Jan 1st" splits awkwardly across four of them.

I'd use a quoted phrase. It keeps the parser as it is, and it reads as one thing, the way you'd say it.

**Answer:** Quoted phrase.

**Q734.** Should `Interval 07:00` stay a seven-hour period?

- **Make it an error on Interval** that says what it means today and offers `7h` or `"07:00"` in quotes. Only Interval changes; `00:00:05` still works elsewhere.
- **Make it mean "at 07:00 daily"** on Interval. Kind, but a clock-form duration would then mean something different on Interval than on every other verb.
- **Leave it, with a warning.**

I'd make it an error on Interval. It's pre-release, and a clock-form duration is almost always a mistake there.

**Answer:** Error on Interval.

**Q735.** Keep one verb, or make a new one?

`"07:00 on weekdays"` isn't really an interval. A new verb (`Schedule`, `At` or `Every`) would say so, but it would share everything else with Interval: `Tick`, `count=`, `payload=`, `missed=`, saved state. I'd keep it in Interval, as you asked, so there's one place to look for "tick on a timetable", and say in its documentation that the positional is a period *or* a schedule.

**Answer:** Keep it as `Interval`.

**Q736.** Does a schedule tick when it starts?

A duration Interval ticks straight away, then every period. A schedule could do the same, or wait for its first time. I'd wait: `"07:00 on weekdays"` loaded at 15:00 on a Sunday shouldn't turn the lights on. A restart still follows `missed=` (Q737).

**Answer:** Wait for the first described time.

**Q737.** What does `missed=` do for a schedule?

The same as now, counting the times due while it wasn't running rather than whole periods: `one` (the default) emits one tick at once for the times it missed, `skip` waits for the next, `all` emits every one, up to 1,000. I'd keep that, with one addition: a missed tick older than a `missed-within=` duration (unset by default) is skipped, so a pipeline stopped for a week doesn't turn the lights on at 15:00 on a Sunday when it comes back.

**Answer:** As recommended.

**Q738.** Which time zone?

- **The daemon's own zone,** unless `zone=` names one (`zone="Europe/London"`, `zone=UTC`). The same pipeline on Pis in two countries then ticks at 07:00 in each, which suits lights and reminders.
- **UTC unless told.** Predictable, but `07:00` would be wrong for most people most of the year.
- **A zone required** whenever the phrase has a time of day.

I'd use the daemon's zone, with `zone=` to fix one, and show the zone in the "next:" line so it's never a guess. A pipeline that moves to a standby daemon in another zone would then shift; `zone=` is the cure, and the hover could say so.

**Answer:** The daemon's zone, as recommended.

**Q739.** What happens around clock changes?

- A time that doesn't exist (02:30 on the morning the clocks go forward) ticks at the first time after it that does, 03:00.
- A time that happens twice (01:30 when the clocks go back) ticks once, the first time.
- `every 15m` and other durations are elapsed time, so they carry on every 15 minutes through a change; `every day at …` is wall-clock time.

That's what cron implementations such as Cronos do. I'd follow them.

**Answer:** Okay, follow the cron behaviour.

**Q740.** What does "every other Thursday from Jan 1st, 2027" count from?

1 January 2027 is a Friday. Two readings:

- **From the first Thursday on or after the start:** 7 Jan, 21 Jan, 4 Feb … This is what people mean.
- **As iCalendar does,** counting weeks from the week the start is in (Monday 28 Dec): that week's Thursday is before the start, so the first is 14 Jan, then 28 Jan …

I'd use the first: the first time on or after `from`, then every other one from there. Without `from`, "every other" counts from the first time after the pipeline was first loaded, saved in its state so a restart doesn't shift the fortnight.

**Answer:** The first.

**Q741.** What should a `Tick` from a schedule carry?

Today it has `Count` and `Payload`. I'd add `Due`, the time the tick was due (UTC, as all Meep times are), to every Tick, durations included. A tick emitted late by `missed=one`, or delayed by a busy daemon, then still says which slot it was for, and `Render` can write "Monday's 07:00".

**Answer:** Good catch. Yes, please add `Due`.

**Q742.** Should the grammar take `every <duration> between … and …`?

Business-hours polling (`every 15m between 09:00 and 17:00 on weekdays`) is common, and saves a `Where` on the time after an Interval that ticks all night. It adds one clause. I'd include it. Does the window include its end (a tick at 17:00)? I'd say yes, as people read "between 9 and 5".

**Answer:** Yes to both.

**Q743.** Should it also read cron lines?

`Interval "0 7 * * 1-5"` is familiar to anyone who has used cron, and a five-field line is easy to tell from a phrase. A library such as Cronos (MIT) would read it. The cost is a second way to say the same thing, and cron's own oddities (day-of-month *or* day-of-week). I'd leave cron out for now and add it if you find yourself wanting it. The same goes for iCalendar `RRULE:` text, which would let a pipeline follow a rule copied from a calendar.

**Answer:** No, leave both out. Maybe future.

**Q744.** Holidays and other exceptions?

"On weekdays except bank holidays" needs a list of dates. The library expansion's typed books (Q714–Q732) would be a natural home: `except=book("UK bank holidays")`, a book of dates. I'd leave `except` out of this round and note it as the first use for a book of dates once books are built.

**Answer:** Leave it out for now. It would need a book to be added for each country.

**Q745.** How should the reading be shown?

- The editor's hover on an Interval shows the next three times and the zone, and a phrase that can't be read underlines the word it stopped at, with the clauses it expected.
- `meep check` prints the same "next:" line for each schedule.
- The graph preview labels the Interval box with a short form, such as "07:00 Mon–Fri".

I'd do all three; the hover is the one that matters, since it's how you find out the phrase meant what you hoped.

**Answer:** Do all three.

**Q746.** Can a schedule be changed while it runs?

Interval is reconfigurable today, carrying on its count. I'd keep that: a new phrase or zone works out its next time afresh from now, carries on the count, and a new `from` resets "every other" to count from it.

**Answer:** Yes.

## Notes for building

- **Waiting long and sleeping laptops.** A schedule may wait days. A Mac that sleeps, or a Pi with no real-time clock that corrects itself after boot, makes one long `Task.Delay` wrong. I'd wait at most a minute at a time and work out the next time again from the clock each time, after `ClockReady` as now.
- **Where the code goes.** The grammar and the rule belong in a small `Schedule` class of their own (read, next time after a given instant, times between two instants), not inside Interval, so `@expires` with a time (idea 4) and `Expect`'s windows can use it later. It needs no Meeplang types, so it could live in the SDK.
- **Tests** can drive it with a fake `TimeProvider`, as Interval's do, across a spring-forward and a fall-back in two zones.

## After your answers

Built on 21 December 2026, on `interval-calendar`, as answered. What's where is in [codemap.md](../../codemap.md); how to use it is under Interval in [verbs.md](../../verbs.md).

**What was built**

- `Schedule`, `Timetable` and `Zone` in `src/Meep2.SDK/Scheduling`. The phrase's grammar is `ScheduleReader`, a small hand-written reader with its own words. Interval's positional is now a `Schedule`: a period, as before, or a phrase in quotes.
- `Interval 07:00` is refused (Q734), through a general rule rather than a special case for Interval. A parameter type that implements `IReadsDuration<T>` is told how a duration was written.
- A phrase that can't be read underlines the word it stopped at, with a "Did you mean …?" for a near miss (`wendesday`). That's also general: any parameter type's `Parse` can throw `TextFormatException` with a position.
- `Tick.Due` on every tick (Q741), `missed-within=` (Q737), `zone=` (Q738), and live changes (Q746).
- The hover, `meep check` and the drawing's short form (Q745), all from a new `IDescribedParameters` that any verb's parameters can implement.

**Things I decided while building**

- **`meep check` didn't exist.** I named it in Q745 without checking. It's new: `meep check <pipeline> …` loads each file as the editor does, prints its problems and its modules' notes, and exits with 1 if any file has errors.
- **A schedule counted in weeks, months or years that names no days** ticks on the day it starts counting from. So `every 2 weeks at 10:00` ticks on the same day of the week each time, and `every month` on the same day of the month. Without this, it would tick on every day of every other week. A month without that day (the 31st) is skipped, as iCalendar does.
- **A phrase with no time and no step ticks at midnight.** The hover's "Next:" line shows this, so it's never a surprise.
- **A step** (`every 15m`) counts from midnight, or from the start of its window, so its times are the same every day. A step of whole days becomes `every n days`. One longer than a day that isn't whole days is refused and points to the unquoted period, as is one shorter than a second.
- **Days in `on` add up:** `on Mondays and the 1st` ticks on every Monday and on the 1st. iCalendar would tick only on a Monday that's the 1st, which nobody means.
- **`zone=` is a type of its own,** so `zone=UTC` works unquoted, like `missed=all`. A zone with a slash needs quotes. macOS reports London as `GB-Eire`, so the notes give the zone's usual name, Europe/London, where the system can work it out.
- **`missed-within=` works for periods too.** `missed=all` still emits the first 1,000 of the ticks missed, now counting only those within `missed-within=`.
- **Changing between a period and a schedule while it runs** starts the Interval again; the saved count carries on.
- **A period's `Due`** is when its timer fired. That's the tick's time, to within a timer's accuracy.
- **The drawing** shows the short form in place of the phrase, and keeps the phrase in the box's hover.

**New questions**

**Q788.** Should a window cross midnight, as in `every 30m between 22:00 and 02:00`?

It's refused now, saying to use two Intervals. Allowing it means deciding which day such a window belongs to for `on weekdays`: Friday night's window running into Saturday counts as Friday's. I'd allow it on that rule if you have a use for night-time polling; otherwise leave it refused.

Asked whether cross-midnight windows bring ambiguities that would be hard to find and fix, I found three. All three are easy to solve in code, but the first is hard to notice, and the second turns a typo that's refused today into a valid schedule:

- **Which day the hours after midnight belong to.** If a window counts as part of the day it starts on, `every 30m between 22:00 and 02:00 on weekdays` doesn't tick from 00:00 to 02:00 on Monday, which belongs to Sunday's window, and does tick then on Saturday, the end of Friday's. Some people will expect the opposite, and either way the mistake shows once a week as ticks missing or extra. The hover's next three times wouldn't reveal it: a gap doesn't show in a list of times, and the edge of the week is usually days away.
- **Ends written the wrong way round.** `between 17:00 and 09:00` is refused today. Allowed, the typo would quietly become a 16-hour window through the night. The hover would show it, but only to someone who looks.
- **Clock changes fall inside these windows.** Clocks change at 01:00 or 02:00, so every rule from Q739 lands in an overnight window. The rules are set and can be tested, but a wrong reading would show only twice a year.

Explicit wording (`between 22:00 and 02:00 the next morning`) and a hover note on the week's edges would deal with the first two. Two Intervals avoid all three, and make the pipeline say which days the early hours belong to:

```
Interval "every 30m between 22:00 and 23:30 on Fridays"
Interval "every 30m between 00:00 and 02:00 on Saturdays"
```

**Answer:** Use two `Interval` lines, because that's clearer. Wording for one line just for this case would add more complexity than it's worth.

**As built:** a window that ends before it starts is still refused, and the message now writes out the two lines to use, with the step and times filled in, as in `every 30m between 22:00 and 23:30` and `every 30m between 00:00 and 02:00`, each with the days it's for. The reason comes first, so a window written the wrong way round is explained too. 

**Q789.** Should a week start on Monday everywhere?

"Every other week" counts weeks from Monday to Sunday, as ISO 8601 and the UK do. In the US weeks start on Sunday, which only matters for a phrase that names both a Sunday and other days, such as `every other week on Sun and Mon`. I'd keep Monday, and say so in verbs.md (it does now).

Asked whether it could be set under `defaults`, for US users who want Sunday: yes, as `key-limit` is. It changes less than it seems. Where a week starts matters only for a schedule counted in weeks of two or more that names days either side of the start. `every other Thursday`, `every 2 weeks at 10:00`, `on weekdays` and anything daily or monthly are the same either way. Each convention splits a different pair: starting on Monday, `every other week on Sun and Mon` puts that Sunday and Monday in different weeks; starting on Sunday, `every other weekend` ticks on a Sunday and the Saturday after. The default should be Monday, not the machine's own setting, since the small machines run with invariant globalization (Q530–Q533), whose week starts on Sunday, and the same pipeline would then tick in different weeks on a Mac and a Pi. Where it matters, the hover and `meep check` should say where weeks start and how to change it, or nobody would find the setting until a tick came a week off. A per-Interval parameter isn't worth having: it's a convention for the pipeline.

**Answer:** Yes: `week-start` under `defaults`, Monday unless set, with a note in the hover and `meep check` where it matters.

**As built:** `week-start = sunday` (any day's name, quoted or not) reaches modules as `ModuleContext.WeekStart`, and `Schedule.In` takes it. When a schedule's days depend on it (`Schedule.DependsOnWeekStart`: counted every two or more weeks, naming two or more days of the week), the hover and `meep check` add "Which days tick together every 2 weeks depends on where weeks start: here, Monday to Sunday. To change it, write week-start under defaults, as in week-start = sunday." `IDescribedParameters.Notes` now takes a `DescriptionContext`, the clock and the pipeline's settings, so later settings can reach it without changing its signature again.

**Q790.** Should `meep run` and the daemon say when a schedule will first tick?

A schedule that waits until Monday is silent until then, which can look like it isn't working. A notice when it starts, such as "Interval #1 waits until Mon 21 Dec 07:00 (Europe/London)", would say why. I'd add it as a notice, printed by `meep run` and kept in the daemon's log.

**Answer:** Yes.

**As built:** a schedule gives the notice once when it starts, restarts included, and again after a live change to it, since its next time may have moved; not before each tick. One with no time left, past its `until`, says "won't tick again: its last day was 1 Dec 2026" and finishes. A period, which ticks at once, says nothing. The time is written as the hover writes it, by `Timetable.Describe`, with the zone's usual name.
