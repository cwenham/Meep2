# A stable hash for Distribute's keys

Written 8 December 2026, on the branch `claude/stable-hash-8995e7` from `main` at 512e86a. Questions are numbered from Q486. It's already built, to my recommendation on each question; an answer that differs will be built in its place. Please answer inline.

## The problem

`Distribute` chose a copy with `StringComparer.Ordinal.GetHashCode(key)`, or `message.Id.GetHashCode()` without a key. .NET randomises string hashes in each process. So two daemons running the same pipeline, one daemon after a restart, and a replay of a recording all sent the same key to different copies. Kafka, Akka Cluster Sharding and Orleans all route keys with a stable hash, and step 7 of state.md (keys owned per daemon) will need one.

## Where else a hash decides something

I searched the solution for `GetHashCode`, `HashCode.Combine`, `StringComparer.*.GetHashCode` and other hashes.

- **Fixed:** `Distribute.LaneOf`, and the runtime's fallback in `Pipeline.Route` when a router throws, which used `message.Id.GetHashCode()`.
- **Already stable:** what's saved or compared across machines uses SHA-256: recordings' signatures (`RecordingFile.Signed`), `#sha256=` pins, the Git cache's folder names, and `HostIdentity`.
- **In memory only, left alone:** `GetHashCode` overrides for dictionaries (`Message`, `BigDecimal`, `Deadline`, `Grant`, `Parents`, `PermissionLines`, `LiquidValues`), and `Assembly.GetHashCode()` in `LivePipeline.Fingerprints`, which only tells a reloaded plugin's classes from the old ones in the same process.

## What was built

- `src/Meep2.SDK/Hashing/StableHash.cs`: `Of(bytes)`, `Of(string)`, `Of(Guid)`, `OfKey(object?)`, `KeyText(object?)` and `Bucket(hash, buckets)`.
- `Distribute.LaneOf` is `StableHash.Bucket(StableHash.OfKey(key), copies)`, or `StableHash.Of(message.Id)` without a key. The runtime's fallback uses the same.
- `System.IO.Hashing` 11.0.0, a Microsoft package under MIT, is now a dependency of the SDK. THIRD-PARTY-NOTICES.md counts it with .NET's other packages.
- Tests in `tests/Meep2.Tests/StableHashTests.cs`, and `A_replay_sends_each_key_to_the_copy_the_recording_did` in `ReplayTests.cs`.
- `dotnet run -c Release -- distribute` in the benchmarks.
- Docs: verbs.md (`Distribute`), writing-verbs.md (`IRouteMessages`), state.md (step 7 and "Found along the way").

## Questions

**Q486. Which hash.** XXH3, 64 bits, seed 0, as `System.IO.Hashing.XxHash3` gives it. It has a published specification and test vectors, so other languages can match it: the tests check the vector for no bytes (`2D06800538D394C2`). It's fast on short keys, and it's from Microsoft, so it adds no new publisher.

The alternatives:
- FNV-1a in a few lines of our own. No dependency, but it mixes short keys poorly, and its low bits are weak, which matters for picking a copy.
- Murmur2, as Kafka uses. It would match Kafka's partitions, but nothing in Meep talks to Kafka's partitioner, and we'd write it ourselves.
- SipHash with a fixed key. Built to resist keys chosen to collide, which matters for a hash table facing the network, not for spreading work. Slower, and not in .NET.
- SHA-256, already used. Far slower for what's needed.

Recommendation: XXH3, as built. Its 64 bits leave room to combine with a daemon's id for rendezvous hashing later (Q488).

**Answer:** XXH3, I did some research on the others but I think the performance and collision resistance justify the dependency.

**Q487. What a key is, as bytes.** A key becomes text, and the text is hashed as UTF-8. That was the rule before, through `Convert.ToString` with the invariant culture; I've kept it, and made keys that are equal have the same text:

- A string is itself, and null is empty.
- Numbers are written without trailing zeros, so `1`, `1.0`, `1.50m` and `BigDecimal` 1.500 aren't split across copies. `-0` is `0`.
- A `DateTime` is ISO 8601 to the tick, and a `DateTimeOffset` is too, in UTC, so the same moment in two time zones is one key. `Convert.ToString` would have dropped fractions of a second, and kept the offset.
- Anything else is `Convert.ToString` with the invariant culture, as before.

The number 1 and the string "1" are one key. A message read from JSON often has a number where another has the same digits as a string, so I think that's what people expect.

The alternative is to hash a typed encoding, such as the CBOR the codec writes, so 1 and "1" are different keys. It would also hash lists and objects by their contents, where `Convert.ToString` gives a type's name, so every list is one key. But it ties routing to the codec's encoding, which may change for other reasons, and a key is nearly always a string or a number.

A double too big or small for plain digits is still written as `1E+20`, where a `BigDecimal` of the same value is written in full. Two such keys of different types are rare enough to leave.

Recommendation: text, as built.

**Answer:** Text, as built.

**Q488. Choosing a copy from the hash.** Jump consistent hashing (Lamping and Veach, 2014). It's about ten lines, gives every copy an equal share, and going from n copies to n + 1 moves only 1/(n + 1) of the keys, all to the new copy. A modulo moves about n/(n + 1) of them. The tests check both, and check the function against a separate copy of the paper's code.

The alternatives:
- **Modulo of the 64-bit hash.** Its bias is copies/2⁶⁴, so it doesn't matter. Cheapest, but changing the copies moves nearly every key.
- **Multiplying the hash by the copies and keeping the top 64 bits** (Lemire's "fast range"). The same as modulo for spreading and for moving keys, without a division.
- **Rendezvous (highest random weight) hashing:** score each copy by hashing the key with it, and take the highest. Any copy can leave and only its keys move, but it takes one hash per copy per message.

Copies are numbered, and only their count changes, at the end. That's what jump hashing is for, so rendezvous hashing would cost a hash per copy for nothing more. Daemons are different: any of them can leave. So step 7 should choose a key's daemon by rendezvous hashing, scoring each daemon with `StableHash.OfKey(key)` mixed with a hash of its id, and then its copy within that daemon by `Bucket`. Building that now would be guessing at how daemons are named and weighed, so I haven't.

When does fewer keys moving help? Expect, Watch and other modules in a copy keep state per key. If a change from `Distribute 4` to `Distribute 5` keeps the four copies that were running, with their state, jump hashing leaves 80% of keys with their state, where a modulo would leave 20%. I haven't checked whether a live change keeps those copies today. Once state per key is saved in the store, it matters on every restart with a new count.

The cost: jump hashing has a dependent double division for each step, about ln(n) + 1 steps. On the Mac (Xeon W-2140B) `Bucket` takes 11 ns for 2 copies, 17 ns for 4 and 41 ns for 16; Lemire's takes 3 ns. In a pipeline it's lost in the noise (see below). Distribute is for branches slow enough to need copies, which take far longer than that.

Recommendation: jump hashing, as built; rendezvous hashing for daemons in step 7.

**Answer:** Jump hashing, and rendezvous for step 7.

**Q489. Where it lives.** In the SDK, as `Meep2.SDK.Hashing.StableHash`, so a plugin's own router (`IRouteMessages`) can route the same way, and the codec, the state store and Raft can use it later: they all reference the SDK. It means the SDK, which plugins compile against, now depends on `System.IO.Hashing`. That's a Microsoft package versioned with .NET, so it should cause plugins no trouble.

The alternatives are the codec project, which plugins don't see, or `Meep2.Shared`, which is for Meep's own projects.

Recommendation: the SDK, as built.

**Answer:** SDK

## Measured

`dotnet run -c Release -- distribute`, main and this branch built side by side on 8 December 2026, alternated, best of five rounds each. Numbers are each run's range.

On the Mac (Xeon W-2140B, x64), three runs each:

| | main | branch |
|---|---|---|
| `LaneOf`, a number key, 4 copies | 28–33 ns | 78–90 ns |
| `LaneOf`, a 13-character key, 4 copies | 28–31 ns | 61–77 ns |
| `LaneOf`, a 60-character key, 4 copies | 65–73 ns | 63–80 ns |
| `LaneOf`, a 13-character key, 16 copies | 26–32 ns | 71–93 ns |
| `LaneOf`, no key, 4 copies | 9–10 ns | 46–57 ns |
| Counter → Distribute 4 by key → Increment | 641k–712k msg/s | 611k–672k msg/s |

A pipeline spends about 1.5 µs on each message here, so the 40–50 ns more per message is within the runs' spread. Neither allocates more. On main, the copies of `customer-0` to `customer-11` were different in every run; on the branch they were the same each time, and the same on both Pis.

On the Pis, two runs each, self-contained `linux-arm64` builds in `~/meep-bench/stable-hash`:

| | strawberry (Pi 4) main | branch | cranberry (Pi Zero 2 W) main | branch |
|---|---|---|---|---|
| `LaneOf`, a number key, 4 copies | 92–93 ns | 195–196 ns | 377–383 ns | 672–684 ns |
| `LaneOf`, a 13-character key, 4 copies | 72–74 ns | 145–147 ns | 296 ns | 469 ns |
| `LaneOf`, a 60-character key, 4 copies | 148–149 ns | 169–171 ns | 518 ns | 633 ns |
| `LaneOf`, a 13-character key, 16 copies | 72–74 ns | 171 ns | 298 ns | 528–536 ns |
| `LaneOf`, no key, 4 copies | 22–23 ns | 83–85 ns | 74–75 ns | 236 ns |
| Counter → Distribute 4 by key → Increment | 576k–586k msg/s | 522k–594k msg/s | 222k–234k msg/s | 227k–237k msg/s |

Choosing a copy costs 60–100 ns more on the Pi 4 and 120–300 ns more on the Pi Zero, in XXH3 and in `Bucket`'s divisions, all jitted (.NET 11's precompiled code doesn't run on either Pi). Pipelines still run at the same rate, within the runs' spread, because the rest of a message's trip costs far more. If it shows up in a pipeline later, `Bucket` is the place to look (see "Worth trying").

## Worth trying

- A typed key (Q487's alternative), if keys that are lists or objects turn out to be wanted.
- Ertl's JumpBackHash (2024) moves keys as jump hashing does, with no division, in constant expected time. Worth a look if `Bucket` ever shows up in a profile.
