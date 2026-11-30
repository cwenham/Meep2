namespace Meep2.Cli;

/// <summary>
/// Who meep daemon install sets the daemon up for: you, as a service that starts when you log in, or with
/// <c>--system --user &lt;name&gt;</c>, a user of its own, as a system service that starts with the machine.
/// </summary>
/// <param name="System">Whether it's a system service.</param>
/// <param name="User">The user a system service runs as.</param>
/// <param name="Rest">The words left for the daemon's own options and files.</param>
internal sealed record ServiceTarget(bool System, string? User, string[] Rest)
{
    /// <summary>Takes --system and --user from the words. Returns null, having said why, if they don't go together.</summary>
    public static ServiceTarget? Parse(string[] words, TextWriter error)
    {
        var system = false;
        string? user = null;
        var rest = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            switch (words[i])
            {
                case "--system":
                    system = true;
                    break;
                case "--user" when i + 1 < words.Length && !words[i + 1].StartsWith('-'):
                    user = words[++i];
                    break;
                case "--user":
                    error.WriteLine("--user needs the name of the user the daemon runs as, such as meep.");
                    return null;
                default:
                    rest.Add(words[i]);
                    break;
            }
        }
        if (system != (user is not null))
        {
            error.WriteLine("--system and --user go together: sudo meep daemon install --system --user meep runs the daemon as meep, starting when this machine starts.");
            return null;
        }
        return new ServiceTarget(system, user, [.. rest]);
    }
}
