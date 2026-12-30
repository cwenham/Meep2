using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>
/// Teaches a named classification tree that each message belongs to a class, then passes the message on. Classify
/// reads the same tree by its name. In Meeplang: <c>Learn "topics" class="Science"</c>, or
/// <c>Learn "shared:topics" class=msg.section text=msg.body</c>.
/// </summary>
/// <remarks>
/// <para>
/// It learns from each message's text, or from <c>text</c> when it's given. A message whose text has no words is
/// passed on without being learned. Errors are passed on untouched.
/// </para>
/// <para>
/// A tree belongs to its pipeline unless its name starts with <c>shared:</c>, and is saved to
/// <c>~/.meep/trees/&lt;pipeline&gt;_&lt;tree&gt;.json</c> (or <c>shared_&lt;tree&gt;.json</c>) after every
/// <c>save-every</c> documents and when the pipeline finishes. <c>file</c> saves it somewhere else. The tree is a
/// naive Bayes classifier (<see cref="BayesTree"/>).
/// </para>
/// <para>
/// A tree keeps every word it learns, so a message that's compromising or above is refused unless the line says
/// <c>@clear</c>, even with <c>save-every=0</c>, which only keeps the words in memory; <c>text=</c> can give it something
/// with the details taken out. A grave message is never learned (sensitivity.md, Q933).
/// </para>
/// <para>
/// Where there's a vault, the words are kept hashed with a key from it, so the tree's file alone doesn't show them, and a
/// tree saved before that is hashed as it's next saved (Q935). A tree in a merged pipeline keeps them as they are.
/// </para>
/// </remarks>
[Verb("Learn")]
[ChecksPermission(MeepPermissions.FilesRead, "the tree's file, when file= names one")]
[ChecksPermission(MeepPermissions.FilesWrite, "the tree's file, when file= names one and it saves")]
[UsesOwnKey]
[EmitsInput]
public sealed class Learn(LearnParameters parameters) : AInflection<Message>, IAsyncDisposable, IHasExit<LearnParameters>
{
    /// <summary>
    /// The tree, if what it's taught is worked out from the message: its words are kept for good, and Classify gives the
    /// class's name back, neither of which this line shows (sensitivity.md, Q933).
    /// </summary>
    public static Exit ExitWith(LearnParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (forErrors || (parameters.Text is { ReadsMessage: false } && !parameters.Class.ReadsMessage))
            return Exit.None;
        return parameters.File is { } file ? Exit.LearnedIn(FilePlace.Of(file)) : Exit.Learned;
    }

    private readonly TreeInUse _tree = new(parameters.Tree, parameters.File) { Saves = parameters.SaveEvery > 0 };

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        _tree.Start(context);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        // Errors aren't text to learn from, so they carry on to whatever handles them.
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return;
        }

        string @class, text;
        try
        {
            @class = parameters.Class.Evaluate(message);
            text = parameters.Text?.Evaluate(message) ?? message.ToText();
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }

        if (string.IsNullOrWhiteSpace(@class))
        {
            context.EmitError($"Learn needs a class to learn into tree \"{parameters.Tree}\", but class was empty.");
            return;
        }

        _tree.Demand(message, context);
        context.DemandClear(message, ExitWith(parameters, forErrors: false));
        if (await _tree.OpenAsync(context, cancellationToken).ConfigureAwait(false) is not { } tree)
            return;
        tree.Holds(message.Sensitivity);
        tree.Learn(@class.Trim(), text ?? "", parameters.Class.ReadsMessage ? message.Sensitivity : Sensitivity.Unmarked);

        if (parameters.SaveEvery > 0 && tree.Unsaved >= parameters.SaveEvery)
        {
            try
            {
                await tree.SaveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                context.EmitError($"Learn learned this, but couldn't save tree \"{parameters.Tree}\" to {tree.Path}: {exception.Message}", exception, SafeText.Of(exception));
                return;
            }
        }
        context.Emit(message);
    }

    /// <summary>
    /// Saves what the tree has learned since it was last saved, unless <c>save-every</c> is 0, and lets go of it, so
    /// it leaves memory once nothing else holds it (M2).
    /// </summary>
    public ValueTask DisposeAsync() => _tree.DisposeAsync();
}

/// <summary>Parameters for <see cref="Learn"/>.</summary>
public sealed record LearnParameters
{
    /// <summary>
    /// The name of the classification tree to teach, the same as Classify's. Starting it with <c>shared:</c> shares it
    /// with every pipeline.
    /// </summary>
    [Positional]
    public required string Tree
    {
        get;
        init => field = TreeInUse.CheckName(value, "Learn");
    }

    /// <summary>The class the message belongs to, such as "Science", worked out for each message.</summary>
    public required Computed<string> Class { get; init; }

    /// <summary>The text to learn from, worked out for each message. Without it, the message's own text.</summary>
    public Computed<string>? Text { get; init; }

    /// <summary>The file to save the tree in, instead of the one in <c>~/.meep/trees</c>.</summary>
    [FilePath]
    public string? File { get; init; }

    /// <summary>How many documents to learn between saves. 5 unless set; 0 keeps the tree in memory only.</summary>
    public int SaveEvery
    {
        get;
        init => field = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(SaveEvery), "save-every can't be negative. Use 0 to never save.");
    } = 5;
}
