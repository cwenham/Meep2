using Meep2.SDK.Library;
using Meep2.SDK.Tables;
using Meep2.SDK.Numbers;

namespace Meep2.Modules.Books;

/// <summary>A country or territory in ISO 3166-1, from the ISO 3166 book.</summary>
[Table("Iso3166Countries")]
public sealed record Iso3166Country : BookItem
{
    /// <summary>ISO's English short name, such as "Korea, Republic of": the item's text.</summary>
    public string Name => Text;

    /// <summary>Its two-letter code, such as <c>KR</c>, which it's looked up by.</summary>
    public string Code { get; init; } = "";
}

/// <summary>A US state, the District of Columbia or an inhabited territory, from the US States book.</summary>
[Table("UsStates")]
public sealed record UsState : BookItem
{
    /// <summary>Its name: the item's text.</summary>
    public string Name => Text;

    /// <summary>Its postal abbreviation, such as <c>NY</c>, which it's looked up by.</summary>
    public string Abbreviation { get; init; } = "";
}

/// <summary>A card of the Rider–Waite–Smith tarot deck, from the Tarot book.</summary>
[Table("TarotCards")]
public sealed record TarotCard : BookItem
{
    /// <summary>Its name, such as "The Tower" or "Three of Cups": the item's text, which it's looked up by.</summary>
    public string Name => Text;

    /// <summary>
    /// Its number: 0 to 21 in the Major Arcana, as The Fool is 0 and The World XXI; 1 to 14 in a suit, Ace to King.
    /// </summary>
    public long Number { get; init; }

    /// <summary><c>Major</c> or <c>Minor</c>.</summary>
    public string Arcana { get; init; } = "";

    /// <summary>Its suit: <c>Wands</c>, <c>Cups</c>, <c>Swords</c> or <c>Pentacles</c>, or null in the Major Arcana.</summary>
    public string? Suit { get; init; }

    /// <summary>Its rank in a suit, such as <c>Ace</c>, <c>Seven</c> or <c>Queen</c>, or null in the Major Arcana.</summary>
    public string? Rank { get; init; }
}

/// <summary>A hexagram of the I Ching, in King Wen's order, from the I Ching book.</summary>
[Table("Hexagrams")]
public sealed record Hexagram : BookItem
{
    /// <summary>Its name in pinyin, such as Qián: the item's text.</summary>
    public string Name => Text;

    /// <summary>Its number in King Wen's order, from 1.</summary>
    public long Number { get; init; }

    /// <summary>Its name in Chinese characters, such as 乾.</summary>
    public string Chinese { get; init; } = "";

    /// <summary>Its name in English, as Unicode gives it, such as "The Creative Heaven".</summary>
    public string English { get; init; } = "";

    /// <summary>The hexagram's own character, from U+4DC0 on, such as ䷀.</summary>
    public string Symbol { get; init; } = "";

    /// <summary>Its six lines from the bottom up, 1 for an unbroken (yang) line and 0 for a broken (yin) one.</summary>
    public string Lines { get; init; } = "";

    /// <summary>The trigram of its top three lines, such as Heaven.</summary>
    public string Upper { get; init; } = "";

    /// <summary>The trigram of its bottom three lines.</summary>
    public string Lower { get; init; } = "";
}

/// <summary>A number of the Fibonacci sequence, from F(0) = 0 to F(4,786), the last with no more than 1,000 digits (Q719).</summary>
[Table("FibonacciNumbers")]
public sealed record FibonacciNumber : BookItem
{
    /// <summary>The number, which is also its <see cref="BookItem.Text"/> in digits; its place is <see cref="BookItem.Index"/>.</summary>
    public BigDecimal Value { get; init; }
}

/// <summary>A prime number, from the Primes book: item 0 is 2.</summary>
[Table("PrimeNumbers")]
public sealed record PrimeNumber : BookItem
{
    /// <summary>The prime, which is also its <see cref="BookItem.Text"/> in digits.</summary>
    public long Value { get; init; }
}

/// <summary>
/// The Moon at a moment, from the Moon Phases book: one of its principal phases (new, first quarter, full or last
/// quarter) as Enumerate gives them, or the Moon at any time, as <c>library["Moon Phases"][time]</c> gives it.
/// </summary>
[Table("MoonPhases")]
public sealed record MoonPhase : BookItem
{
    /// <summary>
    /// The phase: New Moon, First Quarter, Full Moon or Last Quarter for a principal phase; at another time, one of those
    /// or Waxing Crescent, Waxing Gibbous, Waning Gibbous or Waning Crescent. Also the item's text.
    /// </summary>
    public string Phase => Text;

    /// <summary>When, in UTC: the moment of the principal phase, or the time asked about.</summary>
    public DateTime Time { get; init; }

    /// <summary>How much of the Moon's face is lit, from 0 (new) to 1 (full).</summary>
    public double Illumination { get; init; }

    /// <summary>Days since the last new moon.</summary>
    public double Age { get; init; }

    /// <summary>The Moon's elongation from the Sun, in degrees from 0 to 360: 0 is new, 90 first quarter, 180 full.</summary>
    public double Elongation { get; init; }
}

/// <summary>A subdivision of a country in ISO 3166-2, such as a state, county, prefecture or oblast, from the Subdivisions book.</summary>
[Table("Subdivisions")]
public sealed record Subdivision : BookItem
{
    /// <summary>Its name, as ISO gives it, such as "Avtonomna Respublika Krym": the item's text.</summary>
    public string Name => Text;

    /// <summary>Its ISO 3166-2 code, such as <c>GB-KEN</c>, which it's looked up by.</summary>
    public string Code { get; init; } = "";

    /// <summary>Its country's two-letter code, such as <c>GB</c>.</summary>
    public string Country { get; init; } = "";

    /// <summary>What ISO calls it, such as <c>Two-tier county</c>, <c>Prefecture</c> or <c>Region</c>.</summary>
    public string Type { get; init; } = "";

    /// <summary>The code of the subdivision it's part of, such as <c>GB-ENG</c> for Kent, or null for a top one.</summary>
    public string? Within { get; init; }

    /// <summary>1 for a top subdivision, 2 for one within it, and so on.</summary>
    public long Level { get; init; }
}

/// <summary>A city or town of 15,000 people or more, from the Cities book (GeoNames).</summary>
[Table("Cities")]
public sealed record City : BookItem
{
    /// <summary>Its name, as GeoNames gives it: the item's text.</summary>
    public string Name => Text;

    /// <summary>Its name in plain ASCII, as "Sao Paulo" for São Paulo; it's looked up by this too.</summary>
    public string AsciiName { get; init; } = "";

    /// <summary>Its country's two-letter code, such as <c>JP</c>.</summary>
    public string Country { get; init; } = "";

    /// <summary>The name of the first-level subdivision it's in, as GeoNames names it, or null.</summary>
    public string? Subdivision { get; init; }

    /// <summary>Its population, as GeoNames has it: usually the city's own, not its metropolitan area's.</summary>
    public long Population { get; init; }

    /// <summary>Its latitude, in degrees north.</summary>
    public double Latitude { get; init; }

    /// <summary>Its longitude, in degrees east.</summary>
    public double Longitude { get; init; }

    /// <summary>Its time zone, such as <c>Europe/London</c>.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Its GeoNames ID.</summary>
    public long GeoNameId { get; init; }
}

/// <summary>A river of 100 km or more, from the Rivers book (Wikidata).</summary>
[Table("Rivers")]
public sealed record River : BookItem
{
    /// <summary>Its English name, such as "River Thames": the item's text.</summary>
    public string Name => Text;

    /// <summary>Its length in km, as Wikidata has it.</summary>
    public double Length { get; init; }

    /// <summary>The two-letter codes of the countries it flows through, such as ten for the Danube.</summary>
    public IReadOnlyList<string> Countries { get; init; } = [];

    /// <summary>What it flows into, such as "North Sea" or "Danube", or null if Wikidata doesn't say.</summary>
    public string? Mouth { get; init; }

    /// <summary>Its Wikidata ID, such as <c>Q19686</c>, which tells apart rivers of the same name.</summary>
    public string Wikidata { get; init; } = "";
}
