namespace Meep2.Runtime.Internal;

/// <summary>
/// Holds a pipeline open for a module with something of its own to wait for (<see cref="SDK.Modules.ModuleContext.HoldOpen"/>),
/// until it's disposed or the pipeline is told to stop, whichever is first.
/// </summary>
internal sealed class PipelineHold : IDisposable
{
    private readonly Pipeline _pipeline;
    private readonly CancellationTokenRegistration _stopping;
    private int _holds;

    public PipelineHold(Pipeline pipeline)
    {
        _pipeline = pipeline;
        _holds = pipeline.TryHold() ? 1 : 0;
        _stopping = pipeline.StoppingToken.Register(static hold => ((PipelineHold)hold!).LetGo(), this);
    }

    public void Dispose()
    {
        _stopping.Unregister();
        LetGo();
    }

    private void LetGo()
    {
        if (Interlocked.Exchange(ref _holds, 0) == 1)
            _pipeline.ReleaseHold();
    }
}
