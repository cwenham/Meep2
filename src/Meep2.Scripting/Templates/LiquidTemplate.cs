using System.Text;
using Fluid;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Scripting.Templates;

/// <summary>
/// A Liquid template, parsed once when the pipeline loads, rendered for each message with Fluid. It reads the message
/// as <c>msg</c>, its ancestors as <c>fam</c>, and the pipeline's constants by name; a member a message doesn't have
/// renders as nothing (Q396).
/// </summary>
/// <example>
/// <code>
/// var library = new LiquidLibrary();
/// var template = library.Parse(new ScriptSource("greeting", "Hello, {{ msg.Name }}"), null, "text/plain");
/// var rendered = await template.RenderAsync(message, new TemplateOutput(), cancellationToken);
/// </code>
/// </example>
public sealed class LiquidTemplate : Template
{
    private readonly LiquidLibrary _library;

    internal LiquidTemplate(LiquidLibrary library, ScriptSource source, IFluidTemplate parsed, IReadOnlyList<string> partials, string mediaType)
    {
        _library = library;
        Source = source;
        Parsed = parsed;
        Partials = partials;
        MediaType = mediaType;
    }

    /// <inheritdoc/>
    public override string Name => Source.Name;

    /// <inheritdoc/>
    public override string Language => "liquid";

    /// <summary>Its text and where it's written.</summary>
    public ScriptSource Source { get; }

    /// <summary>The media type it makes unless a module says: from its file's name, or <c>text/plain</c>.</summary>
    public string MediaType { get; }

    /// <summary>How long one rendering may take.</summary>
    public TimeSpan Timeout { get; private init; } = ScriptLimits.Default.Timeout;

    /// <summary>The members of more sensitive ancestors it may read, as the line it's on says with <c>@expose</c>.</summary>
    public Exposures Exposed { get; private init; } = Exposures.None;

    /// <summary>The partials it renders, by the names <see cref="LiquidLibrary"/> holds them by.</summary>
    public IReadOnlyList<string> Partials { get; }

    /// <summary>
    /// The ancestors it reads with <c>fam</c>, so the pipeline counts them among its <c>fam.X</c> names (record-replay.md,
    /// Q448). Its partials' are theirs.
    /// </summary>
    public FamReads Fam { get; init; } = FamReads.None;

    internal IFluidTemplate Parsed { get; }

    /// <summary>The same template, parsed once, as one line uses it: with its <c>timeout=</c> and its <c>@expose</c>.</summary>
    public LiquidTemplate For(TimeSpan timeout, Exposures exposed) =>
        timeout == Timeout && ReferenceEquals(exposed, Exposed)
            ? this
            : new LiquidTemplate(_library, Source, Parsed, Partials, MediaType) { Fam = Fam, Timeout = timeout, Exposed = exposed };

    /// <inheritdoc/>
    /// <exception cref="ScriptException">It failed, ran for longer than its time limit, or made more than it may.</exception>
    public override async ValueTask<Rendered> RenderAsync(Message message, TemplateOutput output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(output);
        var mediaType = output.MediaType ?? MediaType;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var values = new LiquidValues(message, Exposed);
        var context = new TemplateContext(_library.Options, StringComparer.Ordinal) { CancellationToken = timeout.Token };
        foreach (var (name, value) in _library.Constants)
            context.SetValue(name, values.From(value));
        context.SetValue("msg", values.From(message));
        context.SetValue("fam", new LiquidValues.Family(values));
        var written = new LimitedOutput(output.MaxSize, timeout.Token);
        try
        {
            await Parsed.RenderAsync(written, TemplateEscaping.For(mediaType, output.Escape), context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ScriptException(ScriptFailure.Timeout, $"{Name} took longer than {Timeout.TotalSeconds:0.###}s to render.", Source);
        }
        catch (TooLargeException)
        {
            throw new ScriptException(ScriptFailure.Memory, $"{Name} made more than {output.MaxSize:N0} characters; max-size= allows more.", Source);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ScriptException)
        {
            throw new ScriptException(ScriptFailure.Runtime, $"{Name} failed: {exception.Message}", Source);
        }
        return new Rendered(written.ToString(), mediaType);
    }

    // What a rendering writes, up to a limit, stopping when its time is up.
    private sealed class LimitedOutput(int limit, CancellationToken cancellationToken) : IFluidOutput
    {
        private readonly StringBuilder _text = new();
        private char[] _buffer = [];

        public void Advance(int count)
        {
            Check(count);
            _text.Append(_buffer, 0, count);
        }

        public Memory<char> GetMemory(int sizeHint = 0) => Buffer(sizeHint);

        public Span<char> GetSpan(int sizeHint = 0) => Buffer(sizeHint);

        public void Write(string value)
        {
            Check(value.Length);
            _text.Append(value);
        }

        public void Write(char[] buffer, int index, int count)
        {
            Check(count);
            _text.Append(buffer, index, count);
        }

        public ValueTask FlushAsync() => ValueTask.CompletedTask;

        public override string ToString() => _text.ToString();

        private char[] Buffer(int sizeHint)
        {
            var size = Math.Max(sizeHint, 256);
            if (_buffer.Length < size)
                _buffer = new char[size];
            return _buffer;
        }

        private void Check(int adding)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_text.Length + adding > limit)
                throw new TooLargeException();
        }
    }

    private sealed class TooLargeException : Exception;
}
