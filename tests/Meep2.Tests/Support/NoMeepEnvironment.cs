namespace Meep2.Tests.Support;

/// <summary>
/// Clears the <c>MEEP_*</c> variables of the shell the tests run from (Q787). A shell set up for a system daemon has
/// <c>MEEP_DAEMON</c>, <c>MEEP_CREDENTIAL</c> and <c>MEEP_IDENTITY</c>, and the tests that run the <c>meep</c> command
/// in-process would otherwise start pipelines on that daemon, and stop it, rather than reaching the daemons they start.
/// Only <c>MEEP_LIBRARY_OFFLINE</c> is left, which <see cref="Offline"/> sets for the tests themselves.
/// </summary>
public static class NoMeepEnvironment
{
    [Before(HookType.TestSession)]
    public static void ClearTheShellsMeepVariables()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>())
            if (name.StartsWith("MEEP_", StringComparison.Ordinal) && name != "MEEP_LIBRARY_OFFLINE")
                Environment.SetEnvironmentVariable(name, null);
    }
}
