using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Meep2.Modules;

/// <summary>
/// Finds a regular expression's matches in one text, in order, within a time limit (extract.md, Q657). The usual engine
/// keeps the limit itself, afresh for each match. The linear engine loses matches when it's given one, so
/// <see cref="RegexPattern.Compile"/> gives it none, and the time its searches take is added up here and checked before
/// each: a search is never slow on its own, but a long text can need very many.
/// </summary>
public sealed class RegexSearch
{
    private readonly Regex _regex;
    private readonly TimeSpan _timeout;
    private readonly string _text;
    private readonly int _start;
    private readonly int _length;
    private readonly bool _linear;
    private Match? _last;
    private TimeSpan _spent;

    /// <summary>Gets ready to search a text, or part of one, without copying it.</summary>
    /// <param name="regex">The expression, from <see cref="RegexPattern.Compile"/>.</param>
    /// <param name="timeout">The same limit it was compiled with.</param>
    /// <param name="text">The text, or a larger one it's part of.</param>
    /// <param name="start">Where in <paramref name="text"/> to start.</param>
    /// <param name="length">How much of it to search.</param>
    public RegexSearch(Regex regex, TimeSpan timeout, string text, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(regex);
        ArgumentNullException.ThrowIfNull(text);
        (_regex, _timeout, _text, _start, _length) = (regex, timeout, text, start, length);
        _linear = regex.Options.HasFlag(RegexOptions.NonBacktracking);
    }

    /// <summary>The next match, or null when there are no more.</summary>
    /// <exception cref="RegexMatchTimeoutException">The time limit has passed, with some of the text not searched.</exception>
    public Match? Next()
    {
        if (_linear && _spent >= _timeout)
            throw new RegexMatchTimeoutException(_text, _regex.ToString(), _timeout);

        var began = Stopwatch.GetTimestamp();
        _last = _last is null ? _regex.Match(_text, _start, _length) : _last.NextMatch();
        _spent += Stopwatch.GetElapsedTime(began);
        return _last.Success ? _last : null;
    }
}
