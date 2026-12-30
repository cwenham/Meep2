using System.Diagnostics;
using Meep2.SDK.Messages;

namespace Meep2.Security;

/// <summary>
/// Where a host's pipelines get the marks on databases and files (sensitivity.md, Q937): this machine's list, kept current
/// while they run, or marks that never change, for tests and embedding.
/// </summary>
public abstract class MarksSource
{
    private protected MarksSource()
    {
    }

    /// <summary>
    /// The marks as they are now. If the list can't be read any more, they're what it last said, so a mistake in it takes no
    /// mark away from a running pipeline.
    /// </summary>
    public abstract Marks Current { get; }

    /// <summary>
    /// The most sensitive thing that may be written to the file at <paramref name="path"/>, or unmarked if nothing marks it.
    /// It's what the file is marked as, but where this machine's list marks it, marks added with <see cref="And"/> don't
    /// raise that: the other pipelines that read the file go by the list alone.
    /// </summary>
    public virtual Sensitivity LimitOf(string path) => Current.LimitOf(path);

    /// <summary>The same for the files a pattern matches: the lowest limit that any has, and the highest.</summary>
    public virtual MarkedRange LimitAmong(string pattern) => Current.LimitAmong(pattern);

    /// <summary>
    /// Why the list can't be read as it is now, or empty if it can. While it can't, no pipeline loads, since nobody knows
    /// what it would have marked.
    /// </summary>
    public virtual string WhyNotRead => "";

    /// <summary>Reads the list again now, rather than within the second it takes to notice a change.</summary>
    public virtual void Reload()
    {
    }

    /// <summary>No marks.</summary>
    public static MarksSource None { get; } = new Fixed(Marks.None);

    /// <summary>These marks, which don't change.</summary>
    public static MarksSource Of(Marks marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        return new Fixed(marks);
    }

    /// <summary>The marks in Meep's folder's list (<see cref="MarkList"/>).</summary>
    /// <param name="meepFolder">Meep's folder.</param>
    /// <param name="log">Told when the list changes, and why it can't be read, if it can't.</param>
    public static MarksSource In(string meepFolder, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(meepFolder);
        ArgumentNullException.ThrowIfNull(log);
        return new Listed(new MarkList(meepFolder), log);
    }

    /// <summary>
    /// These marks and <paramref name="more"/>, a pipeline's own. What's read from a file that both are on is as sensitive as
    /// the higher says. What may be written to it is up to these (<see cref="LimitOf"/>).
    /// </summary>
    public MarksSource And(Marks more)
    {
        ArgumentNullException.ThrowIfNull(more);
        return more.All.Count == 0 ? this : new Joined(this, more);
    }

    private sealed class Fixed(Marks marks) : MarksSource
    {
        public override Marks Current => marks;
    }

    private sealed class Joined(MarksSource source, Marks more) : MarksSource
    {
        private (Marks From, Marks Both) _joined = (source.Current, source.Current.And(more));
        private readonly Lock _joining = new();

        public override Marks Current
        {
            get
            {
                var from = source.Current;
                lock (_joining)
                {
                    if (!ReferenceEquals(from, _joined.From))
                        _joined = (from, from.And(more));
                    return _joined.Both;
                }
            }
        }

        public override Sensitivity LimitOf(string path) => source.LimitOf(path) is var listed && listed != Sensitivity.Unmarked ? listed : more.LimitOf(path);

        public override MarkedRange LimitAmong(string pattern)
        {
            var listed = source.LimitAmong(pattern);
            if (listed.Least != Sensitivity.Unmarked)
                return listed;
            var own = more.LimitAmong(pattern);
            // Some of the files may be in the list, and the rest go by the pipeline's own marks.
            return listed.Most == Sensitivity.Unmarked ? own : new(Sensitivity.Unmarked, SensitivityLevels.Highest(listed.Most, own.Most));
        }

        public override string WhyNotRead => source.WhyNotRead;

        public override void Reload() => source.Reload();
    }

    // Looks at the file when it's asked for the marks, once a second at most, rather than watching it: it's a few lines, and
    // nothing asks while no message comes.
    private sealed class Listed(MarkList list, Action<string> log) : MarksSource
    {
        private readonly Lock _reading = new();
        private Marks _current = Marks.None;
        private string _whyNot = "";
        private string? _text;
        private long _next;

        public override Marks Current
        {
            get
            {
                Look(now: false);
                return Volatile.Read(ref _current);
            }
        }

        public override string WhyNotRead
        {
            get
            {
                Look(now: false);
                return Volatile.Read(ref _whyNot);
            }
        }

        public override void Reload() => Look(now: true);

        private void Look(bool now)
        {
            if (!now && Stopwatch.GetTimestamp() < Volatile.Read(ref _next))
                return;
            lock (_reading)
            {
                if (!now && Stopwatch.GetTimestamp() < _next)
                    return;
                try
                {
                    var text = File.Exists(list.Path) ? File.ReadAllText(list.Path) : "";
                    if (text != _text)
                    {
                        var marks = list.Read(text);
                        if (_text is not null)
                            log($"[marks] {list.Path} changed: {marks.All.Count} {(marks.All.Count == 1 ? "mark" : "marks")}.");
                        Volatile.Write(ref _current, marks);
                        _text = text;
                    }
                    Volatile.Write(ref _whyNot, "");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or MarkListException)
                {
                    var why = exception is MarkListException ? exception.Message : $"The list of what's marked sensitive, {list.Path}, can't be read: {exception.Message}";
                    if (why != _whyNot)
                        log($"[marks] {why} Until it's put right, no pipeline loads, and those running keep the marks they had.");
                    Volatile.Write(ref _whyNot, why);
                }
                Volatile.Write(ref _next, Stopwatch.GetTimestamp() + Stopwatch.Frequency);
            }
        }
    }
}
