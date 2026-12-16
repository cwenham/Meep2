using System.Runtime.ExceptionServices;
using Meep2.Runtime;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Hosting;

/// <summary>
/// Runs each <see cref="BuiltPipeline"/> it receives until that pipeline halts, or stops it when this module's own
/// pipeline is asked to stop: the host, as a module. A pipeline that its error policy stopped, or that failed, is
/// started again if its policy says to (<see cref="ErrorPolicy.RestartPipeline"/>), and otherwise becomes a
/// <see cref="PipelineStoppedMessage"/>, or for a failure, this module's own error.
/// </summary>
/// <param name="diagnostics">Where warnings and restarts are written, such as standard error, if anywhere.</param>
/// <param name="running">Told about each pipeline once it's running, as the daemon is, so it can watch and stop it. A restarted pipeline is a new one.</param>
/// <param name="restarting">Told when a pipeline is about to be restarted.</param>
/// <param name="starting">
/// Awaited before each pipeline starts, a restarted one included: as <c>meep run</c> and the daemon open the vault, so a
/// passphrase is asked for before the pipeline's output begins (Q676). If it throws, the pipeline isn't started, and
/// isn't restarted either: what it lacked won't come of waiting.
/// </param>
public sealed class Host(TextWriter? diagnostics = null, Action<BuiltPipeline>? running = null, Action<PipelineRestarting>? restarting = null, Func<BuiltPipeline, CancellationToken, ValueTask>? starting = null)
    : AInflection<BuiltPipeline>
{
    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(BuiltPipeline message, ModuleContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (diagnostics is not null)
            {
                foreach (var warning in message.Warnings)
                    await diagnostics.WriteLineAsync(warning.ToString()).ConfigureAwait(false);
            }
            var current = message;
            var restarts = new List<DateTimeOffset>();
            while (true)
            {
                var (reason, failure, unstarted) = await RunOnceAsync(current, context).ConfigureAwait(false);
                var pipeline = current.Pipeline;

                // A standby pipeline this daemon no longer runs is built again, to stand by (standby.md). It isn't a
                // failure, so it counts against no restart policy.
                if (pipeline.StandbyLost && failure is null && !context.Stopping.IsCancellationRequested && current.Rebuild is not null)
                {
                    if (diagnostics is not null)
                        await diagnostics.WriteLineAsync($"{pipeline.Name} stands by again: {reason}.").ConfigureAwait(false);
                    current = current.Rebuilt();
                    continue;
                }
                if (reason is null)
                    return; // it finished, or was asked to stop

                var policy = pipeline.Options.ErrorPolicy.RestartPipeline;
                if (context.Stopping.IsCancellationRequested || unstarted || policy is null || current.Rebuild is null || !policy.Allows(restarts, DateTimeOffset.UtcNow))
                {
                    failure?.Throw();
                    var tried = restarts.Count == 0 ? "" : restarts.Count == 1 ? " It had been restarted once." : $" It had been restarted {restarts.Count} times.";
                    context.Emit(new PipelineStoppedMessage { Error = $"{pipeline.Name} was stopped, because {reason}.{tried}", Reason = reason });
                    return;
                }

                restarts.Add(DateTimeOffset.UtcNow);
                var restart = new PipelineRestarting(pipeline.Name, reason, policy.Delay, restarts.Count, policy);
                restarting?.Invoke(restart);
                if (diagnostics is not null)
                    await diagnostics.WriteLineAsync(restart.ToString()).ConfigureAwait(false);
                try
                {
                    await Task.Delay(policy.Delay, context.Stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // asked to stop while waiting
                }
                current = current.Rebuilt();
            }
        }
        finally
        {
            // A pipeline changed while it ran may hold other plugins than it started with.
            Build.Release(message.Live?.Holds ?? message.Holds);
        }
    }

    // Runs a pipeline until it halts. Returns why it stopped, if its error policy stopped it or it failed, and whether
    // it failed before it started.
    private async Task<(string? Reason, ExceptionDispatchInfo? Failure, bool Unstarted)> RunOnceAsync(BuiltPipeline built, ModuleContext context)
    {
        await using var pipeline = built.Pipeline;
        if (starting is not null)
        {
            try
            {
                await starting(built, context.Stopping).ConfigureAwait(false);
            }
            catch (Exception exception) when (!context.Stopping.IsCancellationRequested)
            {
                var unstarted = new PipelineNotStartedException($"{pipeline.Name} wasn't started: {exception.Message}", exception);
                return ($"it wasn't started: {exception.Message}", ExceptionDispatchInfo.Capture(unstarted), true);
            }
        }
        try
        {
            var run = pipeline.RunAsync(context.Stopping);
            running?.Invoke(built);
            await run.ConfigureAwait(false);
        }
        catch (Exception exception) when (!context.Stopping.IsCancellationRequested)
        {
            return ($"it failed: {exception.Message}", ExceptionDispatchInfo.Capture(exception), false);
        }
        return (pipeline.StoppedBecause, null, false);
    }
}

/// <summary>A pipeline <see cref="Host"/> didn't start, because the step before it started failed.</summary>
public sealed class PipelineNotStartedException(string message, Exception innerException) : Exception(message, innerException);
