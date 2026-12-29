using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Reads a message's text with a regular expression and emits a <see cref="RegexMatch"/> for each match, in order, its
/// groups as members. In Meeplang: <c>Extract regex='(?&lt;level&gt;\w+): (?&lt;text&gt;.*)'</c>, in single quotes so a
/// backslash is itself. Flags are written in the pattern, as <c>(?i)</c> and <c>(?m)</c> (extract.md, Q657, Q658).
/// </summary>
[Verb("Extract", Inflection = "Regex")]
[Emits(typeof(RegexMatch))]
[Sensitivity(Sensitivity.Benign)]
public sealed class ExtractRegex : AInflection<IHasText>
{
    private readonly ExtractRegexParameters _parameters;
    private readonly Regex _regex;
    private readonly RegexGroupNames _names;

    /// <summary>Compiles the expression once, for every message.</summary>
    public ExtractRegex(ExtractRegexParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        _parameters = parameters;
        _regex = parameters.Regex.Compile(parameters.Engine, parameters.Timeout);
        _names = new RegexGroupNames(_regex);
    }

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (ExtractText.Of(ExtractText.Source(message, _parameters.From)) is not { } text)
            return;

        // The string the text is part of, so it isn't copied, and the matches are part of it too (Q665).
        if (!MemoryMarshal.TryGetString(text, out var searched, out var start, out var length))
            (searched, start, length) = (text.ToString(), 0, text.Length);

        var search = new RegexSearch(_regex, _parameters.Timeout, searched, start, length);
        for (var index = 0L; ; index++)
        {
            Match? match;
            try
            {
                match = search.Next();
            }
            catch (RegexMatchTimeoutException exception)
            {
                context.EmitError(TookTooLong(index), exception);
                return;
            }
            if (match is null)
                return;
            await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
            context.Emit(new RegexMatch(searched, match, _names, index, start));
        }
    }

    private string TookTooLong(long found) => _parameters.Engine == RegexEngine.Linear
        ? $"Extract's regex= had spent its timeout of {_parameters.Timeout.TotalSeconds:0.###} s on this text after {found:N0} matches, so it stopped, and the rest of the text wasn't searched. "
          + "A long text with many matches does this; set timeout= longer, or make the pattern more specific."
        : $"Extract's regex= took longer than its timeout of {_parameters.Timeout.TotalSeconds:0.###} s on this text, so it stopped after {found:N0} matches. "
          + "A pattern that can match the same text many ways does this; make it more specific, set timeout= longer, or use engine=linear.";
}

/// <summary>Parameters for <see cref="ExtractRegex"/>.</summary>
public sealed record ExtractRegexParameters : ICheckedParameters
{
    /// <summary>The regular expression, as .NET reads it, with its flags written inline.</summary>
    public required RegexPattern Regex { get; init; }

    /// <summary>
    /// The longest it may spend before giving up on a message. 1 second unless set (Q657). The usual engine keeps it for
    /// each match; with <c>engine=linear</c> it's for the whole message, checked between matches.
    /// </summary>
    public TimeSpan Timeout
    {
        get;
        init => field = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Timeout), "timeout= must be longer than zero.");
    } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Which of .NET's engines matches: <c>backtracking</c>, the usual one, unless set; or <c>linear</c>, which takes
    /// time in proportion to the text however the pattern is written, but has no lookarounds or back-references.
    /// </summary>
    public RegexEngine Engine { get; init; } = RegexEngine.Backtracking;

    /// <summary>What to read instead of the message's own text, worked out for each message, as <c>from=msg.Date</c>.</summary>
    public Computed<object?>? From { get; init; }

    /// <inheritdoc/>
    public string? WhyNot()
    {
        try
        {
            _ = Regex.Compile(Engine, Timeout);
            return null;
        }
        catch (NotSupportedException exception)
        {
            return $"can't use engine=linear with this regex=: {exception.Message}";
        }
    }

    /// <summary>A named group the match's own members hide when it's read as <c>msg.name</c> (Q659).</summary>
    public IEnumerable<string> Warnings()
    {
        var names = new RegexGroupNames(Regex.Compile(RegexEngine.Backtracking, Timeout));
        foreach (var name in names.Named)
        {
            if (RegexPattern.OwnMembers.FirstOrDefault(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)) is { } member)
                yield return $"The group {name} in Extract's regex= has the same name as the match's own {member}, so msg.{name} reads the match's {member}. Read the group as msg[\"{name}\"], or rename it.";
        }
    }
}

/// <summary>Which of .NET's regular expression engines <c>Extract regex=</c> uses.</summary>
public enum RegexEngine
{
    /// <summary>The usual engine, with everything .NET's patterns can do, and a time limit for each message.</summary>
    Backtracking,

    /// <summary>.NET's non-backtracking engine: no one match is slow to find, but without lookarounds or back-references.</summary>
    Linear,
}

/// <summary>A regular expression as written, checked when the pipeline loads so a mistake in it is reported there.</summary>
public sealed record RegexPattern : IParsable<RegexPattern>
{
    /// <summary>The members a <see cref="RegexMatch"/> has of its own, which come before a group of the same name.</summary>
    public static IReadOnlyList<string> OwnMembers { get; } = ["Text", "Index", "Position", "Count"];

    private RegexPattern(string pattern) => Pattern = pattern;

    /// <summary>The pattern.</summary>
    public string Pattern { get; }

    /// <summary>
    /// Makes the expression, to be matched against text that ignores the culture it runs in. Find its matches with a
    /// <see cref="RegexSearch"/>, which keeps the time limit for both engines. .NET's linear engine isn't given it: with
    /// any limit, however long, it reads one character in every 100,000 twice, and so misses matches or finds ones that
    /// aren't there, and says nothing (dotnet/runtime#134653).
    /// </summary>
    /// <exception cref="NotSupportedException">The linear engine can't do what the pattern asks.</exception>
    public Regex Compile(RegexEngine engine, TimeSpan timeout) => engine == RegexEngine.Linear
        ? new(Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout)
        : new(Pattern, RegexOptions.CultureInvariant, timeout);

    /// <summary>Reads a pattern, refusing one .NET can't.</summary>
    public static RegexPattern Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Length == 0)
            throw new FormatException("regex= needs a pattern, such as regex='(?<word>\\w+)'.");
        try
        {
            _ = new Regex(s, RegexOptions.CultureInvariant);
        }
        catch (ArgumentException exception)
        {
            throw new FormatException($"regex= isn't a regular expression .NET can read: {exception.Message}", exception);
        }
        return new RegexPattern(s);
    }

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out RegexPattern result)
    {
        try
        {
            result = s is null ? null : Parse(s, provider);
        }
        catch (FormatException)
        {
            result = null;
        }
        return result is not null;
    }

    /// <summary>The pattern.</summary>
    public override string ToString() => Pattern;
}
