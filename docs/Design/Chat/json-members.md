# Missing members on JSON messages

Written 1 December 2026, on the branch `expressions-reference`. While writing [the expressions reference](../../expressions.md), I found that a member that isn't there means different things on different kinds of messages. This page lays that out and asks how it should work, from Q358. Built on the same branch on 2 December 2026; see [After these answers](#after-these-answers).

## What happens now

An expression is compiled separately for each type of message that reaches it ([CompiledComputed.cs](../../../src/Meep2.Meeplang/Compilation/CompiledComputed.cs)).

- **A typed message without the member**, such as a `Tick` reaching `Where msg.minutesAway < 30`, doesn't fit the expression. The message skips the module, as with `@bypass`, and goes on to what's under it. The loader also checks each expression against the types that can reach it, and an expression that fits none of them is an error at load, so a typo is caught before anything runs.
- **A JSON message without the member**, or any message with members only known when it arrives (`IHasDynamicMembers`), compiles for every JSON message. `msg.minutesAway` is looked up by name for each one, and when it isn't there, working out the expression fails: the module reports an error for that message ("Couldn't work out msg.minutesAway < 30: There's no 'minutesAway' in this JsonMessage."), which goes to `@errors` taps and `on-error`.

So one pipeline treats a missing member as "not for this module" on one kind of message, and as a failure on the other. And Meeplang has no way to say, for JSON, "if it's there": no test for a member, no default, and `null < 30` is an error too.

The difference has a reason. A typed message's members are known at load, so the loader can tell a typo from a type the module isn't meant for. A JSON message's members aren't, so if a missing one skipped the module, `msg.minuteAway` (a typo) would skip it for every message without a word.

## Questions

**Q358.** What should a member that isn't there do on JSON?

- **(a) Keep it an error,** as now, and add ways to say "if it's there" (Q359). Typos show up on the first message.
- **(b) Skip the module,** as for a typed message. Consistent, but a typo would never be reported. A count of skipped messages in `meep stats` or the canvas would help, but no one would think to look.
- **(c) Read it as `null`,** as JavaScript does. Templates would print nothing for it, but `Where msg.minutesAway < 30` would still fail, on `null < 30`, unless Q361 changes that.

I'd choose (a). JSON has no schema for the loader to check against, so the first message is the earliest a typo can be caught, and an error is the only thing that reports it.

**Answer:** A.

**Q359.** How should an expression say "if it's there"? Two candidates:

- **`?.` and `??`, as in C#:** `msg?.minutesAway` is `null` when the member isn't there or the value before it is `null`, and `a ?? b` is `b` when `a` is `null`. So `"{msg.route?.name ?? 'unknown'}"` and `Where (msg?.minutesAway ?? 999) < 30`. On typed values, `?.` also covers a `null` member, as in `msg.Parent?.Id`.
- **A `has` test, like `is`:** `Where msg has minutesAway and msg.minutesAway < 30`. It reads like the rest of Meeplang, and `and` could narrow on it as it does on `is`. But it only tests; it gives no default.

I'd add `?.` and `??`, since together they test and give a default, and leave `has` until someone misses it. I'd give `??` a precedence just above the comparisons and below `+ -`, as Swift does, so `msg?.a ?? 0 < 30` means `(msg?.a ?? 0) < 30`, not `msg?.a ?? (0 < 30)` as in C#.

**Answer:** Go with `?` and `??`

**Q360.** On a typed message, should `msg?.Nmae` (a member the type doesn't have at all) still be an error at load? I'd say yes: `?.` is for a member that may be missing from one message or `null`, not one that can't exist, so the typo check stays.

**Answer:** Yes, it's an error.

**Q361.** Should ordering a value against `null` (`<`, `<=`, `>`, `>=`) be false, rather than an error? Comparisons with NaN are false already. Then `Where msg?.minutesAway < 30` drops JSON without `minutesAway`, which is what a filter means, without `?? 999`. `==` and `!=` with `null` already work. I'd say yes, for `null` only; ordering text against a number would stay an error.

**Answer:** Yes, for `null` only.

**Q362.** A typed message without the member skips `Where`, so it passes the filter, while under Q358 (a) and Q361 a JSON message without it would be dropped. Should `Where`, unlike other verbs, drop messages its condition doesn't fit, rather than let them past? It would change what `Where msg.minutesAway < 30` does to a `Tick`, from passing it on to dropping it, which may be what most people expect of a filter; `Where msg is not Departure or msg.minutesAway < 30` would say the other thing outright. I lean to yes, but it's a change to how every verb treats types until now, so it's your call. A loader warning when a type that doesn't fit can reach a `Where` would help either way.

**Answer:** Yes, the user would expect `Where` to only let through what passes the test expression.

## Order of work, once answered

1. `?.` and `??` in the lexer and parser (`?` is a new symbol), `ExpressionSyntax` records for them, and `ExpressionText`, the highlighter and the VS Code grammar to match.
2. The binder: a null-conditional member read, on typed values and through `Dynamic.GetMember`; `??` with the usual conversions between its sides.
3. Q361 and Q362 in `Dynamic.Compare`, the typed comparisons and `Where`, if chosen.
4. Tests, and [the expressions reference](../../expressions.md).

## After these answers

- **Q358 (a).** A member that isn't there on JSON is still an error, so a typo shows on the first message.
- **Q359 (`?.` and `??`).** `?.` reads a member, or calls a method, and gives `null` when the value before it is `null` or, on a value whose members are only known on arrival, when the member isn't there. Once it finds `null`, the rest of the chain isn't worked out, as in C#, so `msg.Exception?.Message.Length` is `null` rather than a failure; without that, every step after a `?.` would need one too. `fam?.Name` is `null` when no message from `Name` came first. `??` sits just above the comparisons. There's no `?[` yet.
- **Q360 (yes).** On a typed value, `?.` still needs the member to exist, and a typo is reported at load.
- **Q361 (yes, for `null` only).** Ordering against `null` is false. Typed values that may be `null` (`int?`, text) are now compared when they arrive, so `null` gives false instead of failing on a null value; text in order was already ordinal and still is.
- **Q362 (yes).** A new SDK attribute, `[FilterCondition]`, marks `Where`'s condition: messages it doesn't fit go into `Where` and are dropped, the type flow knows they don't come out, and the loader warns which types it will drop, saying how to let them through (`msg is Number or …`) or drop them quietly (`msg is Tick and …`). Errors it doesn't fit still go past it, as they go past any module, so an error branch under a `Where` still reaches its handler. Any filter a plugin writes can use the attribute.

### Found while building

- **The right of a settled `and` or `or` had to fit too.** `Where msg is Number or msg.Count > 1` would have dropped every `Number`: its right side was compiled for `Number`, where it doesn't fit, though a `Number` never reaches it. Now, when the left's type tests settle the answer for a message type (true for `or`, false for `and`), the right isn't compiled for that type, but it's still checked against the type the left narrows it to, so `msg is ErrorMessage and msg.Eror == "boom"` is still an error at load. This is what makes the warning's advice work.
- **`?.` needs to skip the rest of its chain,** for the reason under Q359: without it, `msg.Exception?.Message.ToUpperInvariant()` failed on an error without an exception.
- **A `"` in a template's hole, a `00:00:05` in a hole, and durations in text** were fixed before these questions; the reference describes them.
