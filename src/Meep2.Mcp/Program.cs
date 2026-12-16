using Meep2.Client;
using Meep2.Mcp;
using Meep2.Shared;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(MeepMcpOptions.Usage);
    Console.WriteLine();
    Console.WriteLine(MeepMcpGatewayOptions.Usage);
    return 0;
}
if (args is ["--version"])
{
    Console.WriteLine(Version());
    return 0;
}

var home = Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } configured
    ? configured
    : Path.Combine(HomeFolder.Path, ".meep");

if (args is ["pipelines", "--help"] or ["pipelines", "-h"])
{
    Console.WriteLine(MeepMcpGatewayOptions.Usage);
    return 0;
}
if (args is ["pipelines", "--version"])
{
    Console.WriteLine(Version());
    return 0;
}

if (args.Length > 0 && args[0] == "pipelines")
{
    return await RunGatewayAsync(args[1..], home);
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

if (options.WhyNoStart is { } noStart)
    Console.Error.WriteLine(noStart);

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

async Task<int> RunGatewayAsync(string[] gatewayArgs, string meepHome)
{
    MeepMcpGatewayCommand command;
    MeepMcpGatewayOptions gatewayOptions;
    try
    {
        command = MeepMcpGatewayCommand.Parse(gatewayArgs, meepHome);
        if (command.ServersPath is { } configPath)
        {
            gatewayOptions = MeepMcpGatewayOptions.Load(configPath);
        }
        else
        {
            using var discovery = new DaemonClient(DaemonConnection.FromEnvironment(meepHome));
            gatewayOptions = await MeepMcpGatewayDiscovery.DiscoverAsync(discovery, Console.Error.WriteLine);
        }
    }
    catch (MeepMcpConfigException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 2;
    }
    catch (DaemonException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 1;
    }

    await using var tokens = new GatewayTokenSource(meepHome);
    try
    {
        if (command.Http is { } http)
        {
            var httpToken = await tokens.GetAsync(command.HttpToken!);
            await MeepMcpGatewayServer.RunHttpAsync(gatewayOptions, tokens.GetAsync, http, httpToken);
        }
        else
        {
            await MeepMcpGatewayServer.RunAsync(gatewayOptions, tokens.GetAsync);
        }
        return 0;
    }
    catch (OperationCanceledException)
    {
        return 0;
    }
    catch (MeepMcpConfigException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"meep-mcp pipelines stopped: {exception.Message}");
        return 1;
    }
}

static string Version() => typeof(MeepMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
