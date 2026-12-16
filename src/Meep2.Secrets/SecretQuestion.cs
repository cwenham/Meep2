using Meep2.SDK.Secrets;

namespace Meep2.Secrets;

/// <summary>
/// What the person running a pipeline is asked when a module reads a secret its allow-list doesn't name (Q675): which
/// secret, who is asking, and the entry that answering "always" adds.
/// </summary>
/// <param name="Secret">The secret asked for.</param>
/// <param name="Asker">The module, its pipeline and who vouches for it, and its plugin.</param>
/// <param name="Entry">The allow-list entry that would let exactly this asker read it, as in <c>pipeline:newsletter</c>.</param>
public sealed record SecretQuestion(SecretName Secret, SecretAsker Asker, string Entry)
{
    /// <summary>
    /// The question in words, for a terminal: "newsletter asks for the secret "deepseek", for Prompt #2 from
    /// Meep.Agents. It's yours, as it's your own file on this machine."
    /// </summary>
    public override string ToString()
    {
        var module = Asker.Plugin is { Length: > 0 } plugin ? $"{Asker.Module} from {plugin}" : Asker.Module.ToString();
        return $"{Asker.Pipeline} asks for the secret \"{Secret.Value}\", for {module}. {Credential(Asker)}";
    }

    // Who vouches for the pipeline, as a sentence.
    private static string Credential(SecretAsker asker)
    {
        var credential = asker.Credential;
        return credential.Vouch switch
        {
            SDK.Security.PipelineVouch.Signer => $"It's signed by {credential.Holder} ({credential.KeyFingerprint}).",
            SDK.Security.PipelineVouch.Owner when credential.StartedBy is { } starter => $"It was started by {starter} ({credential.StarterFingerprint}).",
            SDK.Security.PipelineVouch.Owner => $"It's yours, as {credential.Why}.",
            _ => $"Nobody vouches for it, as {credential.Why}.",
        };
    }
}

/// <summary>The person's answer to a <see cref="SecretQuestion"/>.</summary>
public enum SecretAnswer
{
    /// <summary>Refuse, as the allow-list does, and don't ask again this run.</summary>
    No,

    /// <summary>Allow it until this run ends, without changing the vault.</summary>
    ThisRun,

    /// <summary>Add <see cref="SecretQuestion.Entry"/> to the secret's allow-list.</summary>
    Always,
}
