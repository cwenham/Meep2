using Meep2.SDK.Machines;

namespace Meep2.Runtime.Machines;

/// <summary>
/// A folder's machines, opened the first time a <c>Change</c> or <c>Check</c> asks, so a daemon or <c>meep run</c>
/// whose pipelines have no machines never takes the folder's lock. One that can't be opened, as when another process
/// has it, is a <see cref="MachineStoreException"/> saying so each time it's asked.
/// </summary>
public sealed class LocalMachinesWhenUsed(string folder, bool sync = true) : IMachineStore, IDisposable
{
    private readonly Lazy<LocalMachines> _local = new(() => LocalMachines.Open(folder, sync), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The folder.</summary>
    public string Folder => folder;

    /// <inheritdoc/>
    public string Describe => "this machine";

    /// <summary>The machines, opened now if they weren't.</summary>
    /// <exception cref="MachineStoreException">They couldn't be opened; the message says why.</exception>
    public LocalMachines Opened
    {
        get
        {
            try
            {
                return _local.Value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new MachineStoreException($"the machines in {folder} couldn't be opened: {e.Message}", e);
            }
        }
    }

    /// <inheritdoc/>
    public MachineRecord? Read(MachineKey key) => Opened.Read(key);

    /// <inheritdoc/>
    public ModelDeclared? Declared(string model) => Opened.Declared(model);

    /// <inheritdoc/>
    public ValueTask<MachineCommit> MoveAsync(MachineMove move, CancellationToken cancellationToken) => Opened.MoveAsync(move, cancellationToken);

    /// <inheritdoc/>
    public ValueTask DeclareAsync(string model, string hash, string by, CancellationToken cancellationToken) => Opened.DeclareAsync(model, hash, by, cancellationToken);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_local.IsValueCreated)
            _local.Value.Dispose();
    }
}
