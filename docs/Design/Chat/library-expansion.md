# Expanding the library

Written 19 December 2026. You asked whether `Enumerate`'s library could take books read from the operating system (a spelling word list, the root certificates), generated sequences (Fibonacci, primes), more bundled books (subdivisions, rivers, cities, weekly number ones), a `sort=` parameter, and compressed storage with a pool that keeps what's been decompressed for a few minutes. This is the design, with questions numbered from 714. Answered on 19 December 2026; see [After your answers](#after-your-answers).

## The short answer

Yes to all of it, with five catches:

- **Books need fields.** Today a book is a list of strings and Enumerate emits a `BookItem` with `Text`. A river's length, a city's population and a certificate's bytes need items with fields of their own (Q714).
- **The rivers you named aren't in the 1,000 longest.** The Thames is 346 km and the Mersey about 113 km; the 1,000th-longest river is several hundred kilometres long. Q726 suggests a threshold instead of a count.
- **The charts have rights and gaps.** UK and EU database rights cover the chart companies' lists, and few of the charts you named go back to 1950 (Q728).
- **macOS's and Windows' own spelling dictionaries can't be listed.** No API reads their words out; only the word lists on Unix and the person's learned words can be (Q721).
- **The system's root certificates mustn't vouch for Meep peers.** They're fine for checking a web server, but trusting them for a client's identity lets anyone who buys a certificate in (Q723).

## What books need first

### Items with fields (Q714, Q715)

A book's items become records deriving from `BookItem`, so `msg.Text`, `msg.Index` and `msg.Book` still work and each book adds its own: `msg.Length` and `msg.Countries` on a river, `msg.Population` on a city. Enumerate emits the book's item type, so the loader can check `msg.Length` in the modules below. The paired books (ISO 3166 Countries with ISO 3166 Codes, US States with US Abbreviations) then become one book each, with the code as a field, so nothing depends on two lists staying in step.

### Three kinds of book

- **Bundled**: built into Meep, compressed (the existing books, subdivisions, rivers, cities, number ones, a word list).
- **System**: read from the machine (its word list, its root certificates, and Encodings, which already is one). They can differ between machines and change with an OS update, so they're read through the pool and read again once it lets them go.
- **Generated**: worked out item by item, with no end (Fibonacci, Primes). `index=` asks for the *n*th; stepping keeps the place in state, as Enumerate already does. No wrapping, and `all=true` and `sort=` are refused when the pipeline loads (Q718).

### Sorting and filtering (Q716, Q717)

Every bundled and system book has a key, said in its description: the text for word lists, length for rivers, population for cities, the week for number ones. `sort=ascending` or `sort=descending` orders by the key, and `sort-by=` chooses another field. Without `sort=`, a book keeps its own order.

For filtering I suggest three parameters on Enumerate rather than one set per book:

```
Enumerate "Rivers" country=GB from=100              # British rivers of 100 km or more
Enumerate "Cities" country="JP, KR" sort=ascending  # smallest first
Enumerate "Number Ones" country=GB from=1970-01-01
Enumerate "Rivers" where=item.Length < 500 && item.Countries.Count > 1
```

- `country=` takes one ISO code or a list. Most of the new books have countries, and a river or a city matches if any of its countries does.
- `from=` and `to=` bound the key (or the `sort-by=` field): minimum and maximum length, population or date, in one pair of names.
- `where=` is a condition on each `item` for anything else.

Filtering happens before indexing, so `index=` and the stepping place count within what's left, and wrap within it. All three are worked out once when the pipeline loads, which is why `where=` can't mention `msg`; a filter that leaves nothing is reported then.

Filtering downstream with `Where` isn't the same: Enumerate emits one item per message, so a `Where` below it would drop ticks rather than skip to the next river that fits.

## The books

### Words (Q721)

| Where | What's there |
| --- | --- |
| macOS | `/usr/share/dict/words`: Webster's Second (1934), 235,976 words, many archaic. The spelling checker's own dictionaries are in AppleSpell's private format. The words a person has taught it are plain text in `~/Library/Spelling/LocalDictionary`. |
| Linux | `/usr/share/dict/words` when a list such as `wamerican` is installed: strawberry has 104,334 words, cranberry (Debian 13 Lite) has none. Hunspell's `.dic` files hold stems with affix flags, and listing their words means expanding the affixes, a project of its own. |
| Windows | No word list. The spelling API checks words but doesn't list them. Learned words are in `%AppData%\Microsoft\Spelling\<lang>\default.dic`. |

So a book of "the system's dictionary" would be a different book on each machine, or none. I suggest three books: **Words**, bundled from SCOWL (permissive licence, US and British lists, sized for common use), the same everywhere; **System Words**, the machine's own list, reported at load where there isn't one; and **Learned Words**, the person's own additions on macOS and Windows. A daemon running as a service account would read that account's, which is usually empty.

### Root Certificates (Q722, Q723)

.NET's `X509Store(StoreName.Root, StoreLocation.LocalMachine)` lists them on all three systems: the System Roots keychain on macOS, OpenSSL's `/etc/ssl/certs` on Linux, the machine's store on Windows. The items would be the SDK's existing `Certificate` (subject, issuer, dates, thumbprint, DER), wrapped in a `BookItem` so the index and book come with it, with a `ToCertificate()` for verbs that take one. Its key is the subject; `from=`/`to=` don't apply, but `where=item.NotAfter < …` does.

Using them downstream, I'd offer:

- **`Save` as a PEM bundle**, such as a trimmed CA bundle for an ESP32 or a container image.
- **`Verify.Certificate roots=system`** to build a chain to the system's roots, for `usage=server` only: checking a web server's certificate, as a browser does. Never for client identity or `Authorise`: with ~150 public CAs as anchors, anyone who buys a certificate from one of them would pass. Q274's rule (only the trust store's `roots/` vouch for Meep peers) stays.
- **`Changed`** over the book to say when a machine's roots change, or which machines in the fleet differ: a root nobody expected is worth knowing about.

Fetch and Send already trust the system's roots for HTTPS. Pinning them to a subset (`roots=` on Fetch) is a separate question I'd leave for later.

### Fibonacci (Q719)

From F(0) = 0, as 0, 1, 1, 2, 3… `index=n` gives F(*n*) straight away by fast doubling, in O(log *n*) steps, so asking for F(4,000) needn't work out the 3,999 before it. Stepping keeps only the index in state; the last two values stay in memory and are worked out afresh after a restart.

The catch is size: F(92) is the last that fits in a `long`, and Meeplang's big numbers stop at 1,000 digits, which is F(4,786). The item would have `Value` as a number and `Text` as its digits.

### Primes (Q720)

They're quicker to make than to store or fetch:

- **Stepping** uses a segmented sieve of Eratosthenes, a 32 KB segment at a time, which fits a Pi Zero's cache. State keeps the index and the last prime; the next segment starts from there.
- **`index=n`** estimates where the *n*th prime lies, counts the primes below that with Lucy Hedgehog's method (about *x*^¾ work), and sieves the gap. I estimate that reaches the billionth prime (22,801,763,489) in about a second on a Mac; I'd measure on cranberry and set the limit from that.
- **Past 2⁶⁴**, stepping goes on with the Baillie–PSW test on big integers, which has no known exception.

A table of the first *n* thousand primes would take longer to decompress than the sieve takes to make them, and fetching from outside would make an untrusted source out of something any machine can work out. So I'd do neither. `from=` could start at the first prime at or above a number.

### Subdivisions (Q724, Q725)

ISO 3166-2 has them all, coded (`GB-KEN`, `JP-13`, `UA-43`), with each one's type (county, prefecture, oblast…) and parent. Debian's `iso-codes` (LGPL 2.1) and Wikidata (CC0) both carry it. Since the source covers the world, I'd bundle the world (about 5,000 entries, a few tens of KB compressed) and let `country=` narrow it, rather than the dozen you listed.

Two things you might not expect:

- **ISO's lists aren't always what people call counties.** For the UK, ISO lists about 220 councils, unitary authorities and districts, not the ceremonial or historic counties. France has regions and départements, Spain communities and provinces. A `Level` field (1 for regions and states, 2 for what's beneath) would let `where=item.Level == 1` keep the top.
- **Disputed land.** ISO lists Crimea and Sevastopol under Ukraine, and Taiwan as a province of China (`CN-TW`). Russia claims Crimea and four more oblasts. Following Q170 (the UK's and the EU's recognition), Crimea, Sevastopol and the four oblasts would be under Ukraine only, and `CN-TW` left out, since Taiwan is its own country in Countries and has its own subdivisions in ISO 3166-2:TW.

### Rivers (Q726)

Wikidata (CC0) has rivers with lengths, countries and mouths. Lengths below about 1,000 km are patchy, sources disagree (the Nile and the Amazon swap places depending on how the Amazon's source is counted), and a river crossing borders has several countries: the Danube has ten. So `Countries` is a list, and `country=GB` matches any river that touches Britain.

The 1,000 longest wouldn't include the Thames or the Mersey, and probably not the Susquehanna (715 km). I'd take every named river with a length of 100 km or more instead, which brings in the Mersey and gives `from=` something to do. I haven't counted how many that is; I'd guess in the low tens of thousands, still small compressed.

### Cities (Q727)

"Population" means different things: Chongqing's municipality has 32 million people over an area the size of Austria, while Tokyo's figure depends on whether it's the 23 wards, the prefecture or the metropolitan area. GeoNames (CC BY 4.0) gives each place's own figure, with country, first-level subdivision (so it links to Subdivisions) and coordinates, which would let a pipeline work out distances. Its list of every city over 15,000 people is some 30,000; the UN's list of urban areas is the alternative if you'd rather have metropolitan areas.

### Number Ones (Q728: dropped for now)

Three problems, the first serious:

- **Rights.** In the US, "this song was number one this week" is a fact and not copyright. In the UK and the EU, a database right protects anyone taking a substantial part of a database such as the Official Charts Company's or GfK's, and seventy years of every week's number one is arguably that. Wikipedia's lists are CC BY-SA, but that licence covers Wikipedia's work, not the chart companies' rights. I'm not a lawyer, and this is the one book I'd keep out of core Meep until you've decided how much risk you want: a separate plugin that isn't bundled, or the US only.
- **Coverage.** Billboard's Hot 100 began in August 1958 (its Best Sellers in Stores chart goes back to 1940), the UK's in November 1952, Canada's RPM in 1964, Japan's Oricon in 1968, Australia's Kent Music Report in 1974, New Zealand's in 1975, South Korea's Gaon in 2010, and Taiwan has no long-running official singles chart. Several EU countries start in the 1960s to the 1980s. Missing weeks would be skipped as you said, but "since 1950" would mostly mean the US.
- **Upkeep.** A new week every week, so a bundled copy is out of date the day it ships, and gathering 35 charts from Wikipedia's year-by-year pages, each laid out differently, is a large scraping job. US and UK first would be my order.

Fields: `Week`, `Country`, `Chart` (such as "Billboard Hot 100"), `Title` and `Artist`, with `Text` as "Title — Artist".

## Storage and the pool (Q729–Q731)

**Format.** Each bundled book is kept in the repo as a tab-separated file, so its changes read well in a diff, and a build step packs it into a `.book` file: a header (name, item type, fields, key, count, source and licence), a block index, and the items in Zstandard frames of about 64 KB each, every frame decompressible on its own. Zstandard because Meep already uses .NET 11's `ZstandardEncoder` for recordings, and it decompresses faster than Brotli on a Pi; GZip and Deflate compress worse. Items are stored in key order, so `sort=descending` reads the blocks backwards, a lookup by key is a binary search over the block index, and `from=`/`to=` skip whole blocks. Another `sort-by=` field gets a stored ordering (a list of item numbers), built when the book is packed, so nothing is sorted at run time.

**Where.** Built-in books stay embedded resources in `Meep2.Modules`, compressed. An embedded resource is mapped with the assembly and costs no heap until it's read, so the 99 % of pipelines that never name a book pay nothing. A plugin can ship `.book` files the same way.

**The pool.** A `LibraryPool` holds decompressed blocks, not whole books, keyed by book and block, and drops each a few minutes after it was last read, as `CertificatePool` does with idle certificates. An Enumerate stepping one item per tick holds one 64 KB block, not the book; another Enumerate reading the same book shares it; `all=true` streams block by block. A filtered or re-sorted view (the list of item numbers that pass) is pooled the same way. I'd give the pool a memory cap as well as a time, dropping the least recently used first, since a Pi Zero has 512 MB and the daemon idles at 60 MB. Plugin books given as a plain list in memory stay as they are.

Emitted items are messages and go wherever the pipeline sends them; it's the decompressed blocks behind them that the pool lets go.

## Ideas

- **Books as lookup tables.** With items in key order, `book("ISO 3166")["GB"].Name` or `msg.Text in book("Words")` would be cheap: a spelling check in a `Where`, or a country code turned into a name in a `Render`. That's another expression feature, so I've left it as a question (Q732).
- **A CA bundle for microcontrollers.** `Enumerate "Root Certificates" all=true where=…` into `Save` as PEM gives an ESP32 project only the roots it needs, from the machine's current set.
- **Fleet drift.** Root Certificates and System Words differ by machine; `Changed` across the test Pis would show which ones are behind on updates.

## Questions

714. Should books' items become records deriving from `BookItem`, with fields of their own (a river's `Length`, a city's `Population`), and Enumerate emit the book's own item type, so the loader checks `msg.Length` below it? Plugins would declare `[LibraryBook]` on a list of their own item type, and a list of strings would still work as it does now.

     **Recommendation:** Yes.

     **Answer:** Agreed: books become records with fields.

715. With fields, should the paired books merge: ISO 3166 Countries and ISO 3166 Codes into one **ISO 3166** book with `Name` and `Code`, and US States and US Abbreviations into **US States** with `Abbreviation`? The old names would go (pre-release, so no compatibility shims).

     **Recommendation:** Yes.

     **Answer:** Agreed (all proposals in this document).

716. Should `sort=ascending|descending` order by the book's key, with `sort-by=` to choose another field, and without `sort=` the book's own order? And when a live edit changes the sort or a filter, should the stepping place start again at 0, since the old place counts in a different list?

     **Recommendation:** Yes to both.

     **Answer:** Agreed.

717. For filtering: `country=` (one code or a list), `from=`/`to=` on the key, and `where=` on each `item`, all worked out when the pipeline loads; or a set of named parameters per book (`min-length=`, `max-population=`, `start-date=`…) as you first described?

     **Recommendation:** The three general ones. Per-book names would need an inflection per book.

     **Answer:** Agreed.

718. Should generated sequences be books in the same library (`Enumerate "Primes"`), with `all=true` and `sort=` refused when the pipeline loads and no wrapping, and plugins adding their own with a `[LibrarySequence]` class that answers "the *n*th item" and "the items from *n*"? Or a verb of their own, such as `Generate "Primes"`?

     **Recommendation:** The same verb: stepping and `index=` mean the same thing for both.

     **Answer:** Agreed.

719. Fibonacci numbers pass Meeplang's 1,000-digit limit at F(4,787). Past it, should Enumerate emit an error naming the limit, emit the digits as `Text` with no `Value`, or should the limit be raised for this?

     **Recommendation:** An error. A number past 1,000 digits is no use to the rest of the pipeline, and the limit is there for good reason (Q81).

     **Answer:** The sequence ends at the 4,786th number. An `index=` of 4,787 or more is an error. When Meep keeps the count, it wraps back to F(0) after F(4,786), and the documentation says so.

720. Primes made by a segmented sieve for stepping, prime counting for `index=` up to a limit measured on cranberry, Baillie–PSW past 2⁶⁴, and no stored table or fetching. Is that right, and is a `from=` (first prime at or above) wanted? A negative index would be an error, for both sequences, rather than Fibonacci's negative terms.

     **Recommendation:** Yes, with `from=`.

     **Answer:** Work them out on the fly. Reaching the billionth prime in about a second on this Mac is acceptable.

721. Three word books: **Words** bundled from SCOWL (same everywhere, with `lang=en-US` or `en-GB`), **System Words** from `/usr/share/dict/words` (reported at load where there isn't one, as on cranberry and Windows), and **Learned Words** from the person's own spelling dictionary on macOS and Windows. Or a single "Words" that reads the system's list when there is one and the bundled one otherwise?

     **Recommendation:** Three books. A pipeline that's distributed across machines shouldn't get different words on each without saying so.

     **Answer:** Pause the dictionaries for now. Asked instead whether macOS and Windows have a spelling and grammar API a different verb could query with a string (answered below).

722. Should Root Certificates be read through the pool and read again once it lets them go, so an OS update shows within minutes, or read once when the daemon starts?

     **Recommendation:** Through the pool.

     **Answer:** Agreed.

723. For using roots downstream: `Save` as PEM, `Verify.Certificate roots=system` for `usage=server` only (never for client identity, `Authorise` or the trust store), and `Changed` for spotting changes. Is that the use you had in mind, or did you want the system's roots to count as Meep trust anchors?

     **Recommendation:** The three uses, with system roots never vouching for a Meep peer.

     **Answer:** Never use root certificates to vouch for Meep peers. Asked whether a pipeline author could do it anyway in Meeplang (answered below). The lists are for other uses, such as security audits, as Common Passwords is. Asked for runtime-current revocations in Root Certificates and a book of revocations only, and how revocation lists are distributed (answered below). Agreed to extend `Save` to write PEM bundles for microcontrollers. Use `Changed` for root changes and fleet drift, in a separate session and worktree.

724. Subdivisions from ISO 3166-2 for the whole world, with `Code`, `Type`, `Level` and `Parent`, narrowed with `country=`? For the UK that means ISO's councils and unitary authorities. Would you also like a separate book of the UK's ceremonial counties, since that's usually what "counties" means there?

     **Recommendation:** The whole world from ISO, and the ceremonial counties only if you want them.

     **Answer:** Agreed.

725. Disputed land: list Crimea, Sevastopol, Donetsk, Luhansk, Zaporizhzhia and Kherson under Ukraine only, and leave ISO's `CN-TW` out of China's list, following Q170?

     **Recommendation:** Yes.

     **Answer:** Agreed. As a matter of record, Meep recognises Ukraine's and Taiwan's sovereignty over their lands, Crimea counted as Ukrainian.

726. Rivers: every named river in Wikidata of 100 km or more, longest first, rather than the 1,000 longest, so the Thames and Mersey are there? Or another threshold?

     **Recommendation:** 100 km.

     **Answer:** Every river of 100 km or more.

727. Cities: GeoNames' places of 15,000 people or more (some 30,000, each place's own population, with coordinates and subdivision), or the 1,000 largest from it, or the UN's urban areas instead?

     **Recommendation:** GeoNames' 15,000 and over. Compressed it's still small, and `from=` narrows it.

     **Answer:** GeoNames.

728. Number Ones: given the database rights in the UK and EU, should this be a separate plugin outside core Meep, bundled only for the US, built anyway, or left out? And if it goes ahead, US and UK first?

     **Recommendation:** A separate plugin, not bundled, US and UK first, once you've weighed the rights.

     **Answer:** Dropped for now; consider them for a plugin later.

729. Storage: tab-separated sources in the repo, packed at build time into `.book` files of independent Zstandard frames of about 64 KB, in key order, with stored orderings for other `sort-by=` fields, embedded in `Meep2.Modules`. Zstandard rather than Brotli or GZip?

     **Recommendation:** Yes, Zstandard.

     **Answer:** Agreed: exactly what I had in mind.

730. `LibraryPool`: decompressed blocks (not whole books) and filtered views, dropped a set time after last use, with a memory cap. What time and cap: two minutes and 16 MB by default, set in the daemon's settings?

     **Recommendation:** Two minutes and 16 MB, set in the daemon's settings.

     **Answer:** Agreed.

731. Should books be updatable between Meep releases (`meep library update` fetching signed `.book` files), or only with releases? Only Number Ones and, now and then, Cities would need it.

     **Recommendation:** Only with releases until the first tagged release; then look again.

     **Answer:** Agreed.

732. Should books also be lookup tables in expressions, as `book("ISO 3166")["GB"].Name` and `msg.Text in book("Words")`? It would be another expression feature; the storage above supports it.

     **Recommendation:** Yes, but after the books themselves.

     **Answer:** Yes, build it: an excellent idea.

## Order of work, once answered

1. Items with fields, the merged books, `sort=`, `country=`, `from=`/`to=`, `where=`.
2. The `.book` format, its build step and `LibraryPool`; the existing books moved to it.
3. Generated sequences: Fibonacci, then Primes.
4. System books: Root Certificates with `Verify.Certificate roots=system`, then the word books.
5. Bundled data: Subdivisions, Cities, Rivers, each with its source and licence in `Library/NOTICE.md`.
6. Number Ones, as Q728 decides.

## After your answers

Answered 19 December 2026. In short: books become records, the plan above goes ahead, the charts wait for a plugin, the word books wait, rivers are every river of 100 km or more, cities come from GeoNames, lookups go ahead, and tarot, the I Ching and moon phases join the library (from idea #10 in [ideas.md](ideas.md)). Using `Changed` on the root certificates goes to a session of its own, with [changed-library-handover.md](changed-library-handover.md) as its brief.

- **Q714–Q718, Q720, Q722, Q724, Q729–Q731:** as recommended.
- **Q719:** Fibonacci ends at F(4,786). `index=4787` or more is an error. When Enumerate keeps the count, it wraps to F(0) after F(4,786), and the verb's documentation says so.
- **Q721:** The word books are paused. See [Spelling and grammar APIs](#spelling-and-grammar-apis) for a verb that checks a string instead.
- **Q723:** No root certificate vouches for a Meep peer. `Save` writes PEM bundles. See [Can a pipeline make a root vouch for peers?](#can-a-pipeline-make-a-root-vouch-for-peers) and [How revocations are distributed](#how-revocations-are-distributed).
- **Q725:** Meep recognises Ukraine's and Taiwan's sovereignty over their lands. Crimea, Sevastopol, Donetsk, Luhansk, Zaporizhzhia and Kherson are Ukraine's; `CN-TW` is left out of China's list, and Taiwan's own subdivisions are under `TW`.
- **Q726:** Every named river of 100 km or more.
- **Q727:** GeoNames' cities of 15,000 people or more.
- **Q728:** Dropped; a plugin later, perhaps.
- **Q732:** Built as `library["Book"]`, below.

### Spelling and grammar APIs

| System | Spelling | Grammar |
| --- | --- | --- |
| macOS | `NSSpellChecker` (AppKit): checks a string, suggests corrections, in every language the Mac has | Yes: `checkGrammarOfString:…`, and `checkString:range:types:…` for both at once. Reached from .NET through the Objective-C runtime (`objc_msgSend`), as there's no .NET binding outside Xamarin's |
| Windows | `ISpellChecker` (COM, Windows 8 and later): `Check`, `ComprehensiveCheck`, `Suggest` | None public: Word's grammar checker belongs to Office |
| Linux | No system API; Hunspell (`libhunspell`, or the managed port WeCantSpell.Hunspell) with the dictionaries in `/usr/share/hunspell` where they're installed, as on strawberry, not cranberry | None; LanguageTool (LGPL, Java) runs as a local HTTP server on any system |

So a `Spell` verb could check spelling everywhere Hunspell or the system's checker is, and grammar only on macOS or through a LanguageTool server. Whether AppKit's checker answers a daemon run by launchd with no one logged in is something I'd test before promising it. I've left it as an idea, not a question, until you want it.

### Can a pipeline make a root vouch for peers?

No. I first thought yes, but I was wrong: I looked only at `Save`'s own rules for paths and missed Q321, which makes every `meep.files.*` check refuse a path in Meep's own folder (`~/.meep`, or `MEEP_HOME`) other than `trees`, whatever the pipeline holds. Meep's trust store is `~/.meep/trust`, and its `roots/` are the anchors for `Verify.Certificate` and the daemon's client gate (Q274), so

```
Enumerate "Root Certificates" all=true
    Save "~/.meep/trust/roots/{msg.Thumbprint}.pem" format=pem
```

is refused as it runs, through `~`, an absolute path, `..` or a link. `meep trust` and `Authorise` are the only ways in.

The session that took Q753 (branch `trust-write-guard`, 8566521, not merged) confirmed that and made it stronger: such a path written in full is now refused when the pipeline loads, with its line and column, and the comparison ignores case. Before, a pipeline run before `~/.meep` existed could save into `~/.MEEP/trust/roots` on a Mac, which `meep trust init` would then find and trust. Its questions are Q757–Q760 in `trust-folder-guard.md`.

### How revocations are distributed

There are four channels, and each reaches different software:

- **CRLs.** Each CA publishes a list of the serial numbers it has revoked, at the addresses in its certificates' CRL Distribution Points. Since 2023 Mozilla and Apple require every CA that issues TLS certificates to publish CRLs and disclose their addresses in the CCADB (the CA database the root programs share), which publishes them in its reports. A root can't be revoked by a CRL, since it would be signing its own revocation: a root stops being trusted by being removed from the root stores.
- **OCSP.** A client asks the CA about one certificate at a time. It's fading: Let's Encrypt ended its OCSP service in 2025, and browsers rarely ask.
- **Lists pushed by browsers and systems.** Mozilla's **OneCRL** lists revoked intermediates, as public JSON at `firefox.settings.services.mozilla.com/v1/buckets/security-state/collections/onecrl/records`, by issuer and serial or by subject and key hash. Firefox's **CRLite** covers every leaf certificate in a compressed filter. Chrome's **CRLSets** are a small binary list from Google's updater. Apple's devices fetch revoked intermediates from **valid.apple.com**. Windows downloads Microsoft's **disallowed certificate list** (`disallowedcertstl.cab` from `ctldl.windowsupdate.com`) into its Disallowed store.
- **The machine's own stores.** .NET reads a Disallowed store on every system: Windows' own; on macOS, the certificates whose trust settings say "deny"; on Linux, .NET's own folder, usually empty, since Debian's `ca-certificates` drops distrusted roots from the bundle rather than listing them.

The eMudhra incident shows why this matters. The key that was 4 belonged to an *intermediate*, "EM OV TLS CA - G3C", one of eight whose P-384 private keys were all below 256, made in a faulty key ceremony in April 2025 and reported on 17 October 2026. Firefox and Chrome blocked them that day through OneCRL and CRLSets, Apple and Microsoft within a few days, and the root programs then removed emSign ECC Root CA - G3. But curl, OpenSSL and most other programs read only a bundle of roots and never see the browsers' lists, so they went on trusting the intermediates until their bundles were updated. A book of roots alone wouldn't have shown it; a book of intermediates checked for weak keys, or against OneCRL, would have.

So I'd add, with Q749–Q752:

- **Revoked Certificates**: OneCRL's entries and Microsoft's disallowed list, fetched when a pipeline names the book, with the machine's Disallowed store. Fields: `Source`, `Issuer`, `SerialNumber`, `Subject`, `KeyHash` (SHA-256 of the public key) and `Thumbprint`, as each source gives.
- **`Revoked`** on each item of Root Certificates and of a new **CA Certificates** book (every intermediate Mozilla knows of, from its intermediate preloading list, which carries each one's PEM), true when any of those sources lists it, with `RevokedBy` naming which.
- **A weak-key check** that would have found eMudhra's keys before anyone published one: an elliptic-curve public key equal to *k*·G for a small *k* (eMudhra's needed at most 256 tries), RSA keys under 2,048 bits, keys from Debian's broken OpenSSL of 2008, ROCA's Infineon keys, RSA primes close enough for Fermat's method, and RSA moduli that share a factor across a whole book.

### Lookups

There are no free-standing functions in Meeplang, so rather than `book("…")` the library is a name of its own, `library`, reserved as `msg` and `fam` are, with an index for each book and the book's own index for its items:

```
library["ISO 3166"]["GB"].Name               // United Kingdom of Great Britain and Northern Ireland
library["Countries"][3]                      // the fourth country, as Enumerate's index=3 gives
library["Primes"].Contains(msg.Count)        // whether a number is prime
library["Fibonacci"][100].Value
library["Moon Phases"][msg.Created].Phase    // the moon when the message was made
library["Tarot"].Find("The Tower")?.Number   // null if there's no such card
```

- A book's name must be written as text in the pipeline, so the book and its item type are found when the pipeline loads, and `.Name` above is checked then.
- Each book has a **lookup key**, said in its description: the code for ISO 3166 and Subdivisions, the name for most others. It isn't always the sort key: rivers sort by length and look up by name. A whole number looks up by position instead, as `Enumerate`'s `index=` does. A time looks up Moon Phases.
- `[key]` fails for that message when there's no such item, as a dictionary's index does; `.Find(key)` gives null instead, for `??` and `?.`; `.Contains(key)` says whether it's there; `.Count` is how many items there are (none for a sequence).
- Where two items share a key (two rivers called Colorado), `[key]` gives the first in the book's order (the longer) and `.FindAll(key)` the rest.
- Lookups read through the `LibraryPool`, so `library["Rivers"]["Thames"]` decompresses the block that holds the Thames, found by binary search over the book's index, not the whole book.

### Tarot, the I Ching and moon phases

- **Tarot**: the 78 cards of the Rider–Waite–Smith deck, in its order: the Major Arcana from 0, The Fool, to XXI, The World (Strength VIII, Justice XI), then Wands, Cups, Swords and Pentacles from Ace to King. Fields: `Number`, `Arcana`, `Suit`, `Rank`. Looked up by name.
- **I Ching**: the 64 hexagrams in King Wen's order. Fields: `Number`, `Name` (pinyin), `Chinese`, `English` (the Unicode name), `Symbol` (the hexagram's own character, U+4DC0 onwards), `Lines` (six 0s and 1s from the bottom, 1 for an unbroken line), `Upper` and `Lower` trigrams. Looked up by number or name.
- **Moon Phases**: a generated sequence of new moons, first quarters, full moons and last quarters, worked out from Jean Meeus's *Astronomical Algorithms* (the Moon's and the Sun's longitudes, to within a minute or two between 1900 and 2100). Item 0 is the new moon of 6 January 2000, so `index=-1` is the last quarter before it. Stepping starts at the first phase after the pipeline starts, not in 2000, so `Interval 1d` under it gives the coming phases. Looked up by a time, it gives the moon at that moment: the phase's name of eight (New Moon, Waxing Crescent, … Waning Crescent), `Illumination` (0 to 1) and `Age` (days since the new moon). Q754.

Readings want cards and hexagrams drawn at random without repeats, which Q755 asks about.

## What's built

Built on 19 December 2026, on the branch `library-expansion`:

- **Books of records (Q714, Q715).** `BookItem` and `Book<T>` are in the SDK (`Meep2.SDK.Library`). Enumerate emits the book's own item type, which the loader learns from a new SDK hook, `IEmitsByParameters`, so `msg.Suit` under `Enumerate "Tarot"` is checked at load. ISO 3166 (`Name`, `Code`) and US States (`Name`, `Abbreviation`) are one book each now. A plugin's `[LibraryBook]` can be a list of strings, a list of its own records, or a `Book`.
- **Compressed books (Q729).** Each bundled book is a `.tsv` in `src/Meep2.Modules/Library/`, packed by `tools/Meep2.BookPacker` into a `.book` file of independent Zstandard frames of about 64 KB when `Meep2.Modules` builds, and embedded. Common Passwords goes from 7.4 KB to 4.8 KB. The small books fit in one block each.
- **The pool (Q730).** `LibraryPool` keeps decompressed blocks and each book's key index, drops them two minutes after their last use, and keeps to about 16 MB, least recently used first. The daemon's settings take `library-idle = 2m` and `library-memory = 16MB`.
- **Sorting and filtering (Q716, Q717).** `sort=`, `sort-by=`, `country=`, `from=`, `to=` and `where=` (about `item`), checked and worked out when the pipeline loads; a setting that doesn't fit the book, or leaves nothing, is reported then. The place Enumerate keeps is saved under a name that includes these settings, so changing them starts it again.
- **Fibonacci (Q719)**, by fast doubling, to F(4,786). `index=4787` is the error "Fibonacci ends at F(4,786), the last number with no more than 1,000 digits, so it has no item 4,787."; Enumerate's own count wraps to F(0).
- **Primes (Q720)**: a segmented sieve for stepping, Lucy Hedgehog's count and Cipolla's estimate for `index=`, and Miller–Rabin for `.Contains(n)`. The billionth prime takes about a second here.
- **Lookups (Q732)**: `library['Book'][key]`, `[place]`, `.Find`, `.FindAll`, `.Contains` and `.Count`, checked against the book's items when the pipeline loads; `library` is reserved and highlighted as `msg` is.
- **Tarot, the I Ching and Moon Phases.** Moon Phases' times are within three minutes of the almanac for the four phases the tests check: the new moon of 6 January 2000, the eclipse new moon of 8 April 2024, and the full moons of 18 September 2024 and 14 March 2025.
- **Root Certificates (Q722)**, read from the machine through the pool, with `Revoked` from the machine's own Disallowed store; and **`Save … format=pem`** (Q723), which appends certificates as a bundle.
- **Subdivisions, Cities and Rivers (Q724–Q727)**, built the same day once the sources were downloaded. Subdivisions has 5,045 from Debian's iso-codes, by country and level (`Within` names the one each is part of), with `CN-TW` left out; ISO already lists Crimea, Sevastopol and the four oblasts under Ukraine. Cities has GeoNames' 34,295 places of 15,000 people or more, largest first, which GeoNames also counts as Ukraine's in Crimea and Donetsk; packed, it's 1.4 MB, from 2.8 MB of text. Rivers has 7,011 rivers with an English name and 100 km or more from Wikidata, longest first, including the Thames (334 km), the Mersey (112 km) and the Susquehanna (715 km). Wikidata types the Mersey as a "main stem", not a "river", so the query takes every kind of river. Lengths are Wikidata's, mistakes included: it has the Bian River in Papua at 5,806 km, fourth in the world. A river's countries are Wikidata's too.
- **`sort=shuffled` (Q755)**, built 20 December: a new order for each pass, Fisher–Yates driven by SplitMix64 from the seed and the pass number, so the same seed gives the same orders on any machine and a restart carries on through the same pass. Without `seed=`, one is chosen at random and kept with the pipeline's state. With `all=true`, each message deals the whole book in a new order.
- **Fetched books are untrusted (Q750)**, built 20 December: a book says it's `FromOutside`, and Enumerate tells the loader so through a new SDK hook, `IUntrustedByParameters`, as `[Untrusted]` does for an inflection that always is. No bundled book is; the fetched ones will be.
- **`Audit` (Q752)**, built 20 December, in `src/Meep2.Modules/Auditing/`. It takes anything that carries a certificate (a new SDK interface, `ICarriesCertificate`, which `Certificate` and Root Certificates' items have) and reads the key from the certificate's bytes. The checks are in `verbs.md`. Two differ from the design: shared primes are found as each key arrives, by its greatest common divisor with the product of every earlier modulus, so `across=true` needn't wait for the source to finish; and the small-key check goes to 4,096 rather than further, because working out the table of small keys takes about a second per curve at 65,536 and would be far slower on a Pi. Run over this Mac's roots, it found four expired and four with an exponent below 65,537 (3 for Go Daddy, Starfield and Cisco), and nothing broken.
- **Revoked Certificates and CA Certificates (Q749, Q751)**, built 20 December, in `src/Meep2.Modules/Books/Fetched/`. `FetchedFile` keeps each list's last good copy, Brotli-compressed, in `~/.meep/library` (CCADB's 5.8 MB as 2.0 MB), fetches again after six hours, waits 15 minutes after a failure, and keeps nothing that doesn't read as the list. A book that's missing a list, or using an old copy, says so as a warning when the pipeline loads. Root Certificates' `Revoked` now comes from all three lists. What I found building it:
  - **OneCRL** has 948 entries: 939 by issuer and serial, 9 by subject and key hash. 544 have `enabled: false`. Mozilla doesn't document that flag, and Firefox's client appears not to read it, so Meep counts every entry and keeps the flag as `Enabled`.
  - **Microsoft's list** is a cabinet file holding a signed certificate trust list, served only over HTTP. Meep checks its signature and that the signer was issued by "Microsoft Certificate List CA 2024", whose key is pinned (valid to 2035); the signer's own certificate expired in November, so expiry is ignored, as Windows does for a list signed while it was valid. It names certificates only by hash: 90 by Windows' "signature hash" (the MD5 of the signed part, as I understand it), and 6 newer ones by 48-byte hashes the list doesn't explain, which Meep matches against SHA-384 of both the signed part and the whole certificate. I couldn't check either against a listed certificate, since none was to hand; a wrong guess finds nothing rather than the wrong certificate. Meep reads only a one-block cabinet, which this is; a bigger one is refused with a warning, and the last copy serves.
  - **CCADB** lists 2,503 intermediates. Revoked ones leave it, so eMudhra's aren't there; they're in Revoked Certificates (26 OneCRL entries under emSign's roots).
  - Audited with `Audit across=true` (21 seconds here): nothing broken or weak. Twelve are on OneCRL while still in CCADB, all for timestamping, document signing or Spanish government use (GlobalSign's timestamping and AATL CAs, FNMT's), which Mozilla blocks for TLS. Ten have RSA exponents below 65,537.
- Tests in `tests/Meep2.Tests/Meeplang/LibraryTests.cs`, `AuditTests.cs` and `FetchedBookTests.cs` (samples of the three lists in `tests/Meep2.Tests/Fixtures/Library/`); docs in `verbs.md`, `expressions.md`, `writing-plugins.md` and `codemap.md`.

Where the build differs from the design above:

- **No orderings stored in the file.** The books are small, so `sort-by=` and filters are worked out once at load by reading the book, and the view is held by the Enumerate that uses it; only the key index goes through the pool. `from=` and `to=` read every item rather than skipping blocks.
- **No Baillie–PSW.** Past 2⁶⁴ nothing could say which prime a number is, so Primes looks up by place as far as the ten-billionth prime, and `from=` up to it (252,097,800,623); stepping carries on past it. `.Contains(n)` is exact for any 64-bit number.
- **`country=GB` or `country="JP, KR"`**, since Meeplang has no list literals.
- **`const` can't use `library`** yet: constants are worked out before the library is known.

Not built yet:

- **Chrome's CRLSets and Apple's list** (valid.apple.com), the other two pushed lists: Chrome's is a binary format from Google's updater, Apple's isn't documented.
- **The trust folder guard** (Q753) is on the branch `trust-write-guard`, not merged; the hole it was for had already been closed by Q321.

## More questions

749. Should Meep fetch revocations from outside, OneCRL and Microsoft's disallowed list, when a pipeline names Revoked Certificates (or Root or CA Certificates, for their `Revoked`), keep the last copy compressed in `~/.meep/library/`, fetch again at most every six hours, and use the last copy when it can't? Or only use what the machine already has (its Disallowed store), which would have missed eMudhra on Linux and macOS?

     **Recommendation:** Fetch, with the last copy kept for when the machine is offline.

     **Answer:** As recommended.

750. Items from a fetched book come from outside Meep, as a `Fetch`'s do. Should they carry the same mark (`[Untrusted]`, lineage-holds.md), so they can't choose a file or a host unless the line's `@trust` says so?

     **Recommendation:** Yes. A pipeline that saves a PEM bundle named by its own text is unaffected.

     **Answer:** Yes.

751. A **CA Certificates** book of every intermediate Mozilla knows of, fetched from its intermediate preloading list as Q749 fetches OneCRL? It's a few thousand certificates, a few MB.

     **Recommendation:** Yes. eMudhra's keys were on intermediates.

     **Answer:** Yes.

752. The weak-key check: a new verb, `Audit`, that takes certificates (or keys) and emits a finding for each weakness, as in `Enumerate "CA Certificates" all=true` → `Audit` → `WriteLine`? Or an inflection of `Verify`, which marks messages as verified rather than reporting? Shared factors need the whole book at once, so that one would be `Audit … across=true`, holding moduli until the source is done.

     **Recommendation:** A verb of its own, `Audit`, after the books.

     **Answer:** An `Audit` verb as recommended.

753. Should pipelines be refused writing into Meep's trust folder (`~/.meep/trust`, or wherever the daemon's home is) by any verb (`Save`, `Record`, `Zip`, a script), whatever permissions they hold, leaving `meep trust` and `Authorise` as the only ways in? It's a fix on its own, so I'd do it on a branch of its own.

     **Recommendation:** Yes, refuse it, on its own branch. I've offered a session for it.

     **Answer:** Yes, refuse it.

754. Moon Phases numbered from the new moon of 6 January 2000, stepping from the next phase after the pipeline starts, and looked up by time. Is that the shape you want, or would you rather have one item a day (the moon at noon, say)?

     **Recommendation:** The principal phases, with the lookup for any moment.

     **Answer:** As recommended.

755. For readings: `sort=shuffled` on a bundled book, a new random order for each pass, so stepping draws cards without repeats until the deck is used up, then shuffles again? With `seed=` for the same order every time, for tests.

     **Recommendation:** Yes, with `seed=`.

     **Answer:** Yes, with the seed as an optional parameter.

756. The name `library` becomes reserved, as `msg` and `fam` are, so a constant can't be called that. Is `library` right, or would you prefer `books`?

     **Recommendation:** `library`.

     **Answer:** `library` is fine.
