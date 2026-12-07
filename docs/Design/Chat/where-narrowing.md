# Where narrowing: type tests and what reaches the modules under a filter

Written 7 December 2026, on the branch `where-narrowing` from `main` at f796274. Questions are numbered from Q479. It's already built, to my recommendation on each question; an answer that differs will be built in its place. Please answer inline.

## The problem

Writing MeepCookbook's `agent-chats` recipe, an `Interval`'s `Tick` and a branch of `JsonMessage`s both fed an `Extract`. The loader refused it: "Tick can reach Extract, but Extract doesn't take it". A `Where msg is JsonMessage` above the `Extract` didn't help, because the loader's type flow (`TypeFlow.cs`) passed every type a `Where` receives on to the modules under it, whatever its condition. The only way through was `@bypass`, which turns the check off for that module and hides real mistakes.

## What was built

A filter's tests of msg's type now narrow what the loader counts as reaching the modules under it:

```
+ Interval 1m
+ Read "people.json"
      Extract "$.people[*]"
Where msg is JsonMessage
    Extract "$.name"
```

loads, and only `JsonMessage` reaches the second `Extract`.

- `src/Meep2.Meeplang/Compilation/TypeTests.cs`: what a condition's type tests say about the types a message can have when it comes out true or false. The expression binder's `Settled` now asks it too, so the loader and the compiler agree on when a test is settled.
- `ICheckedComputed.NarrowedFrom` and `CheckedComputed.LetsThrough`: the types a filter's condition lets through from a type.
- `TypeFlow.FlowThrough`: a module that emits its input (`[EmitsInput]`) passes on what its filter conditions let through, rather than every type it receives. A passthrough module (`APassthrough<T>`) forwards messages before it sees them, so it's never narrowed.
- Two warnings and a better refusal (Q480, Q481, Q485).
- Tests in `tests/Meep2.Tests/Meeplang/TypeNarrowingTests.cs`, with test types `Shape`, `Square`, `Circle` and `IHasCorners`, and test verbs `Shapes`, `Outlines`, `Area` and `Corners`.
- Docs: expressions.md (a new "What gets past a `Where msg is …`" section, and `@bypass`), verbs.md (`Where`), troubleshooting.md (a new "Loading pipelines" section), tutorial.md (the cheat sheet and symptoms table), writing-verbs.md (`[FilterCondition]`).

## Questions

**Q479. Which conditions narrow, and how.** Only what's certain, so that the loader never leaves out a type the runtime would deliver:

- `msg is T`, for a type `X` reaching the filter: if every `X` is a `T`, `X` passes; if `T` is made from `X`, `T` passes instead (so `Where msg is Tick` under a module that doesn't say what it emits lets `Tick` through); if no message can be both, nothing passes. No message can be both when either type is sealed, or when both are classes, since a class is made from only one. Otherwise, an unsealed class against an interface, `X` passes unchanged: a type made from `X` might have the interface.
- `msg is not T`: nothing passes if every `X` is a `T`; otherwise `X` passes unchanged (there's no way to write "a `Shape` that isn't a `Circle`").
- `a and b` when true: what `a` lets through, then `b` for each of those. `a or b` when true: what either lets through. `not`, and the false side of `and` and `or`, follow from those, as the binder's own narrowing (Q113) does.
- Anything else, such as `msg.Count > 2`, lets its type through unchanged.
- Errors are narrowed like other types, since at run time `Where msg is JsonMessage` drops an error it's given (see Q482).

Recommendation: as built. One alternative is to narrow only the plain `Where msg is T`, but `or` and `not` cost nothing more once `and` works, and Meeplang already narrows through all of them inside an expression.

**Answer:** As built.

**Q480. Warn when `@bypass` does nothing.** Once a `Where` keeps the other types away, an `@bypass` left on the module under it does nothing, and would hide a type that reaches it by mistake later. The loader now warns: "Area takes every type that can reach it, so @bypass does nothing here. Take it off, so that a type Area doesn't take is reported if one can reach it later." It warns only when no module before it leaves its output unknown, and not on an `@errors` module, where `@bypass` lets the messages that aren't errors past. Recommendation: a warning, as built, not an error, since the pipeline still does what was meant.

**Answer:** Warning, as built.

**Q481. Warn when a filter lets nothing through.** With narrowing, `Where msg is Number` under an `Interval` leaves nothing for the modules under it, quietly, where before they at least saw `Tick`s (and would also never have received anything at run time). The loader now warns: "Where never lets anything through: msg is Number can't be true for Tick, the only type that can reach it." It doesn't warn when anything can get through, errors included, or when a module before it doesn't say what it emits. Recommendation: as built.

**Answer:** As built.

**Q482. A type-testing `Where` drops errors.** At run time, a `Where` evaluates its condition for an error whenever the condition fits it, and `msg is JsonMessage` fits anything, so `Where msg is JsonMessage` drops errors, while `Where msg.Count > 1` lets them past (an error has no `Count`, so it skips the module). That was already so before this change; type flow now agrees with it, where before it said errors went past every `Where`. It's surprising that adding `msg is JsonMessage and` to a condition changes what happens to errors. Recommendation: keep it, and document it (done, in expressions.md), since `@errors` taps and `on-error` are how errors are meant to be handled, and a `Where msg is ErrorMessage` that lets only errors through is useful. The alternative is to have a filter always let errors past unless its condition tests for `ErrorMessage` by name.

**Answer:** Agreed. Type-testing `Where` verbs should drop errors. That's what the pipeline author will be expecting.

**Q483. Other verbs.** There's no `Switch` verb yet, and `Classify` isn't a filter: it emits a `ClassifiedMessage` for every message. `Where` is the only verb with a `[FilterCondition]`, and any future one that emits its input is narrowed the same way without more work. `meep tap --where` filters at run time only, so the loader has nothing to narrow. Recommendation: nothing more now; if a `Switch` (or `Where` with several branches) arrives, each case should narrow its branch by the same rules.

**Answer:** Agreed. `Switch` added to `ideas.md` as something to visit in the future, as per discussion.

**Q484. Narrowing to an interface from an unsealed type.** `Outlines`, which says it emits `Shape`, under `Where msg is IHasCorners` above `Corners` (which takes `IHasCorners`) is still refused: "Corners takes IHasCorners, but only Shape can reach it". A `Square`, made from `Shape` and having `IHasCorners`, would get through at run time. Type flow keeps one type per message, so it can't say "a `Shape` that's also an `IHasCorners`". The same refusal happens with no `Where` at all, so it's an older limit of type flow, not of narrowing. Recommendation: leave it until a real verb meets it; modules should declare the concrete types they emit, and built-in ones do. The fix, if needed, is to let type flow carry a pair of types for such an intersection.

**Answer:** Leave it for later, as discussed.

**Q485. The refusal suggests a `Where`.** "Tick can reach Extract, but Extract doesn't take it" said "Add @bypass to let it go past, or filter it out before Extract." It now suggests the `Where` first, and spells it out: "Put Where msg is FileText above Extract to keep it out, or add @bypass to let it go past." It names the one type the module does take when there's only one, and otherwise `Where msg is not Tick`. Recommendation: as built.

**Answer:** As built.
