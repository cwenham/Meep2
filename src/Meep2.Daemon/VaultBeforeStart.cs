using Meep2.Meeplang.Hosting;
using Meep2.SDK.Security;
using Meep2.Secrets;

namespace Meep2.Daemon;

/// <summary>
/// The step a host takes before a pipeline starts (<see cref="Host"/>'s <c>starting</c>): if any of its verbs says it
/// reads secrets, the vault is opened now, so a passphrase is asked for before the pipeline's output begins, and a
/// pipeline that couldn't read its secrets isn't started at all (Q676). A branch that reads a secret is assumed to need
/// it. With no vault, the pipeline starts, as nothing can be opened and some verbs read a secret only if given one.
/// For verbs that only want keys of their own (<see cref="SDK.Modules.UsesOwnKeyAttribute"/>), as Learn does, it's opened
/// if it can be, and the pipeline starts either way.
/// </summary>
public static class VaultBeforeStart
{
    /// <summary>The step, for a <see cref="Host"/>.</summary>
    /// <param name="secrets">The host's vault.</param>
    /// <param name="attempts">How many times a wrong passphrase may be given: three on a terminal, one where nobody is asked.</param>
    public static Func<BuiltPipeline, CancellationToken, ValueTask> Opening(SecretStoreProvider secrets, int attempts)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return async (built, cancellationToken) =>
        {
            if (built.ModulesDeclaring(MeepPermissions.SecretsRead) is not { Count: > 0 } readers)
            {
                if (built.ModulesUsingOwnKeys.Count > 0)
                    await secrets.OpenForOwnKeysAsync(attempts, cancellationToken).ConfigureAwait(false);
                return;
            }
            try
            {
                await secrets.OpenNowAsync(attempts, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretStoreException exception)
            {
                var who = readers.Count == 1 ? $"{readers[0]} reads" : $"{string.Join(", ", readers.Take(readers.Count - 1))} and {readers[^1]} read";
                throw new SecretStoreException($"{who} secrets, and the vault couldn't be opened: {exception.Message}", exception);
            }
        };
    }
}
