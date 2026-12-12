using Meep2.Client;
using Meep2.Shared;
using Meep2.Mcp;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(MeepMcpOptions.Usage);
    return 0;
}
if (args is ["--version"])
{
    Console.WriteLine(typeof(MeepMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
    return 0;
}

MeepMcpOptions options;
try
{
    options = MeepMcpOptions.Parse(args);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

var home = Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } configured
    ? configured
    : Path.Combine(HomeFolder.Path, ".meep");

using var client = new DaemonClient(DaemonConnection.FromEnvironment(home));
try
{
    await MeepMcpServer.RunAsync(options, client);
    return 0;
}
catch (OperationCanceledException)
{
    return 0;
}
catch (DaemonException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"meep-mcp stopped: {exception.Message}");
    return 1;
}
