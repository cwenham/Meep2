using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Meep2.Meeplang.Loading;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Tests.Support;

/// <summary>Parses Meeplang text for tests.</summary>
public static class Script
{
    public static PipelineSyntax Parse(string text, string path = "test.meep") => MeeplangParser.Parse(new SourceFile(path, text));

    public static string Diagnostics(PipelineSyntax syntax) => string.Join("\n", syntax.Diagnostics);
}

/// <summary>Records every message it receives, labelled with the receiving module's name or verb.</summary>
public sealed class TestSink(ConcurrentQueue<(string Module, Message Message)> received) : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        received.Enqueue((context.Module.Name ?? context.Module.Verb, message));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Throws for every message.</summary>
public sealed class Boom : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("boom");
}

/// <summary>A source registered through its [Verb] attribute: emits a Number for each value from 1 to its count.</summary>
[Verb("Numbers")]
[Emits(typeof(Number))]
public sealed class NumberSource(NumberSourceParameters parameters) : ASource
{
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= parameters.To; i++)
            context.Emit(new Number(i));
        return Task.CompletedTask;
    }
}

/// <summary>Emits a Said for each of its words, separated by commas, as buttons pressed on a device.</summary>
[Verb("Say")]
[Emits(typeof(Said))]
public sealed class SaySource(SaySourceParameters parameters) : ASource
{
    protected override async Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var word in parameters.Words.Split(','))
        {
            var device = parameters.Device;
            var text = word.Trim();
            var at = text.IndexOf('@', StringComparison.Ordinal);
            if (at > 0)
                (text, device) = (text[..at], text[(at + 1)..]);
            // One at a time, so each move is made before the next word comes.
            var outcome = await context.EmitTracked(new Said(text, device));
            _ = outcome;
        }
    }
}

/// <summary>Parameters for <see cref="SaySource"/>.</summary>
public sealed record SaySourceParameters
{
    /// <summary>The words, separated by commas; word@device says it on another device.</summary>
    [Positional]
    public required string Words { get; init; }

    public string Device { get; init; } = "kitchen";
}

/// <summary>
/// Emits a text once, as a TextMessage, for verbs that read text: one held by <see cref="Texts"/> under a name, so a
/// test can give any text without writing it in Meeplang's quotes.
/// </summary>
[Verb("Prose")]
[Emits(typeof(TextMessage))]
public sealed class ProseSource(ProseSourceParameters parameters) : ASource
{
    /// <summary>Texts by name, for <c>Prose "name"</c>; a name not here is the text itself.</summary>
    public static ConcurrentDictionary<string, string> Texts { get; } = new();

    /// <summary>Holds a text under a new name, and returns the name.</summary>
    public static string Hold(string text)
    {
        var name = "text-" + Guid.NewGuid().ToString("N");
        Texts[name] = text;
        return name;
    }

    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        // Each at once, without waiting for the last to be dealt with, so several can be in the pipeline together.
        var text = Texts.TryGetValue(parameters.Text, out var held) ? held : parameters.Text;
        for (var i = 0; i < parameters.Times; i++)
            context.Emit(new TextMessage(text));
        return Task.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="ProseSource"/>.</summary>
public sealed record ProseSourceParameters
{
    /// <summary>The text, or the name of one held in <see cref="ProseSource.Texts"/>.</summary>
    [Positional]
    public required string Text { get; init; }

    /// <summary>How many times to emit it.</summary>
    public int Times { get; init; } = 1;
}

/// <summary>Says back what it's given, as a verb that asks a language model would answer it.</summary>
[Verb("Advise")]
[Emits(typeof(Said))]
[Untrusted]
[FollowsInstructions]
public sealed class Advise : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Said(message is IHasText text ? text.Text : "", "adviser"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>A word said on a device: text, as a button's name.</summary>
public sealed record Said(string Text, string Device) : Message, IHasText;

/// <summary>A message that can't be read back when its level is Dire, as one with a level only a later version has can't.</summary>
public sealed record Fuss(string Level) : Message
{
    public string Level { get; init; } = Level is "Dire" ? throw new FormatException($"this version doesn't know {Level}") : Level;
}

/// <summary>Emits a Fuss that can be written, but not read.</summary>
[Verb("Fussy")]
[Emits(typeof(Fuss))]
public sealed class FussySource : ASource
{
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Fuss("Fine") with { Level = "Dire" });
        return Task.CompletedTask;
    }
}

/// <summary>Emits a Square with sides of 4, then a Circle with a radius of 1, and says so.</summary>
[Verb("Shapes")]
[Emits(typeof(Square))]
[Emits(typeof(Circle))]
public sealed class ShapeSource : ASource
{
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Square(4));
        context.Emit(new Circle(1));
        return Task.CompletedTask;
    }
}

/// <summary>Emits a Square and a Circle, saying only that it emits shapes.</summary>
[Verb("Outlines")]
[Emits(typeof(Shape))]
public sealed class OutlineSource : ASource
{
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Square(2));
        context.Emit(new Circle(2));
        return Task.CompletedTask;
    }
}

/// <summary>Takes only shapes, and passes them on.</summary>
[Verb("Area")]
[EmitsInput]
public sealed class Area : AInflection<Shape>
{
    protected override ValueTask HandleAsync(Shape message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(message);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Takes only things with corners, and passes them on.</summary>
[Verb("Corners")]
[EmitsInput]
public sealed class CornerCount : AInflection<IHasCorners>
{
    protected override ValueTask HandleAsync(IHasCorners message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit((Message)message);
        return ValueTask.CompletedTask;
    }
}

/// <summary>One of two inflections of Echo that take the same messages, for testing how a verb chooses (Q20).</summary>
[Verb("Echo", Inflection = "Loud")]
[EmitsInput]
public sealed class LoudEcho : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(message);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The other inflection of Echo.</summary>
[Verb("Echo", Inflection = "Quiet")]
[EmitsInput]
public sealed class QuietEcho : AInflection<Message>
{
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(message);
        return ValueTask.CompletedTask;
    }
}

public sealed record NumberSourceParameters
{
    [Positional]
    public required int To { get; init; }
}

/// <summary>Counts the messages it has received and emits a Number of that count times its step: state a live change should keep.</summary>
[Verb("Tally")]
[Emits(typeof(Number))]
public sealed class Tally(TallyParameters parameters) : AInflection<Message>
{
    private int _seen;

    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Number(++_seen * parameters.Step));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Passes on what reaches it a millisecond late, so a module above it can outpace it: each message, or with
/// <c>every=10</c>, each tenth.
/// </summary>
[Verb("Dawdle")]
[EmitsInput]
public sealed class Dawdle(DawdleParameters parameters) : AInflection<Message>
{
    private int _seen;

    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (_seen++ % parameters.Every == 0)
            await Task.Delay(1, cancellationToken);
        context.Emit(message);
    }
}

/// <summary>Parameters for <see cref="Dawdle"/>.</summary>
public sealed record DawdleParameters
{
    /// <summary>
    /// How many messages it holds up one of. A millisecond's wait takes ten or more on a busy machine, so a test that
    /// sends thousands should hold up only some.
    /// </summary>
    public int Every { get; init; } = 1;
}

/// <summary>Holds up a text message with the text given, for a while, before passing it on; others pass at once.</summary>
[Verb("Hold")]
[EmitsInput]
public sealed class Hold(HoldParameters parameters) : AInflection<Message>
{
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is IHasText text && text.Text == parameters.Text)
            await Task.Delay(parameters.For, cancellationToken);
        context.Emit(message);
    }
}

public sealed record HoldParameters
{
    [Positional]
    public required string Text { get; init; }

    public TimeSpan For { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>Tally, but it takes new parameters while it runs and keeps counting.</summary>
[Verb("KeepingTally")]
[Emits(typeof(Number))]
public sealed class KeepingTally(TallyParameters parameters) : AInflection<Message>, IReconfigurable<TallyParameters>
{
    private TallyParameters _parameters = parameters;
    private int _seen;

    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(new Number(++_seen * _parameters.Step));
        return ValueTask.CompletedTask;
    }

    public bool ParametersChanged(TallyParameters old, TallyParameters next)
    {
        _parameters = next;
        return true;
    }
}

public sealed record TallyParameters
{
    public int Step { get; init; } = 1;
}

/// <summary>Loads Meeplang text with the core modules plus Sink, Boom and Numbers, and runs it.</summary>
public sealed class TestRun
{
    private TestRun(LoadResult result, ConcurrentQueue<(string, Message)> received, ConcurrentQueue<ErrorMessage> unhandled, ConcurrentQueue<string> notices, StringWriter output)
    {
        Result = result;
        Received = received;
        Unhandled = unhandled;
        Notices = notices;
        Output = output;
    }

    public LoadResult Result { get; }

    public ConcurrentQueue<(string Module, Message Message)> Received { get; }

    public ConcurrentQueue<ErrorMessage> Unhandled { get; }

    /// <summary>Notices about the pipeline, such as a branch the error policy stopped.</summary>
    public ConcurrentQueue<string> Notices { get; }

    /// <summary>What WriteLine wrote.</summary>
    public StringWriter Output { get; }

    public string Diagnostics => string.Join("\n", Result.Diagnostics);

    public IReadOnlyList<Message> At(string module) => [.. Received.Where(r => r.Module == module).Select(r => r.Message)];

    /// <summary>
    /// Loads the text and, if it loads, runs it until it halts, with this trust store for Verify if one's given, and this
    /// credential of its own if one's given (the owner's otherwise). Fails if it hasn't halted within <see cref="Wait.Limit"/>,
    /// or the limit given: a test with a time limit of its own gives it here, so there's only the one.
    /// </summary>
    public static async Task<TestRun> Start(string text, bool run = true, Meep2.Security.TrustStoreSource? trust = null, Meep2.SDK.Security.PipelineCredential? credential = null, string? meepFolder = null, string? path = null, StateSettings? state = null, TimeProvider? time = null, Meep2.SDK.Machines.IMachineStore? machines = null, IEnumerable<Meep2.SDK.Library.Book>? books = null, TimeSpan? limit = null, Meep2.Security.MarksSource? marks = null, Func<Meep2.SDK.Secrets.SecretAsker, Meep2.SDK.Secrets.ISecretStore>? secrets = null)
    {
        var testRun = Load(text, trust, credential, meepFolder, time: time, path: path, state: state, machines: machines, books: books, marks: marks, secrets: secrets);
        if (run && testRun.Result.Pipeline is { } pipeline)
        {
            await using (pipeline)
                await Wait.For(pipeline.RunAsync(), limit);
        }
        return testRun;
    }

    /// <summary>
    /// Loads the text and starts running it, for pipelines that don't halt on their own, such as ones that listen.
    /// Dispose the result to stop the pipeline and wait for it to finish.
    /// </summary>
    public static Running Begin(string text, Meep2.Security.TrustStoreSource? trust = null, Meep2.SDK.Security.PipelineCredential? credential = null, string? meepFolder = null, IReadOnlyList<string>? meepNames = null, TimeProvider? time = null, StateSettings? state = null, IStandbyGroup? standby = null, Func<Meep2.SDK.Secrets.SecretAsker, Meep2.SDK.Secrets.ISecretStore>? secrets = null, Meep2.Security.MarksSource? marks = null)
    {
        var testRun = Load(text, trust, credential, meepFolder, meepNames, time, state: state, standby: standby, secrets: secrets, marks: marks);
        var pipeline = testRun.Result.Pipeline ?? throw new InvalidOperationException($"The pipeline didn't load:\n{testRun.Diagnostics}");
        return new Running(testRun, pipeline, pipeline.RunAsync());
    }

    private static TestRun Load(string text, Meep2.Security.TrustStoreSource? trust = null, Meep2.SDK.Security.PipelineCredential? credential = null, string? meepFolder = null, IReadOnlyList<string>? meepNames = null, TimeProvider? time = null, string? path = null, StateSettings? state = null, Meep2.SDK.Machines.IMachineStore? machines = null, IStandbyGroup? standby = null, Func<Meep2.SDK.Secrets.SecretAsker, Meep2.SDK.Secrets.ISecretStore>? secrets = null, IEnumerable<Meep2.SDK.Library.Book>? books = null, Meep2.Security.MarksSource? marks = null)
    {
        var testRun = new TestRun(new LoadResult(null, []), new(), new(), new(), new SharedText());
        var options = testRun.Options with { Trust = trust, MeepNames = meepNames ?? [], Time = time ?? TimeProvider.System, State = state, Machines = machines, StandbyGroup = standby, SecretStore = secrets, Marks = marks ?? Meep2.Security.MarksSource.None };
        if (credential is not null)
            options = options with { Credential = credential };
        if (meepFolder is not null)
            options = options with { MeepFolder = meepFolder };
        var registry = testRun.Registry();
        foreach (var book in books ?? [])
            registry.AddBook(book);
        var result = new PipelineLoader(registry).Load(path is null ? Script.Parse(text) : Script.Parse(text, path), options);
        return new TestRun(result, testRun.Received, testRun.Unhandled, testRun.Notices, testRun.Output);
    }

    /// <summary>
    /// Loads the text as a pipeline that can be changed while it runs, and starts it. Dispose the result to stop it.
    /// </summary>
    public static Live BeginLive(string text, TimeProvider? time = null, string? path = null, StateSettings? state = null, Meep2.Security.TrustStoreSource? trust = null, IMergeGroup? mergeGroup = null, string? hostId = null)
    {
        var testRun = new TestRun(new LoadResult(null, []), new(), new(), new(), new SharedText());
        var syntax = path is null ? Script.Parse(text) : Script.Parse(text, path);
        var (live, diagnostics) = Meep2.Meeplang.Editing.LivePipeline.Load(syntax, testRun.Registry(), testRun.Options with { Time = time ?? TimeProvider.System, State = state, Trust = trust, MergeGroup = mergeGroup, HostId = hostId });
        if (live is null)
            throw new InvalidOperationException($"The pipeline didn't load:\n{string.Join("\n", diagnostics)}");
        return new Live(testRun, live, live.Pipeline.RunAsync());
    }

    // The tests are the host that builds the pipeline, so they vouch for it as its owner, as meep run does for your own file.
    private PipelineOptions Options => new() { UnhandledError = Unhandled.Enqueue, Notice = Notices.Enqueue, Credential = Meep2.SDK.Security.PipelineCredential.Owner("a test built it") };

    // The core modules, plus test modules that record what they receive in this run.
    private ModuleRegistry Registry()
    {
        var output = TextWriter.Synchronized(Output);
        return new ModuleRegistry()
            .AddAssembly(CoreModules.Assembly)
            .AddAssembly(RuntimeModules.Assembly)
            .AddBook(new Meep2.SDK.Library.ListBook<Meep2.SDK.Library.BookItem>("Fetched Names", [new("", 0, "alpha"), new("", 0, "beta")], fromOutside: true))
            .Add("Sink", () => new TestSink(Received))
            .Add("Boom", () => new Boom())
            .Add(typeof(NumberSource))
            .Add(typeof(Advise))
            .Add(typeof(FussySource))
            .Add(typeof(AnnounceMcp))
            .Add(typeof(LoudEcho))
            .Add(typeof(QuietEcho))
            .Add(typeof(Tally))
            .Add(typeof(Dawdle))
            .Add(typeof(RoundsSource))
            .Add(typeof(Fragile))
            .Add(typeof(Hold))
            .Add(typeof(KeepingTally))
            .Add(typeof(NeedsNotes))
            .Add(typeof(NotesSource))
            .Add(typeof(WritesNote))
            .Add(typeof(Derive))
            .Add(typeof(Glance))
            .Add(typeof(Calc))
            .Add(typeof(KeepScript))
            .AddMessageType(typeof(Word))
            .AddMessageType(typeof(Number))
            .Add(typeof(ShapeSource))
            .Add(typeof(SaySource))
            .Add(typeof(ProseSource))
            .Add(typeof(OrderSource))
            .Add(typeof(VisitSource))
            .Add(typeof(OutlineSource))
            .Add(typeof(Area))
            .Add(typeof(CornerCount))
            .AddMessageType(typeof(Shape))
            .AddMessageType(typeof(IHasCorners))
            .Add<WriteLine, WriteLineParameters>("WriteLine", p => new WriteLine(p, output));
    }

    /// <summary>A pipeline that can be changed, running in the background.</summary>
    public sealed class Live(TestRun run, Meep2.Meeplang.Editing.LivePipeline pipeline, Task running) : IAsyncDisposable
    {
        public TestRun Run { get; } = run;

        public Meep2.Meeplang.Editing.LivePipeline Pipeline { get; } = pipeline;

        public Task Running { get; } = running;

        /// <summary>The numbers Sink has received, in order.</summary>
        public IReadOnlyList<int> Numbers => [.. Run.At("Sink").OfType<Number>().Select(n => n.Value)];

        /// <summary>
        /// Waits until every module and source has started and has dealt with what has come so far: a source has once it
        /// first waits, so a Watch is watching by then and an Interval has set its timer. For tests that act on a
        /// pipeline once it's under way, instead of guessing how long starting takes.
        /// </summary>
        public Task Quiet() => Wait.For(Pipeline.Pipeline.WhenQuietAsync());

        public ValueTask DisposeAsync() => Stopping.StopAsync(Pipeline.Pipeline, Running, Run.Unhandled);
    }

    /// <summary>A pipeline running in the background.</summary>
    public sealed class Running(TestRun run, Pipeline pipeline, Task running) : IAsyncDisposable
    {
        public TestRun Run { get; } = run;

        public Pipeline Pipeline { get; } = pipeline;

        /// <summary>Completes when the pipeline halts, on its own or because it was stopped.</summary>
        public Task Halted { get; } = running;

        /// <summary>
        /// Waits until every module and source has started and has dealt with what has come so far: a source has once it
        /// first waits, so a Watch is watching by then and an Interval has set its timer. For tests that act on a
        /// pipeline once it's under way, instead of guessing how long starting takes.
        /// </summary>
        public Task Quiet() => Wait.For(Pipeline.WhenQuietAsync());

        public ValueTask DisposeAsync() => Stopping.StopAsync(Pipeline, Halted, Run.Unhandled);
    }
}

/// <summary>A small HTTP server on a free local port, for testing Fetch.</summary>
public sealed class TestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();

    public TestServer(Func<HttpListenerContext, Task> handle)
    {
        Url = $"http://127.0.0.1:{FreePort()}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = ServeAsync(handle);
    }

    public string Url { get; }

    public ValueTask DisposeAsync()
    {
        // Close alone: Stop then Close removes the listener twice, and .NET's managed HttpListener binds the port
        // again to remove it the second time, which fails if another test has just taken that port.
        _listener.Close();
        return ValueTask.CompletedTask;
    }

    public static async Task Reply(HttpListenerContext context, int status, string body, string contentType = "application/json")
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private async Task ServeAsync(Func<HttpListenerContext, Task> handle)
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await handle(context);
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or IOException)
                {
                    // The client went away, as a timeout test means it to.
                }
            });
        }
    }

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
