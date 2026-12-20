# The daemon's log: times and reasons (Q784–Q787)

On 20 December 2026 the system daemon on the iMac was found stopped. launchd said it had run once since the machine started, on 17 December, and had exited with code 0. Its plist's `KeepAlive` restarts it only after a failure, so it had stayed down. Its log, `daemon/daemon.log`, showed the last run ending with "meep daemon has stopped", but no line said when, or why. The run before showed "Stopping, as asked." (a SIGTERM) and the others showed nothing, so the reason could only be inferred: with no SIGTERM line, it had to be a `POST /stop` over the socket.

The likely sender is the test suite. The user's shell sets `MEEP_DAEMON`, `MEEP_CREDENTIAL` and `MEEP_IDENTITY` for the system daemon. Tests that run the `meep` command in-process, such as `The_meep_command_drives_the_daemon`, read them through `DaemonConnection.FromEnvironment`, so `meep start ticker.meep` and `meep daemon stop` went to the system daemon rather than the test's own. That fits the `[ticker]` lines in the system daemon's log. See Q787.

## What was built

- **Times.** `meep daemon` wraps its log in `TimestampedWriter`, which starts each line with the local time and its offset, such as `2026-12-20 19:17:09.123 +00:00`. The CLI's own messages before the daemon starts, such as a settings file that won't load, are stamped too.
- **Reasons.** Before it stops, the daemon writes "meep daemon is stopping, because …":
  - for `POST /stop` (`meep daemon stop`): who asked, and how they reached it: "it was asked by cwenham, the daemon's own user, over the local socket, from process 5860 (meep)", or "… from 192.168.1.20" for a request from the network. The process comes from `LOCAL_PEERPID` on macOS and `SO_PEERCRED` on Linux (`PeerCredentials.ProcessOf`). Its name is looked up while the client is still connected (`ClientOrigin`).
  - for SIGTERM: "it was sent SIGTERM, as kill does, and launchctl or systemctl when they stop its service or the machine shuts down". This replaces "Stopping, as asked." in the daemon's log; `meep run` still says that.
  - for Ctrl+C or SIGINT: "it was interrupted (Ctrl+C, or SIGINT)". The "Press Ctrl+C again" hint is written only when standard error is a terminal, so a log holds only stamped lines.
  - for SIGQUIT (Q785): "it was sent SIGQUIT (Ctrl+\)". .NET raises it as Ctrl+Break, through the same handler as Ctrl+C.
  - for SIGHUP (Q785): "it was sent SIGHUP, as when the terminal it ran in closes". Every `meep` command now stops gracefully on SIGHUP, as on SIGTERM, where before it ended at once.
  - for an exception nothing caught: "because of an error it didn't expect", with its type and message, before the runtime's own report.
- **Tests (Q787).** `NoMeepEnvironment`, a test-session hook, clears every `MEEP_*` variable but `MEEP_LIBRARY_OFFLINE` before the tests run, so they only reach the daemons they start. `DaemonTests` and `WriteBackTests` pass with `MEEP_DAEMON` and the others set, where three of them timed out before.
- **Stopping twice.** `MeepDaemon.StopAsync` called again now waits for the first call's stop to finish, rather than returning at once. Only the first call's reason is written.

## Questions

784. Each line's time is local, with its offset from UTC and milliseconds: `2026-12-20 19:17:09.123 +00:00`. Local time matches what the person sees on their clock, the offset makes it unambiguous, and the milliseconds order Raft messages that come close together. Under systemd, where `JOURNAL_STREAM` is set and the journal stamps each line itself, the daemon doesn't stamp them again. Is this the right format?

     **Recommendation:** As built.

     **Answer:** Yes. *Built: `NoMeepEnvironment`.*

785. Why the daemon stops comes from where the stop starts: the API request, the signal handler in `Program.cs` (through `StopSignal`), or the code embedding `MeepDaemon`, which can pass a reason to `RunAsync` or `StopAsync`. A signal doesn't say who sent it, and .NET doesn't expose `siginfo`'s sender, so a SIGTERM's line names the usual senders instead. Enough, or should the daemon also handle SIGHUP and SIGQUIT, which now end it without a line?

     **Recommendation:** Enough for now. Neither launchd nor systemd sends SIGHUP or SIGQUIT to stop a service.

     **Answer:** Please log SIGHUP and SIGQUIT as well. *Built.*

786. A stop over the socket names the client's credential key ID (or the daemon's own user), the process ID and its name, or the address it came from. The full command line, such as `meep daemon stop`, would say more, but reading another user's command line needs `sysctl KERN_PROCARGS2` on macOS, which a non-root daemon may be refused. Is the process name enough?

     **Recommendation:** The name is enough; with the time, it finds the culprit.

     **Answer:** As recommended.

787. The tests that run the `meep` command in-process read `MEEP_DAEMON`, `MEEP_CREDENTIAL` and `MEEP_IDENTITY` from the environment, so a test run from the user's shell can start pipelines on, and stop, the system daemon. That is probably how it stopped on 17 December. Should the tests clear those variables before they run (for example in a `[Before(TestSession)]` hook), so they only ever reach the daemons they start?

     **Recommendation:** Yes. It also ends the three timeouts noted when the suite is run without `env -u`.

     **Answer:** Yes.
