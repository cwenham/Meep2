using System.Runtime.InteropServices;
using Meep2.Cli;
using Meep2.Shared;

// meep run --detach's background process sends its output to a log, before anything is written.
Detaching.Begin(args);

// A plugin's requests to this machine, and the telemetry exporter's, go straight there too, as Meep's own do (Q993).
ProxyToOthers.MakeUsual();

// The first Ctrl+C, or a kill, asks the pipeline to stop, letting messages already in it finish. A second Ctrl+C
// quits at once. StopSignal keeps why, for meep daemon's log (Q785).
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (stop.IsCancellationRequested)
        return;
    e.Cancel = true;
    // .NET raises SIGQUIT here too, as Ctrl+Break.
    var reason = e.SpecialKey == ConsoleSpecialKey.ControlBreak ? "it was sent SIGQUIT (Ctrl+\\)" : "it was interrupted (Ctrl+C, or SIGINT)";
    // The hint is for someone at a terminal; a log already says why, with its time.
    StopSignal.Raise(reason, "Stopping. Press Ctrl+C again to quit at once.", always: !Console.IsErrorRedirected);
    stop.Cancel();
};
using var terminate = StopOn(PosixSignal.SIGTERM,
    "it was sent SIGTERM, as kill does, and launchctl or systemctl when they stop its service or the machine shuts down", "Stopping, as asked.");
using var hangUp = StopOn(PosixSignal.SIGHUP, "it was sent SIGHUP, as when the terminal it ran in closes", "Stopping, as the terminal closed.");

return await MeepCommand.RunAsync(args, Console.Out, Console.Error, stop.Token);

// Stops gracefully, rather than at once, on a signal, saying why.
PosixSignalRegistration? StopOn(PosixSignal signal, string reason, string announcement) =>
    OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(signal, context =>
    {
        if (stop.IsCancellationRequested)
            return;
        context.Cancel = true;
        StopSignal.Raise(reason, announcement);
        stop.Cancel();
    });
