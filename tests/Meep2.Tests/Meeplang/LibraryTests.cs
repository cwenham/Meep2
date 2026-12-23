using System.Security.Cryptography.X509Certificates;
using Meep2.Codec.Books;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Modules.Books;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>The library's books: packed books, the pool, sequences, sorting and filtering, and lookups (library-expansion.md).</summary>
public sealed class LibraryTests
{
    private static async Task<List<T>> Items<T>(string pipeline)
    {
        var run = await TestRun.Start(pipeline);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Select(e => e.Error)).IsEmpty();
        return [.. run.At("Sink").Cast<T>()];
    }

    private static async Task<string> LoadProblems(string pipeline) => (await TestRun.Start(pipeline, run: false)).Diagnostics;

    // A book file, packed and read back.

    [Test]
    public async Task A_packed_book_reads_back_every_kind_of_field_across_blocks()
    {
        var header = new BookHeader
        {
            Name = "Things",
            Fields = [new("Name", BookFieldKind.Text), new("Size", BookFieldKind.Integer), new("Weight", BookFieldKind.Number), new("Made", BookFieldKind.Date), new("Tags", BookFieldKind.TextList), new("Big", BookFieldKind.Boolean)],
            TextField = "Name",
            KeyFields = ["Name"],
        };
        var rows = Enumerable.Range(0, 20_000)
            .Select(i => new object?[] { $"thing {i}", (long)i - 5, i * 0.5, new DateOnly(2000, 1, 1).AddDays(i), i % 3 == 0 ? null : new[] { "a", $"t{i}" }, i % 2 == 0 })
            .ToList();
        using var memory = new MemoryStream();
        BookFile.Write(memory, header, rows);
        var bytes = memory.ToArray();

        var file = BookFile.Open(() => new MemoryStream(bytes));
        await Assert.That(file.Header.Count).IsEqualTo(20_000L);
        await Assert.That(file.Blocks.Count).IsGreaterThan(1);
        var last = file.ReadBlock(file.BlockOf(19_999))[^1];
        await Assert.That(last[0]).IsEqualTo("thing 19999");
        await Assert.That(last[1]).IsEqualTo(19_994L);
        await Assert.That(last[2]).IsEqualTo(9999.5);
        await Assert.That(last[3]).IsEqualTo(new DateOnly(2000, 1, 1).AddDays(19_999));
        await Assert.That((string[])last[4]!).IsEquivalentTo(["a", "t19999"]);
        await Assert.That((bool)last[5]!).IsFalse();
        await Assert.That(file.ReadBlock(0)[0][4]).IsNull();
    }

    [Test]
    public async Task A_book_source_says_what_its_fields_are()
    {
        var (header, rows) = BookSource.Read(new StringReader("# name: Rivers\n# keys: Name\n# order: Length descending\nName\tLength:integer\tCountries:list\nDanube\t2850\tDE|AT|HU\nThames\t346\tGB\n"));

        await Assert.That(header.Name).IsEqualTo("Rivers");
        await Assert.That(header.OrderField).IsEqualTo("Length");
        await Assert.That(header.OrderDescending).IsTrue();
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That((string[])rows[0][2]!).IsEquivalentTo(["DE", "AT", "HU"]);
        await Assert.That(() => BookSource.Read(new StringReader("# name: X\nLength:integer\nlong\n"))).Throws<FormatException>().WithMessage("Line 3: Length should be a Integer, and 'long' isn't one.");
    }

    // The pool.

    [Test]
    public async Task The_pool_lets_go_of_what_has_been_idle_and_keeps_to_its_size()
    {
        var time = new FakeTime();
        using var pool = new LibraryPool(time, TimeSpan.FromMinutes(2), maxBytes: 100);
        var made = 0;
        string Make(string key) => pool.Get(key, () => { made++; return (key, 40L); });

        Make("a");
        Make("a");
        await Assert.That(made).IsEqualTo(1);
        time.Advance(TimeSpan.FromMinutes(1));
        Make("b");
        Make("c");
        await Assert.That(pool.Count).IsEqualTo(2); // a was least recently used, and 120 bytes is over 100
        time.Advance(TimeSpan.FromMinutes(3));
        pool.Sweep();
        await Assert.That(pool.Count).IsEqualTo(0);
        await Assert.That(pool.Bytes).IsEqualTo(0L);
    }

    // Fibonacci.

    [Test]
    public async Task Fibonacci_counts_from_zero_and_ends_at_the_last_number_of_a_thousand_digits()
    {
        var fibonacci = FibonacciBook.Instance;
        await Assert.That(fibonacci.ItemsFrom(0).Take(11).Select(i => i.Text)).IsEquivalentTo(["0", "1", "1", "2", "3", "5", "8", "13", "21", "34", "55"]);
        await Assert.That(fibonacci[4786].Text.Length).IsEqualTo(1000);
        await Assert.That(fibonacci[90].Text).IsEqualTo("2880067194370816120");
        await Assert.That(fibonacci.Wraps).IsTrue();
        await Assert.That(() => fibonacci[4787]).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task An_index_past_the_end_of_Fibonacci_is_an_error()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=1
                Enumerate "Fibonacci" index=4787
                    Sink
            """);

        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error)
            .IsEqualTo("Fibonacci ends at F(4,786), the last number with no more than 1,000 digits, so it has no item 4,787.");
    }

    // Primes.

    [Test]
    [NotInParallel] // heavy on the CPU, so kept from slowing tests that time themselves
    public async Task Primes_are_worked_out_by_place_and_by_stepping()
    {
        var primes = PrimeBook.Instance;
        await Assert.That(primes.ItemsFrom(0).Take(10).Select(i => i.Text)).IsEquivalentTo(["2", "3", "5", "7", "11", "13", "17", "19", "23", "29"]);
        await Assert.That(primes[999].Value).IsEqualTo(7919L);
        await Assert.That(primes[9_999_999].Value).IsEqualTo(179_424_673L);
        await Assert.That(PrimeBook.CountUpTo(1_000_000)).IsEqualTo(78_498L);
        await Assert.That(PrimeBook.CountUpTo(100_000_000)).IsEqualTo(5_761_455L);

        // Across the end of the sieving primes, and from one segment to the next.
        var stepped = primes.ItemsFrom(82_020).Take(40_000).Cast<PrimeNumber>().ToList();
        await Assert.That(stepped.All(p => PrimeBook.IsPrime(p.Value))).IsTrue();
        await Assert.That(stepped.Zip(stepped.Skip(1)).All(pair => Enumerable.Range(1, (int)(pair.Second.Value - pair.First.Value - 1)).All(gap => !PrimeBook.IsPrime(pair.First.Value + gap)))).IsTrue();
        await Assert.That(primes[stepped[^1].Index].Value).IsEqualTo(stepped[^1].Value);
    }

    [Test]
    [NotInParallel] // heavy on the CPU, so kept from slowing tests that time themselves
    public async Task The_billionth_prime_is_found_directly()
    {
        await Assert.That(PrimeBook.Instance[999_999_999].Value).IsEqualTo(22_801_763_489L);
    }

    [Test]
    public async Task Primality_is_exact_for_64_bit_numbers()
    {
        await Assert.That(PrimeBook.IsPrime(2)).IsTrue();
        await Assert.That(PrimeBook.IsPrime(1)).IsFalse();
        await Assert.That(PrimeBook.IsPrime(3_215_031_751)).IsFalse(); // a strong pseudoprime to bases 2, 3, 5 and 7
        await Assert.That(PrimeBook.IsPrime(9_223_372_036_854_775_783)).IsTrue(); // the largest prime below 2^63
        await Assert.That(PrimeBook.IsPrime(9_223_372_036_854_775_807)).IsFalse();
    }

    [Test]
    public async Task Primes_can_start_from_a_number()
    {
        var items = await Items<PrimeNumber>("""
            Interval 1ms count=3
                Enumerate "Primes" from=100
                    Sink
            """);

        await Assert.That(items.Select(p => p.Value)).IsEquivalentTo([101L, 103, 107]);
        await Assert.That(items[0].Index).IsEqualTo(25L);
    }

    // Moon phases.

    [Test]
    [Arguments(0L, "New Moon", "2000-01-06 18:14")]
    [Arguments(1246L, "Full Moon", "2025-03-14 06:55")] // a total lunar eclipse
    [Arguments(1222L, "Full Moon", "2024-09-18 02:34")] // a partial lunar eclipse
    [Arguments(1200L, "New Moon", "2024-04-08 18:21")] // the total solar eclipse over North America
    public async Task Moon_phases_fall_within_a_few_minutes_of_the_almanac(long place, string phase, string when)
    {
        var moon = (MoonPhase)MoonPhaseBook.Instance.ItemAt(place);
        var expected = DateTime.SpecifyKind(DateTime.Parse(when, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

        await Assert.That(moon.Phase).IsEqualTo(phase);
        await Assert.That(Math.Abs((moon.Time - expected).TotalMinutes)).IsLessThan(3.0);
    }

    [Test]
    public async Task The_moon_at_any_time_has_one_of_eight_phases()
    {
        var moon = MoonPhaseBook.Instance;
        var full = moon[new DateTime(2025, 3, 14, 6, 55, 0, DateTimeKind.Utc)];
        var crescent = moon[new DateTime(2024, 4, 11, 0, 0, 0, DateTimeKind.Utc)];

        await Assert.That(full.Phase).IsEqualTo("Full Moon");
        await Assert.That(full.Illumination).IsGreaterThan(0.99);
        await Assert.That(full.Age).IsGreaterThan(14.0).And.IsLessThan(15.5);
        await Assert.That(crescent.Phase).IsEqualTo("Waxing Crescent");
        await Assert.That(crescent.Index).IsEqualTo(1200L); // the new moon before it
    }

    [Test]
    public async Task Counting_by_itself_Moon_Phases_starts_at_the_next_phase()
    {
        var items = await Items<MoonPhase>("""
            Interval 1ms count=2
                Enumerate "Moon Phases"
                    Sink
            """);

        await Assert.That(items[0].Time).IsGreaterThan(DateTime.UtcNow.AddMinutes(-1));
        await Assert.That(items[0].Time).IsLessThan(DateTime.UtcNow.AddDays(8));
        await Assert.That(items[1].Index).IsEqualTo(items[0].Index + 1);
    }

    // Tarot and the I Ching.

    [Test]
    public async Task Tarot_and_the_I_Ching_are_in_their_traditional_orders()
    {
        var tarot = Library.Tarot;
        var iching = Library.IChing;

        await Assert.That(tarot.Count).IsEqualTo(78L);
        await Assert.That(tarot[0].Name).IsEqualTo("The Fool");
        await Assert.That(tarot["strength"].Number).IsEqualTo(8L);
        await Assert.That(tarot["Queen of Cups"].Suit).IsEqualTo("Cups");
        await Assert.That(iching.Count).IsEqualTo(64L);
        await Assert.That(iching[62].Name).IsEqualTo("Jì Jì");
        await Assert.That(iching["未濟"].Lines).IsEqualTo("010101");
        await Assert.That(iching["The Creative Heaven"].Symbol).IsEqualTo("䷀");
        await Assert.That(iching[2].Upper).IsEqualTo("Water");
        await Assert.That(iching[2].Lower).IsEqualTo("Thunder");
    }

    // Sorting and filtering.

    [Test]
    public async Task Where_keeps_the_items_a_condition_is_true_for_and_counts_within_them()
    {
        var items = await Items<TarotCard>("""
            Interval 1ms count=15
                Enumerate "Tarot" where=item.Suit == 'Cups'
                    Sink
            """);

        await Assert.That(items.Select(c => c.Name).Take(2)).IsEquivalentTo(["Ace of Cups", "Two of Cups"]);
        await Assert.That(items[14].Name).IsEqualTo("Ace of Cups"); // 14 cups, then round again
    }

    [Test]
    public async Task Sort_and_bounds_use_the_books_own_field_or_sort_by()
    {
        var bounded = await Items<Hexagram>("""
            Interval 1ms count=1
                Enumerate "I Ching" from=60 sort=descending all=true
                    Sink
            """);
        var byName = await Items<BookItem>("""
            Interval 1ms count=2
                Enumerate "Countries" sort=descending
                    Sink
            """);

        await Assert.That(bounded.Select(h => h.Number)).IsEquivalentTo([64L, 63, 62, 61, 60], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(byName.Select(c => c.Text)).IsEquivalentTo(["Zimbabwe", "Zambia"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Settings_that_dont_fit_the_book_are_reported_when_the_pipeline_loads()
    {
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Tarot" country=GB
            """)).Contains("Enumerate can't choose Tarot's items by country: they have none.");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Primes" sort=ascending
            """)).Contains("Enumerate can't sort Primes, which has no end.");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Primes" all=true
            """)).Contains("Enumerate can't bring out all of Primes, which has no end.");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Tarot" where=item.Suit == 'Swans'
            """)).Contains("Enumerate leaves nothing of Tarot with these filters.");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Tarot" where=item.Suite == 'Cups'
            """)).Contains("Suite");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Tarot" where=msg.Count > 1
            """)).Contains("so it reads item, not msg");
    }

    // Typed items.

    [Test]
    public async Task Enumerate_emits_the_books_own_items_so_their_fields_are_checked_when_the_pipeline_loads()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=1
                Enumerate "Tarot" index=16
                    WriteLine "{msg.Name} is {msg.Arcana} number {msg.Number}"
            """);
        var wrong = await LoadProblems("""
            Interval 1ms count=1
                Enumerate "Tarot"
                    WriteLine "{msg.Colour}"
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.Output.ToString()).IsEqualTo("The Tower is Major number 16\n");
        await Assert.That(wrong).Contains("Colour");
    }

    // Lookups.

    [Test]
    public async Task Books_are_looked_up_in_expressions()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=3 count-start=6
                WriteLine "{library['ISO 3166']['GB'].Name}; {library['Countries'][0]}; {library['Primes'].Contains(msg.Count)}; {library['Fibonacci'][msg.Count].Value}; {library['Tarot'].Find('The Swan')?.Number ?? -1}"
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.Output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)).IsEquivalentTo([
            "United Kingdom of Great Britain and Northern Ireland; Afghanistan; False; 8; -1",
            "United Kingdom of Great Britain and Northern Ireland; Afghanistan; True; 13; -1",
            "United Kingdom of Great Britain and Northern Ireland; Afghanistan; False; 21; -1",
        ]);
    }

    [Test]
    public async Task A_lookup_is_checked_against_the_books_items_when_the_pipeline_loads()
    {
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                WriteLine "{library['ISO 3166']['GB'].Nmae}"
            """)).Contains("Nmae");
        await Assert.That(await LoadProblems("""
            Interval 1ms count=1
                WriteLine "{library['Countrys'][0]}"
            """)).Contains("There's no book called Countrys in the library. Did you mean 'Countries'?");
        await Assert.That(await LoadProblems("""
            const library = 3
            Interval 1ms count=1
            """)).Contains("library is reserved");
    }

    [Test]
    public async Task A_missing_key_fails_for_that_message()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=1 payload="ZZ"
                Enumerate "Reindeer" index=library['ISO 3166'][msg.Payload].Index
                    Sink
            """);

        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Single().Error).Contains("There's nothing called ZZ in ISO 3166.");
    }

    // Root certificates, and saving them as PEM.

    [Test]
    public async Task Root_certificates_are_read_from_the_machine_and_saved_as_a_PEM_bundle()
    {
        var folder = Directory.CreateTempSubdirectory("meep-roots-");
        try
        {
            var bundle = Path.Combine(folder.FullName, "roots.pem");
            var run = await TestRun.Start($$"""
                Interval 1ms count=1
                    Enumerate "Root Certificates" index=0
                        Save "{{bundle}}" format=pem
                        Sink
                """);

            // The tests don't fetch revocation lists, so the book warns that it has only the machine's own.
            await Assert.That(run.Diagnostics).DoesNotContain("error");
            var root = run.At("Sink").OfType<RootCertificate>().Single();
            using var saved = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(bundle));
            await Assert.That(root.Book).IsEqualTo("Root Certificates");
            await Assert.That(saved.Subject).IsEqualTo(root.Subject);
            await Assert.That(Library.RootCertificates[root.Thumbprint].Subject).IsEqualTo(root.Subject);
            await Assert.That(root.ToCertificate().Thumbprint).IsEqualTo(root.Thumbprint);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // Subdivisions, cities and rivers.

    [Test]
    public async Task Subdivisions_follow_ISO_but_count_Crimea_as_Ukraines_and_Taiwan_as_its_own()
    {
        var subdivisions = Library.Subdivisions;

        await Assert.That(subdivisions["UA-43"].Country).IsEqualTo("UA");
        await Assert.That(subdivisions["UA-40"].Name).IsEqualTo("Sevastopol");
        await Assert.That(subdivisions.Find("CN-TW")).IsNull();
        await Assert.That(subdivisions.FindAll("Kent").Any(s => s.Code == "GB-KEN" && s.Within == "GB-ENG" && s.Level == 2)).IsTrue();
        await Assert.That(subdivisions["JP-13"].Name).IsEqualTo("Tokyo");
    }

    [Test]
    [NotInParallel] // heavy on the CPU, so kept from slowing tests that time themselves
    public async Task Cities_and_rivers_are_largest_first_and_chosen_by_country_and_size()
    {
        var japan = await Items<City>("""
            Interval 1ms count=2
                Enumerate "Cities" country=JP
                    Sink
            """);
        var british = await Items<River>("""
            Interval 1ms count=1
                Enumerate "Rivers" country=GB from=100 to=120 all=true
                    Sink @buffer=100
            """);

        await Assert.That(japan.Select(c => c.Name)).IsEquivalentTo(["Tokyo", "Yokohama"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(british.Select(r => r.Name)).Contains("River Mersey");
        await Assert.That(british.All(r => r.Length is >= 100 and <= 120 && r.Countries.Contains("GB"))).IsTrue();
        await Assert.That(british.Zip(british.Skip(1)).All(pair => pair.First.Length >= pair.Second.Length)).IsTrue();
        await Assert.That(Library.Rivers["River Thames"].Length).IsEqualTo(334.0);
        await Assert.That(Library.Rivers["Danube"].Countries.Count).IsGreaterThan(5);
        await Assert.That(Library.Rivers.FindAll("Colorado River").Count).IsGreaterThan(1);
        await Assert.That(Library.Cities["Sao Paulo"].Country).IsEqualTo("BR");
    }

    // Shuffled books (Q755) and fetched ones (Q750).

    [Test]
    public async Task Shuffled_draws_every_card_once_a_pass_and_a_seed_repeats_the_orders()
    {
        const string Draw = """
            Interval 1ms count=156
                Enumerate "Tarot" sort=shuffled seed=7
                    Sink @buffer=200
            """;
        var first = await Items<TarotCard>(Draw);
        var again = await Items<TarotCard>(Draw);
        var other = await Items<TarotCard>(Draw.Replace("seed=7", "seed=8", StringComparison.Ordinal));

        await Assert.That(first.Count).IsEqualTo(156);
        await Assert.That(first.Take(78).Select(c => c.Name).Distinct().Count()).IsEqualTo(78);
        await Assert.That(first.Skip(78).Select(c => c.Name).Distinct().Count()).IsEqualTo(78);
        await Assert.That(first.Take(78).Select(c => c.Name).SequenceEqual(first.Skip(78).Select(c => c.Name))).IsFalse();
        await Assert.That(first.Take(78).Select(c => c.Name).SequenceEqual(Library.Tarot.ItemsFrom(0).Select(c => c.Text))).IsFalse();
        await Assert.That(again.Select(c => c.Name)).IsEquivalentTo(first.Select(c => c.Name), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(other.Select(c => c.Name).SequenceEqual(first.Select(c => c.Name))).IsFalse();
    }

    [Test]
    public async Task Shuffled_all_deals_the_whole_deck_in_a_new_order_each_time()
    {
        var dealt = await Items<Hexagram>("""
            Interval 1ms count=2
                Enumerate "I Ching" all=true sort=shuffled seed=1
                    Sink @buffer=200
            """);

        await Assert.That(dealt.Count).IsEqualTo(128);
        await Assert.That(dealt.Take(64).Select(h => h.Number).Order()).IsEquivalentTo(Enumerable.Range(1, 64).Select(n => (long)n), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(dealt.Take(64).Select(h => h.Number).SequenceEqual(dealt.Skip(64).Select(h => h.Number))).IsFalse();
    }

    [Test]
    public async Task Shuffling_is_refused_where_it_cant_work()
    {
        await Assert.That(await LoadProblems("Interval 1s\n    Enumerate \"Tarot\" seed=3\n        WriteLine")).Contains("takes seed= only with sort=shuffled");
        await Assert.That(await LoadProblems("Interval 1s\n    Enumerate \"Primes\" sort=shuffled\n        WriteLine")).Contains("can't shuffle Primes, which has no end");
        await Assert.That(await LoadProblems("Interval 1s\n    Enumerate \"Tarot\" sort=shuffled sort-by=\"Number\"\n        WriteLine")).Contains("sort=shuffled takes no sort-by=");
    }

    [Test]
    public async Task A_fetched_books_items_cant_choose_a_file_but_can_trigger_one_written_in_full()
    {
        using var folder = new TemporaryFolder();

        var run = await TestRun.Start($$"""
            Interval 1ms count=1
                Enumerate "Fetched Names"
                    Save "{{folder.Path}}/chosen-{msg.Text}.txt"
                        Sink as Refusals @errors
                    Save "{{folder.Path}}/written.txt"
                        Sink as WrittenErrors @errors
            Interval 1ms count=1
                Enumerate "Reindeer"
                    Save "{{folder.Path}}/bundled-{msg.Text}.txt"
                        Sink as BundledErrors @errors
            Interval 1ms count=1
                Enumerate "Fetched Names" @trust=all
                    Save "{{folder.Path}}/trusted-{msg.Text}.txt"
                        Sink as TrustedErrors @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "chosen-alpha.txt"))).IsFalse();
        await Assert.That(run.At("Refusals")).IsNotEmpty();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "written.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "bundled-Dasher.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "trusted-alpha.txt"))).IsTrue();
    }

    // Plugins' books.

    [Test]
    public async Task A_book_of_records_joins_the_library_with_its_fields()
    {
        var registry = new ModuleRegistry().AddAssembly(typeof(Enumerate).Assembly)
            .AddBook(new ListBook<UsState>("Capitals", [new UsState { Text = "Albany", Abbreviation = "NY" }, new UsState { Text = "Austin", Abbreviation = "TX" }], keyFields: ["Abbreviation"]));

        await Assert.That(registry.TryGetBook("capitals", out var book)).IsTrue();
        await Assert.That(((Book<UsState>)book!)["TX"].Name).IsEqualTo("Austin");
        await Assert.That(((Book<UsState>)book!)["TX"].Index).IsEqualTo(1L);
    }
}
