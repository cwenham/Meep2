using System.Text.Json;
using Meep2.Cli;
using Meep2.Codec;
using Meep2.Meeplang.Parsing;
using Meep2.SDK.Machines;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests;

public class RecordTests
{
    [Test]
    public async Task Record_writes_each_message_with_the_ancestors_the_pipeline_reads()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        var run = await TestRun.Start($$"""
            Numbers to=3 as Src
                Tally step=10
                    Record "{{path}}"
                    WriteLine "{fam.Src.Value}"
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        using var reader = RecordingReader.Open(path);
        var read = reader.ReadSegments().SelectMany(s => s.Read().Messages).ToList();
        await Assert.That(read.Select(r => ((Number)r.Message).Value)).IsEquivalentTo([10, 20, 30]);
        await Assert.That(read.Select(r => ((Number)r.Message.Parent!).Value)).IsEquivalentTo([1, 2, 3]);
        await Assert.That(read[0].Emitter!.Verb).IsEqualTo("Tally");
        await Assert.That(read[0].Message.Fam["Src"]).IsSameReferenceAs(read[0].Message.Parent);
        await Assert.That(reader.Header.Pipeline).IsEqualTo("test");
        await Assert.That(reader.Header.PipelineText!).Contains("Record \"");
        await Assert.That(reader.Header.FamNames).IsEquivalentTo(["Src"]);
        await Assert.That(reader.Header.Recorder!.Verb).IsEqualTo("Record");
        await Assert.That(reader.End!.Messages).IsEqualTo(3L);
    }

    [Test]
    public async Task A_templates_fam_names_count_and_one_reading_fam_by_a_value_keeps_every_ancestor()
    {
        using var folder = new TemporaryFolder();
        var named = Path.Combine(folder.Path, "named.meeprec");
        var any = Path.Combine(folder.Path, "any.meeprec");

        var byName = await TestRun.Start($$$"""
            Numbers to=2 as Src
                Tally step=10 as Totals
                    Tally step=1
                        Render liquid'{{ fam.Src.Value }} {{ fam["Totals"].Value }}'
                            Record "{{{named}}}"
            """);
        var byValue = await TestRun.Start($$$"""
            Numbers to=2 as Src
                Tally step=10 as Totals
                    Tally step=1
                        Render liquid'{{ fam[msg.Kind].Value }}'
                            Record "{{{any}}}"
            """);

        await Assert.That(byName.Diagnostics).IsEmpty();
        using var namedReader = RecordingReader.Open(named);
        await Assert.That(namedReader.Header.FamNames).IsEquivalentTo(["Src", "Totals"]);
        var first = namedReader.ReadSegments().SelectMany(s => s.Read().Messages).First().Message;
        await Assert.That(first.Fam["Src"]).IsTypeOf<Number>();
        await Assert.That(first.Fam["Totals"]).IsTypeOf<Number>();
        await Assert.That(first.Parent).IsTypeOf<MessageStub>();

        await Assert.That(byValue.Diagnostics).Contains(
            "Render's template reads fam by a value, so it could read any of a message's ancestors: Record and meep:// keep the content of them all, as family=full does.");
        using var anyReader = RecordingReader.Open(any);
        await Assert.That(anyReader.Header.FamNames).Contains("*");
        var whole = anyReader.ReadSegments().SelectMany(s => s.Read().Messages).First().Message;
        await Assert.That(whole.Parent).IsTypeOf<Number>();
        await Assert.That(whole.Fam["Src"]).IsTypeOf<Number>();

        var summary = new StringWriter();
        using (var again = RecordingReader.Open(any))
            RecordingPrinter.PrintSummary(again, summary);
        await Assert.That(summary.ToString()).Contains("family: named (every ancestor, as a template reads fam by a value)");
    }

    [Test]
    public async Task An_ancestor_read_after_msg_counts_where_the_loader_doesnt_know_the_messages()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        // Sink doesn't say what it emits, so msg.Anything can't be checked, and Src is only ever read after it.
        var run = await TestRun.Start($$"""
            Numbers to=2 as Src
                Tally step=10
                    Record "{{path}}"
                    Sink
                        WriteLine "{msg.Anything}: {fam.Src.Value}"
            """);

        await Assert.That(run.Diagnostics).Contains("doesn't say what it emits");
        using var reader = RecordingReader.Open(path);
        await Assert.That(reader.Header.FamNames).IsEquivalentTo(["Src"]);
        var recorded = reader.ReadSegments().SelectMany(s => s.Read().Messages).Select(r => r.Message).ToList();
        await Assert.That(recorded.Select(m => (m.Fam["Src"] as Number)?.Value)).IsEquivalentTo(new int?[] { 1, 2 });
    }

    [Test]
    public async Task A_machines_fam_names_count_in_its_conditions_and_its_actions()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        var run = await TestRun.Start($$"""
            machine Door
                start closed
                closed
                    on msg.Value == fam.Src.Value * 10 -> open
                open
                    entry Ring times=fam.Pairs.Value

            Numbers to=1 as Src
                Tally step=2 as Pairs
                    Tally step=10
                        Record "{{path}}"
                        Change Door name="front"
                            Sink
            """, machines: new MemoryMachines());

        await Assert.That(run.Diagnostics).IsEmpty();
        using var reader = RecordingReader.Open(path);
        await Assert.That(reader.Header.FamNames).IsEquivalentTo(["Src", "Pairs"]);
    }

    [Test]
    public async Task A_path_with_a_hole_makes_a_recording_for_each_and_they_are_the_owners_alone()
    {
        using var folder = new TemporaryFolder();

        var run = await TestRun.Start($$"""
            Numbers to=3
                Record "{{folder.Path}}/new/rec-{msg.Value}.meeprec"
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        var files = Directory.GetFiles(Path.Combine(folder.Path, "new")).Order().ToList();
        await Assert.That(string.Join(",", files.Select(Path.GetFileName))).IsEqualTo("rec-1.meeprec,rec-2.meeprec,rec-3.meeprec");
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(File.GetUnixFileMode(files[0])).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await Assert.That(File.GetUnixFileMode(Path.Combine(folder.Path, "new"))).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task A_recording_already_there_is_continued_with_another_run()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");
        var text = $"""
            Numbers to=2
                Record "{path}"
            """;

        await TestRun.Start(text);
        await File.AppendAllTextAsync(path, "\u0002\u0000\u0000"); // a write cut short, which is cut off first
        await TestRun.Start(text);

        using var reader = RecordingReader.Open(path);
        var count = reader.ReadSegments().Sum(s => s.Read().Messages.Count);
        await Assert.That(count).IsEqualTo(4);
        await Assert.That(reader.Runs).IsEqualTo(2);
        await Assert.That(reader.End).IsNotNull();
    }

    [Test]
    public async Task Record_wont_write_over_a_file_that_isnt_a_recording()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("notes.meeprec", "my notes");

        var run = await TestRun.Start($"""
            Numbers to=1
                Record "{path}"
                    Sink as Errors @errors
            """);

        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("my notes");
        var error = (ErrorMessage)run.At("Errors").Single();
        await Assert.That(error.Error).Contains("isn't a Meep recording");
    }

    [Test]
    public async Task Keep_deletes_this_pipelines_old_recordings_and_nothing_else()
    {
        using var folder = new TemporaryFolder();
        var old = Recording(folder, "rec-old.meeprec", "test");
        var others = Recording(folder, "rec-theirs.meeprec", "another");
        var notOne = folder.Write("rec-notes.meeprec", "not a recording");
        var outside = Recording(folder, "elsewhere.meeprec", "test");
        foreach (var file in new[] { old, others, notOne, outside })
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));

        var run = await TestRun.Start($$"""
            Numbers to=1
                Record "{{folder.Path}}/rec-{msg.Value}.meeprec" keep=14d
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(old)).IsFalse();
        await Assert.That(File.Exists(others)).IsTrue();
        await Assert.That(File.Exists(notOne)).IsTrue();
        await Assert.That(File.Exists(outside)).IsTrue();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "rec-1.meeprec"))).IsTrue();
    }

    [Test]
    public async Task Max_deletes_the_oldest_until_they_fit_but_never_the_one_being_written()
    {
        using var folder = new TemporaryFolder();
        var oldest = Recording(folder, "rec-a.meeprec", "test");
        var older = Recording(folder, "rec-b.meeprec", "test");
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-2));
        var size = new FileInfo(older).Length;

        var run = await TestRun.Start($$"""
            Numbers to=1
                Record "{{folder.Path}}/rec-{msg.Value}.meeprec" max={{size * 2}}
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(File.Exists(oldest)).IsFalse();
        await Assert.That(File.Exists(older)).IsTrue();
        await Assert.That(File.Exists(Path.Combine(folder.Path, "rec-1.meeprec"))).IsTrue();
    }

    [Test]
    public async Task Its_parameters_take_sizes_durations_and_what_to_leave_out()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");

        var run = await TestRun.Start($"""
            Numbers to=1
                Record "{path}" bodies=1.5KB max=1GB keep=14d redact="X-Key, X-Token" family=full
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        using var reader = RecordingReader.Open(path);
        await Assert.That(reader.Header.Bodies).IsEqualTo(1536L);
        await Assert.That(reader.Header.Family).IsEqualTo(FamilyRule.Full);
        await Assert.That(reader.Header.Redacted).Contains("X-Token");
        await Assert.That(reader.Header.Redacted).Contains("Authorization");
    }

    [Test]
    public async Task Sizes_are_whole_numbers_of_bytes()
    {
        var diagnostics = new Diagnostics(path: null);

        var tokens = Lexer.Lex("1MB 1.5KB 2GiB 512B 3XB", 1, 1, diagnostics);

        await Assert.That(tokens[0].Value).IsEqualTo((object)1_048_576m);
        await Assert.That(tokens[1].Value).IsEqualTo((object)1536m);
        await Assert.That(tokens[2].Value).IsEqualTo((object)2_147_483_648m);
        await Assert.That(tokens[3].Value).IsEqualTo((object)512m);
        await Assert.That(string.Join("\n", diagnostics.Items)).Contains("B, KB, MB, GB or TB");
    }

    [Test]
    public async Task Meep_replay_prints_a_recording_as_json_lines_and_a_summary()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "rec.meeprec");
        await TestRun.Start($$"""
            Numbers to=3 as Src
                Record "{{path}}"
            """);
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await MeepCommand.RunAsync(["replay", "--print", path], output, error, CancellationToken.None);
        var summary = new StringWriter();
        var summaryCode = await MeepCommand.RunAsync(["replay", path], summary, error, CancellationToken.None);

        await Assert.That(code).IsEqualTo(0);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines.Length).IsEqualTo(3);
        using var first = JsonDocument.Parse(lines[0]);
        await Assert.That(first.RootElement.GetProperty("type").GetString()).IsEqualTo("Number");
        await Assert.That(first.RootElement.GetProperty("emitter").GetString()).IsEqualTo("Src");
        await Assert.That(first.RootElement.GetProperty("fields").GetProperty("Value").GetInt32()).IsEqualTo(1);
        await Assert.That(summaryCode).IsEqualTo(0);
        await Assert.That(summary.ToString()).Contains("3 messages in 1 segment");
        await Assert.That(summary.ToString()).Contains("From: Src.");
    }

    // A recording of one message of 4 KB that doesn't compress, made by a pipeline called `pipeline`.
    private static string Recording(TemporaryFolder folder, string name, string pipeline)
    {
        var path = Path.Combine(folder.Path, name);
        using (var writer = RecordingWriter.Open(path, new RecordingHeader { Pipeline = pipeline }))
            writer.Add(new Word(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(2048))));
        return path;
    }
}
