using System.Collections.Concurrent;
using System.Text;
using Meep2.Modules.Books;
using Meep2.SDK.Library;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// The books that come with Meep, for <see cref="Enumerate"/> and for lookups in expressions
/// (<c>library["Book"][key]</c>): common texts for testing, security audits and quick jobs, sequences worked out as
/// they're wanted, and what the machine itself holds (library-expansion.md). Each is read the first time a pipeline
/// names it.
/// </summary>
/// <remarks>
/// The bundled books are kept as tab-separated text in <c>Library/*.tsv</c>, packed into compressed <c>.book</c> files
/// as this assembly builds, and read a block at a time through the <see cref="LibraryPool"/> (Q729, Q730).
/// </remarks>
public static class Library
{
    private static readonly ConcurrentDictionary<string, Book> s_books = new(StringComparer.Ordinal);

    /// <summary>Six paragraphs of Lorem Ipsum, for testing how text is shown.</summary>
    [LibraryBook("Lorem Ipsum")]
    public static Book<BookItem> LoremIpsum => Packed<BookItem>("LoremIpsum");

    /// <summary>
    /// The 1,000 most common passwords, from Daniel Miessler's SecLists (MIT License), for security audits and
    /// password policies. See <c>Library/NOTICE.md</c>.
    /// </summary>
    [LibraryBook("Common Passwords")]
    public static Book<BookItem> CommonPasswords => Packed<BookItem>("CommonPasswords");

    /// <summary>The 1,000 most common last names in the US, for test data and finding accounts in security audits.</summary>
    [LibraryBook("Common Last Names")]
    public static Book<BookItem> CommonLastNames => Packed<BookItem>("CommonLastNames");

    /// <summary>
    /// The world's countries (Q167, Q170): the original Meep's 196 politically recognised countries, and Palestine, in
    /// alphabetical order. For territories too, and their codes, see <see cref="Iso3166"/>.
    /// </summary>
    [LibraryBook("Countries")]
    public static Book<BookItem> Countries => Packed<BookItem>("Countries");

    /// <summary>
    /// The ISO 3166-1 list of countries and territories (249), by their English short names, such as "Bolivia,
    /// Plurinational State of", in ISO's order, with their two-letter codes, which they're looked up by (Q715).
    /// </summary>
    [LibraryBook("ISO 3166")]
    public static Book<Iso3166Country> Iso3166 => Packed<Iso3166Country>("Iso3166");

    /// <summary>
    /// The 50 US states, then the District of Columbia and the five inhabited territories, with their postal
    /// abbreviations, which they're looked up by (Q715).
    /// </summary>
    [LibraryBook("US States")]
    public static Book<UsState> USStates => Packed<UsState>("USStates");

    /// <summary>
    /// The subdivisions of every country in ISO 3166-2 (states, counties, prefectures, oblasts…), with their codes,
    /// types and parents, by country and level. Crimea and Sevastopol are Ukraine's, and Taiwan's are its own (Q725).
    /// </summary>
    [LibraryBook("Subdivisions")]
    public static Book<Subdivision> Subdivisions => Packed<Subdivision>("Subdivisions");

    /// <summary>The world's cities and towns of 15,000 people or more, largest first, from GeoNames (Q727).</summary>
    [LibraryBook("Cities")]
    public static Book<City> Cities => Packed<City>("Cities");

    /// <summary>The world's rivers of 100 km or more, longest first, from Wikidata (Q726).</summary>
    [LibraryBook("Rivers")]
    public static Book<River> Rivers => Packed<River>("Rivers");

    /// <summary>Santa's eight reindeer, handy as test account names.</summary>
    [LibraryBook("Reindeer")]
    public static Book<BookItem> Reindeer => Packed<BookItem>("Reindeer");

    /// <summary>The 78 cards of the Rider–Waite–Smith tarot deck, in its order, looked up by name.</summary>
    [LibraryBook("Tarot")]
    public static Book<TarotCard> Tarot => Packed<TarotCard>("Tarot");

    /// <summary>The 64 hexagrams of the I Ching, in King Wen's order, looked up by name in pinyin, Chinese or English.</summary>
    [LibraryBook("I Ching")]
    public static Book<Hexagram> IChing => Packed<Hexagram>("IChing");

    /// <summary>The names of the text encodings this machine's .NET knows, such as <c>utf-8</c>.</summary>
    [LibraryBook("Encodings")]
    public static Book<BookItem> Encodings =>
        (Book<BookItem>)s_books.GetOrAdd("Encodings", _ => ListBook.Of("Encodings", Encoding.GetEncodings().Select(e => e.Name)));

    /// <summary>The Fibonacci sequence, F(0) to F(4,786), the last with no more than 1,000 digits (Q719).</summary>
    [LibraryBook("Fibonacci")]
    public static FibonacciBook Fibonacci => FibonacciBook.Instance;

    /// <summary>The prime numbers, worked out as they're wanted (Q720).</summary>
    [LibraryBook("Primes")]
    public static PrimeBook Primes => PrimeBook.Instance;

    /// <summary>The Moon's principal phases, from the new moon of 6 January 2000, and the Moon at any time (Q754).</summary>
    [LibraryBook("Moon Phases")]
    public static MoonPhaseBook MoonPhases => MoonPhaseBook.Instance;

    /// <summary>The root certificates this machine trusts, for audits; never used to vouch for anyone (Q722, Q723).</summary>
    [LibraryBook("Root Certificates")]
    public static RootCertificateBook RootCertificates => RootCertificateBook.Instance;

    /// <summary>
    /// Every certificate a revocation list says not to trust: the machine's own, Mozilla's OneCRL and Microsoft's
    /// disallowed list, the last two fetched and kept for six hours (Q749). Marked as fetched from outside (Q750).
    /// </summary>
    [LibraryBook("Revoked Certificates")]
    public static RevokedCertificateBook RevokedCertificates => RevokedCertificateBook.Instance;

    /// <summary>
    /// Every intermediate CA certificate disclosed to CCADB, fetched and kept for six hours, with <c>Revoked</c> from
    /// Revoked Certificates (Q751). Marked as fetched from outside (Q750).
    /// </summary>
    [LibraryBook("CA Certificates")]
    public static CaCertificateBook CaCertificates => CaCertificateBook.Instance;

    private static Book<T> Packed<T>(string file)
        where T : BookItem =>
        (Book<T>)s_books.GetOrAdd(file, static name => PackedBook<T>.Embedded($"Meep2.Modules.Library.{name}.book"));
}
