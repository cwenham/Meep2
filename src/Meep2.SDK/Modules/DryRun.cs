using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// What a dry run (<c>meep run --dry</c>, record-replay.md Q437) stubs: modules that would change something outside
/// the pipeline don't act, and say what they would have done instead (<see cref="WouldHave"/>).
/// </summary>
public enum DryRun
{
    /// <summary>Not a dry run: every module acts.</summary>
    Off,

    /// <summary><c>--dry</c>: outlets (Send, Save, WriteLine, Record, a plugin's) and Run are stubbed. Fetch still fetches.</summary>
    Outlets,

    /// <summary><c>--dry=all</c>: Fetch is stubbed too.</summary>
    All,
}

/// <summary>
/// Says from which kind of dry run on a verb is stubbed, for one that isn't an outlet but acts on the world, as Run
/// does (<c>[StubbedWhenDry(DryRun.Outlets)]</c>), or one stubbed only by <c>--dry=all</c>, as Fetch is. Every
/// <see cref="VerbRole.Outlet"/> is stubbed by <c>--dry</c> without it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class StubbedWhenDryAttribute(DryRun from) : Attribute
{
    /// <summary>The least dry run that stubs it.</summary>
    public DryRun From { get; } = from;
}

/// <summary>Makes the stand-ins a dry run puts in place of the modules it stubs.</summary>
public static class DryRunStubs
{
    /// <summary>
    /// A module that takes what <paramref name="moduleType"/> takes, passes it on if that's a passthrough, and for
    /// each message says what it would have done (<see cref="ModuleContext.WouldHave"/>), at the target
    /// <paramref name="target"/> works out from what's written, such as the file a Save names. It stands behind the
    /// same gate as the module, so a message refused there is refused here.
    /// </summary>
    /// <param name="moduleType">The module it stands in for: an <see cref="AInflection{TIn}"/>.</param>
    /// <param name="target">Works out, for a message, what the module would have acted on, or null if it can't say.</param>
    public static AInflection For(Type moduleType, Func<Message, string?> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return For(moduleType, (message, _) => new DryAction(target(message)), inner: null);
    }

    /// <summary>
    /// A stand-in, as <see cref="For(Type, Func{Message, string?})"/> makes, that asks <paramref name="module"/>, made
    /// with its parameters, what it would act on and whether it would be refused (Q445, Q446). The module is never
    /// started, and never handles a message; it's disposed with the stand-in.
    /// </summary>
    public static AInflection For(IDryTarget module)
    {
        ArgumentNullException.ThrowIfNull(module);
        return For(module.GetType(), module.Dry, inner: module);
    }

    private static Stub For(Type moduleType, Func<Message, ModuleContext, DryAction> dry, object? inner)
    {
        ArgumentNullException.ThrowIfNull(moduleType);
        Type? input = null;
        var passthrough = false;
        for (var type = moduleType; type is not null; type = type.BaseType)
        {
            if (!type.IsGenericType)
                continue;
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(APassthrough<>))
                passthrough = true;
            if (definition == typeof(AInflection<>))
                input ??= type.GetGenericArguments()[0];
        }
        return new Stub(moduleType, input ?? typeof(Message), passthrough, dry, inner);
    }

    private sealed class Stub(Type moduleType, Type input, bool passthrough, Func<Message, ModuleContext, DryAction> dry, object? inner)
        : AInflection, IAsyncDisposable
    {
        internal override Type InputType => input;

        internal override bool IsPassthrough => passthrough;

        internal override Type ModuleType => moduleType;

        internal override bool Accepts(Message message) => input.IsInstanceOfType(message);

        internal override ValueTask Handle(Message message, ModuleContext context, CancellationToken cancellationToken)
        {
            // What another stub would have done never reaches this module in a run that isn't dry.
            if (message is WouldHave)
                return ValueTask.CompletedTask;
            DryAction action;
            try
            {
                action = dry(message, context);
            }
            catch (EvaluationException exception)
            {
                action = new DryAction($"(couldn't work it out: {exception.Message})");
            }
            context.WouldHave(message, action.Target, emit: !passthrough, action.Refused);
            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (inner is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (inner is IDisposable disposable)
                disposable.Dispose();
        }
    }
}
