using System.Collections.Concurrent;
using System.Net;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>A plugin's request is answered by an ordinary Send, through the public reply lease (Q633).</summary>
public class ReplyLeaseTests
{
    /// <summary>Emits each message with the same lease, holding it until all have gone out.</summary>
    private sealed class Leasing(Lease lease, params Message[] messages) : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            using var hold = messages.Length > 1 ? lease.Hold() : null;
            foreach (var message in messages)
                context.Emit(message, lease);
            return Task.CompletedTask;
        }
    }

    /// <summary>A lease that records the reply, and refuses a second one as a real protocol server would.</summary>
    private sealed class FakeReplyLease(Exit exit) : Lease, IReplyLease
    {
        private int _replies;

        public FakeReplyLease() : this(Exit.Somewhere(encrypted: false))
        {
        }

        public Exit Exit => exit;

        public TaskCompletionSource<Reply> Replied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Replies => Volatile.Read(ref _replies);

        public Task ReplyAsync(Message message, string? text, int status, string? contentType, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _replies) > 1)
                throw new InvalidOperationException("The request has already been answered.");
            Replied.TrySetResult(new Reply(message, text, status, contentType));
            return Task.CompletedTask;
        }

        protected override ValueTask OnClosedAsync() => ValueTask.CompletedTask;
    }

    private sealed record Reply(Message Message, string? Text, int Status, string? ContentType);

    [Test]
    public async Task Send_replies_through_a_plugins_lease()
    {
        var lease = new FakeReplyLease();
        var word = new Word("hello");
        var builder = new PipelineBuilder();
        builder.Chain(
            builder.AddSource(() => new Leasing(lease, word)),
            builder.Add(() => new SendReply(new SendReplyParameters { Text = Computed<string>.Constant("ok") })));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());

        var reply = await lease.Replied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(reply.Message).IsSameReferenceAs(word);
        await Assert.That(reply.Text).IsEqualTo("ok");
        await Assert.That(reply.Status).IsEqualTo(200);
        await Assert.That(reply.ContentType).IsNull();
        await Assert.That(lease.Replies).IsEqualTo(1);
    }

    [Test]
    public async Task Send_answers_an_error_through_a_plugins_lease_as_a_500()
    {
        var lease = new FakeReplyLease();
        var builder = new PipelineBuilder();
        builder.Chain(
            builder.AddSource(() => new Leasing(lease, new ErrorMessage { Error = "boom" })),
            builder.Add(() => new SendReply(new SendReplyParameters())));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());

        var reply = await lease.Replied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(reply.Text).IsEqualTo("Something went wrong.");
        await Assert.That(reply.Status).IsEqualTo(500);
        await Assert.That(reply.ContentType).IsNotNull();
        await Assert.That(reply.ContentType!.StartsWith("text/plain", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task A_second_reply_is_reported_without_escaping()
    {
        var lease = new FakeReplyLease();
        var errors = new ConcurrentQueue<ErrorMessage>();
        var builder = new PipelineBuilder("Test", PipelineOptions.Default with { UnhandledError = errors.Enqueue });
        builder.Chain(
            builder.AddSource(() => new Leasing(lease, new Word("first"), new Word("second"))),
            builder.Add(() => new SendReply(new SendReplyParameters { Text = Computed<string>.Constant("ok") })));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        await Wait.For(lease.Closed);

        await Assert.That(lease.Replies).IsEqualTo(2);
        await Assert.That(errors.Any(error => error.Error.Contains("Couldn't reply to", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Arguments("127.0.0.1", null, true)]
    [Arguments("127.0.0.1", "203.0.113.9", false)]
    [Arguments("192.168.1.20", null, false)]
    public async Task A_plugins_lease_can_say_where_its_client_is(string address, string? forwardedFor, bool answered)
    {
        var lease = new FakeReplyLease(Exit.ToClient(IPAddress.Parse(address), encrypted: false, name => name == "X-Forwarded-For" ? forwardedFor : null));
        var errors = new ConcurrentQueue<ErrorMessage>();
        var builder = new PipelineBuilder("Test", PipelineOptions.Default with { UnhandledError = errors.Enqueue });
        builder.Chain(
            builder.AddSource(() => new Leasing(lease, new Word("swordfish") { Sensitivity = Sensitivity.Compromising })),
            builder.Add(() => new SendReply(new SendReplyParameters())));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        await Wait.For(lease.Closed);

        await Assert.That(lease.Replies).IsEqualTo(answered ? 1 : 0);
        await Assert.That(errors.OfType<NotCleared>().Count()).IsEqualTo(answered ? 0 : 1);
    }
}
