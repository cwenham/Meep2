using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Meep2.Meeplang.Syntax;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Compilation;

/// <summary>
/// A parameter compiled from a Meeplang expression. It's compiled separately for each message type it meets, the
/// first time it meets it, and the result is remembered. Types it doesn't fit skip the module.
/// </summary>
/// <remarks>
/// Sums are compiled to work in decimal. The first time one's answer doesn't fit, the expression is compiled again
/// for that message type to work with big numbers (<see cref="Numbers.Arithmetic"/>), and that version is kept: it's
/// slower, but a source of numbers that big is likely to send more.
/// </remarks>
internal sealed class CompiledComputed<T> : Computed<T>, ICheckedComputed, IComputedPieces
{
    private readonly ExpressionSyntax _syntax;
    private readonly CompileScope _scope;
    private readonly ConcurrentDictionary<Type, Compiled> _byType = new();
    private readonly ConcurrentDictionary<Type, Func<Message, string[]>> _piecesByType = new();
    private volatile Compiled? _last;

    /// <param name="syntax">The expression.</param>
    /// <param name="scope">What its names mean, which is told what it reads with fam (<see cref="CompileScope.ReadsFam"/>).</param>
    /// <param name="text">The expression as written.</param>
    public CompiledComputed(ExpressionSyntax syntax, CompileScope scope, string text)
    {
        _syntax = syntax;
        _scope = scope;
        Text = text;
        foreach (var name in ExpressionCompiler.FamNames(syntax))
            scope.ReadsFam?.Invoke(name);
    }

    /// <summary>
    /// The value in pieces: for a template, its text and each hole, marking the holes that read the message; for
    /// anything else, one piece, from the message if the expression reads it.
    /// </summary>
    public IReadOnlyList<TextPiece> Pieces(Message message)
    {
        if (_syntax is not TemplateSyntax template)
            return [new TextPiece(Evaluate(message)?.ToString() ?? "", ExpressionCompiler.UsesMessage(_syntax))];

        // Checked first, so a template that doesn't fit this message type fails as Evaluate would.
        var compiled = For(message.GetType());
        if (compiled.Function is null)
            throw new EvaluationException($"{Text} can't be worked out for {ExpressionBinder.FriendlyName(message.GetType())}: {compiled.Problem}");
        string[] parts;
        try
        {
            parts = _piecesByType.GetOrAdd(message.GetType(), type => ExpressionCompiler.CompilePieces(template, _scope, type, compiled.BigNumbers))(message);
        }
        catch (BeyondDecimalException)
        {
            var big = ExpressionCompiler.CompilePieces(template, _scope, message.GetType(), bigNumbers: true);
            _piecesByType[message.GetType()] = big;
            parts = RunPieces(big, message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw Failed(exception);
        }
        var pieces = new TextPiece[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            pieces[i] = new TextPiece(parts[i], template.Parts[i] is HolePart hole && ExpressionCompiler.UsesMessage(hole.Expression));
        return pieces;
    }

    private string[] RunPieces(Func<Message, string[]> function, Message message)
    {
        try
        {
            return function(message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw Failed(exception);
        }
    }

    public string Text { get; }

    public bool? ForErrors { get; set; }

    public bool IsFilter { get; set; }

    public bool WhenGiven { get; set; }

    public override T Evaluate(Message message)
    {
        var compiled = For(message.GetType());
        if (compiled.Function is null)
            throw new EvaluationException($"{Text} can't be worked out for {ExpressionBinder.FriendlyName(message.GetType())}: {compiled.Problem}");
        try
        {
            return compiled.Function(message);
        }
        catch (BeyondDecimalException)
        {
            return Run(UseBigNumbers(compiled), message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw Failed(exception);
        }
    }

    public override bool AppliesTo(Type messageType) => For(messageType).Function is not null;

    public ExpressionProblem? ProblemWith(Type messageType)
    {
        var compiled = For(messageType);
        return compiled.Function is null ? new ExpressionProblem(compiled.Problem!, compiled.ProblemSpan) : null;
    }

    public IReadOnlyList<Type> NarrowedFrom(Type messageType) =>
        new TypeTests(_scope.MessageType).Narrow(_syntax, messageType, whenTrue: true);

    public bool CanBeTrueAt(Type messageType, Sensitivity level) =>
        // A member of the message's own may be called Sensitivity too, and comes first in one like JSON.
        messageType.IsDefined(typeof(DynamicMembersFirstAttribute), inherit: true) || new LevelTests(_scope.Constants).CanBe(_syntax, level, whenTrue: true);

    /// <inheritdoc/>
    public override bool ReadsMessage => ExpressionCompiler.UsesMessage(_syntax);

    /// <summary>For a template, its text up to the first hole that reads the message; otherwise nothing.</summary>
    public override string WrittenStart => _writtenStart ??= WorkOutStart();

    private string? _writtenStart;

    private string WorkOutStart()
    {
        if (_syntax is not TemplateSyntax template)
            return "";
        var start = new StringBuilder();
        foreach (var part in template.Parts)
        {
            if (part is TextPart text)
            {
                start.Append(text.Text);
                continue;
            }
            // A constant's value is the pipeline's own text too, as in "{Server}/stops/{msg.StopId}".
            if (part is not HolePart { Format: null } hole || ExpressionCompiler.UsesMessage(hole.Expression))
                break;
            try
            {
                start.Append(Convert.ToString(ExpressionCompiler.Evaluate(hole.Expression, _scope).Value, CultureInfo.InvariantCulture));
            }
            catch (BindException)
            {
                break;
            }
        }
        return start.ToString();
    }

    public override string ToString() => Text;

    private Compiled For(Type messageType)
    {
        var last = _last;
        if (last is not null && last.Type == messageType)
            return last;
        var compiled = _byType.GetOrAdd(messageType, Compile);
        _last = compiled;
        return compiled;
    }

    private Compiled Compile(Type messageType)
    {
        try
        {
            return new Compiled(messageType, ExpressionCompiler.Compile<T>(_syntax, _scope, messageType), null, default);
        }
        catch (BindException exception)
        {
            return new Compiled(messageType, null, exception.Message, exception.Span);
        }
    }

    // Compiles the expression again for big numbers, and keeps that version for this message type.
    private Compiled UseBigNumbers(Compiled compiled)
    {
        Compiled big;
        try
        {
            big = compiled with { Function = ExpressionCompiler.Compile<T>(_syntax, _scope, compiled.Type, bigNumbers: true), BigNumbers = true };
        }
        catch (BindException exception)
        {
            throw new EvaluationException($"Couldn't work out {Text} with big numbers: {exception.Message}", exception);
        }
        _byType[compiled.Type] = big;
        _last = big;
        return big;
    }

    private T Run(Compiled compiled, Message message)
    {
        try
        {
            return compiled.Function!(message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw Failed(exception);
        }
    }

    private EvaluationException Failed(Exception exception)
    {
        var reason = exception is EvaluationException ? exception.Message : $"{exception.GetType().Name}: {exception.Message}";
        return new EvaluationException($"Couldn't work out {Text}: {reason}", exception);
    }

    private sealed record Compiled(Type Type, Func<Message, T>? Function, string? Problem, SourceSpan ProblemSpan)
    {
        /// <summary>Whether sums work with big numbers, after one went beyond decimal for this message type.</summary>
        public bool BigNumbers { get; init; }
    }
}
