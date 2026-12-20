using System.Globalization;
using System.Text;

namespace Meep2.Daemon;

/// <summary>
/// Writes to another writer, starting each line with the local time and its offset from UTC, such as
/// <c>2026-12-20 19:17:09.123 +00:00</c>, so a log read days later says when each thing happened (Q784). Safe to write to
/// from several threads: a line written in one call isn't broken into by another's.
/// </summary>
public sealed class TimestampedWriter : TextWriter
{
    /// <summary>How each line's time is written.</summary>
    public const string Format = "yyyy-MM-dd HH:mm:ss.fff zzz";

    private readonly TextWriter _inner;
    private readonly TimeProvider _clock;
    private readonly Lock _writing = new();
    private readonly StringBuilder _line = new();

    /// <summary>Stamps lines written to <paramref name="inner"/> with the time from <paramref name="clock"/>, or the system's.</summary>
    public TimestampedWriter(TextWriter inner, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// The daemon's log, stamped, unless the system's journal already stamps what it writes: systemd sets
    /// <c>JOURNAL_STREAM</c> for a service whose output goes to the journal, which adds its own times.
    /// </summary>
    public static TextWriter ForDaemon(TextWriter log) =>
        Environment.GetEnvironmentVariable("JOURNAL_STREAM") is { Length: > 0 } ? log : new TimestampedWriter(log);

    /// <inheritdoc/>
    public override Encoding Encoding => _inner.Encoding;

    /// <inheritdoc/>
    public override IFormatProvider FormatProvider => _inner.FormatProvider;

    /// <inheritdoc/>
    public override void Write(char value)
    {
        lock (_writing)
            Put(value);
    }

    /// <inheritdoc/>
    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        lock (_writing)
            foreach (var c in value)
                Put(c);
    }

    /// <inheritdoc/>
    public override void WriteLine(string? value)
    {
        lock (_writing)
        {
            foreach (var c in value ?? "")
                Put(c);
            foreach (var c in CoreNewLine)
                Put(c);
        }
    }

    /// <inheritdoc/>
    public override void Flush()
    {
        lock (_writing)
        {
            if (_line.Length > 0)
                Send(); // a line not yet ended is written as it is; the rest, when it comes, is stamped again
            _inner.Flush();
        }
    }

    // One character, kept until its line ends at '\n' (so "\r\n" is one ending), when the line is written whole, with
    // its time first: standard error flushes every write, so a character at a time would be a system call each.
    private void Put(char c)
    {
        if (_line.Length == 0)
            _line.Append(_clock.GetLocalNow().ToString(Format, CultureInfo.InvariantCulture)).Append(' ');
        _line.Append(c);
        if (c == '\n')
            Send();
    }

    private void Send()
    {
        _inner.Write(_line.ToString());
        _line.Clear();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        // The inner writer belongs to whoever gave it, such as standard error.
        if (disposing)
            Flush();
        base.Dispose(disposing);
    }
}
