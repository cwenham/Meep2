using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meep2.Codec;
using Meep2.Meeplang.Hosting;
using Meep2.Modules;
using Meep2.Modules.Auditing;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Tests.Support;
using static Meep2.Tests.Support.Recordings;
using Meep2.SDK.Library;

namespace Meep2.Tests;

public class CodecTests
{
    // Types with tests of their own below, or that never reach a pipeline's modules.
    private static readonly HashSet<string> s_byHand =
    [
        nameof(Credential), nameof(Grant), nameof(Certificate), nameof(ConnectionProof), nameof(VerifiedMessage),
        nameof(PipelineCredential), nameof(AuthorityKey), nameof(Permission), nameof(PermissionDenied),
        nameof(MessageStub), nameof(RecordedMessage), "StandIn",
        // The bootstrap pipeline's own messages hold a running pipeline or its registry: see the test below.
        nameof(BuiltPipeline), nameof(ParsedPipeline),
        // Made from what Extract read, and tested in ExtractTests.
        nameof(RegexMatch), nameof(CsvRow), nameof(XmlNode),
    ];

    [Test]
    public async Task Every_built_in_message_type_reads_back_as_it_was_written()
    {
        Type[] assemblies = [typeof(Message), typeof(Pipeline), typeof(HttpRequest), typeof(PipelineText), typeof(RecordedMessage)];
        var types = assemblies.Select(t => t.Assembly).Distinct()
            .SelectMany(a => a.GetTypes())
            .Where(t => typeof(Message).IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters && !s_byHand.Contains(t.Name))
            .Append(typeof(Nested))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
        var problems = new List<string>();
        var written = new List<Message>();
        foreach (var type in types)
        {
            if (Samples.Make(type) is { } sample)
                written.Add(Emitted(sample, Module(written.Count + 1, "Make", type.Name)));
            else
                problems.Add($"{type.Name}: can't make a sample");
        }

        var read = RoundTrip(written);

        await Assert.That(read.Count).IsEqualTo(written.Count);
        for (var i = 0; i < written.Count; i++)
        {
            var message = read[i].Message;
            if (message is MessageStub stub)
                problems.Add($"{written[i].GetType().Name}: read back as a stub: {stub.Why}");
            else if (Samples.Difference(written[i], message) is { } why)
                problems.Add($"{written[i].GetType().Name}: {why}");
            else if (message.Id != written[i].Id || message.Created != written[i].Created || message.EmittedBy?.Name != written[i].EmittedBy?.Name)
                problems.Add($"{written[i].GetType().Name}: its ID, time or emitter differs");
        }
        await Assert.That(types.Count).IsGreaterThan(25);
        await Assert.That(string.Join("\n", problems)).IsEqualTo("");
    }

    [Test]
    public async Task The_bootstrap_pipelines_messages_are_written_without_what_lives_in_this_process()
    {
        var built = Emitted(new BuiltPipeline(null!, []), Module(4, "Build"));
        var parsed = Emitted(new ParsedPipeline(Script.Parse("Timer interval=1s\n-> Print")), Module(3, "Parse"));

        var read = RoundTrip([built, parsed]).Select(r => r.Message).ToList();

        await Assert.That(read[0]).IsTypeOf<MessageStub>();
        await Assert.That(((MessageStub)read[0]).Why!).Contains("BuiltPipeline couldn't be read");
        await Assert.That(read[0].Id).IsEqualTo(built.Id);
        await Assert.That(read[1].Id).IsEqualTo(parsed.Id);
    }

    [Test]
    public async Task A_segment_writer_emptied_between_messages_writes_each_as_a_new_one_would()
    {
        var source = Emitted(new TextMessage("first"), Module(1, "Listen", "Door"));
        var child = Emitted(new TextMessage("second"), Module(2, "Map"), source);
        var other = Emitted(Samples.Make(typeof(HttpRequest))!, Module(3, "Http"));
        var options = WriteOptions.Default;

        var segment = new SegmentWriter(options, 16);
        var reused = new List<byte[]>();
        foreach (var message in new Message[] { child, other, source })
        {
            segment.Reset();
            segment.Add(message);
            reused.Add(segment.Finish());
        }

        await Assert.That(reused[0]).IsEquivalentTo(PeerMessages.Write([child], options));
        await Assert.That(reused[1]).IsEquivalentTo(PeerMessages.Write([other], options));
        await Assert.That(reused[2]).IsEquivalentTo(PeerMessages.Write([source], options));
        await Assert.That(segment.RecordedCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_message_keeps_its_ID_time_emitter_parents_and_lifetime()
    {
        var source = Emitted(new TextMessage("first"), Module(1, "Listen", "Door"));
        var child = Emitted(new TextMessage("second"), Module(2, "Map"), source);
        child.ExpiresTimestamp = TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency * 30;

        var read = RoundTrip([source, child]);

        var first = read[0];
        var second = read[1];
        await Assert.That(first.Message.Id).IsEqualTo(source.Id);
        await Assert.That(first.Message.Created).IsEqualTo(source.Created);
        await Assert.That(first.Emitter).IsEqualTo(new RecordedModule(1, "Listen", "Door", null));
        await Assert.That(first.Lifetime).IsNull();
        await Assert.That(second.Message.Parent).IsSameReferenceAs(first.Message);
        await Assert.That(second.Lifetime!.Value.TotalSeconds).IsBetween(25, 31);
        await Assert.That(second.Message.ExpiresTimestamp).IsNotEqualTo(0L);
        await Assert.That(second.Message.EmittedBy!.Verb).IsEqualTo("Map");
    }

    [Test]
    public async Task Ancestors_are_stubs_except_those_named_in_a_fam()
    {
        var request = Emitted(new TextMessage("the request"), Module(1, "Listen", "Req"));
        var parsed = Emitted(new TextMessage("parsed"), Module(2, "Parse"), request);
        var mapped = Emitted(new TextMessage("mapped"), Module(3, "Map"), parsed);

        var named = RoundTrip([mapped], WriteOptions.Default with { FamNames = new HashSet<string> { "Req" } }).Single().Message;
        var full = RoundTrip([mapped], WriteOptions.Default with { Family = FamilyRule.Full }).Single().Message;
        var stubs = RoundTrip([mapped], WriteOptions.Default with { Family = FamilyRule.Stubs, FamNames = new HashSet<string> { "Req" } }).Single().Message;

        await Assert.That(named.Parent).IsTypeOf<MessageStub>();
        await Assert.That(named.Parent!.Parent).IsTypeOf<TextMessage>();
        await Assert.That(((TextMessage)named.Parent!.Parent!).Text).IsEqualTo("the request");
        await Assert.That(named.Fam["Req"]).IsSameReferenceAs(named.Parent!.Parent);
        await Assert.That(named.Fam["Parse"]!.Id).IsEqualTo(parsed.Id);
        await Assert.That(full.Parent).IsTypeOf<TextMessage>();
        await Assert.That(stubs.Parent!.Parent).IsTypeOf<MessageStub>();
        await Assert.That(stubs.Fam["Req"]!.Id).IsEqualTo(request.Id);
    }

    [Test]
    public async Task A_message_held_as_a_field_is_the_same_message_as_its_parent()
    {
        var left = Emitted(new TextMessage("left"), Module(1, "Listen", "L"));
        var right = Emitted(new TextMessage("right"), Module(2, "Listen", "R"));
        var zipped = Emitted(new Zipped(left, right), Module(3, "Zip"), left, right);

        var read = (Zipped)RoundTrip([zipped]).Single().Message;

        await Assert.That(read.Left).IsSameReferenceAs(read.Parents[0]);
        await Assert.That(((TextMessage)read.Right).Text).IsEqualTo("right");
    }

    [Test]
    public async Task A_parent_that_is_also_an_ancestor_of_another_parent_is_written_first()
    {
        // As what a module makes of a message from a Listen is: made from the message, and from the proof before it.
        var proof = Recordings.Emitted(new Number(1), Recordings.Module(1, "Listen"));
        var taken = Recordings.Emitted(new Number(2), Recordings.Module(1, "Listen"), proof);
        var made = Recordings.Emitted(new Number(3), Recordings.Module(2, "Tally"), proof, taken);

        var read = Recordings.RoundTrip([made]).Single().Message;

        await Assert.That(read.Parents.Select(p => p.Id)).IsEquivalentTo([proof.Id, taken.Id]);
        await Assert.That(read.Parents.Single(p => p.Id == taken.Id).Parents.Single().Id).IsEqualTo(proof.Id);
    }

    [Test]
    public async Task A_message_can_hold_a_stub_or_one_that_cant_be_written()
    {
        var stub = Emitted(new MessageStub(RecordedType.Of(typeof(Number)), "its type is gone"), Module(1, "Listen", "L"));
        var unwritable = Emitted(new Unwritable("a"), Module(2, "Listen", "R"));
        var zipped = Emitted(new Zipped(stub, unwritable), Module(3, "Zip"), stub, unwritable);

        var read = (Zipped)RoundTrip([zipped]).Single().Message;

        await Assert.That(read.Left).IsSameReferenceAs(read.Parents[0]);
        await Assert.That(((MessageStub)read.Left).Why).IsEqualTo("its type is gone");
        await Assert.That(read.Right).IsSameReferenceAs(read.Parents[1]);
        await Assert.That(((MessageStub)read.Right).Why).Contains("Unwritable couldn't be written");
    }

    [Test]
    public async Task A_message_recorded_twice_is_read_back_as_one()
    {
        var message = Emitted(new TextMessage("again"), Module(1, "Listen"));

        var read = RoundTrip([message, message]);

        await Assert.That(read.Count).IsEqualTo(2);
        await Assert.That(read[1].Message).IsSameReferenceAs(read[0].Message);
    }

    [Test]
    public async Task Text_and_bytes_longer_than_bodies_are_cut_with_their_length_and_hash()
    {
        var text = string.Concat(Enumerable.Repeat("é", 100));
        var bytes = RandomNumberGenerator.GetBytes(300);
        var message = Emitted(new WebSocketBinary { Body = bytes, Url = text }, Module(1, "Listen"));

        var recording = Write([message], WriteOptions.Default with { Bodies = 101 });
        var read = (WebSocketBinary)Read(recording).Single().Message;

        await Assert.That(read.Body.Length).IsEqualTo(101);
        await Assert.That(read.Body.Span.SequenceEqual(bytes.AsSpan(0, 101))).IsTrue();
        await Assert.That(read.Url).IsEqualTo(string.Concat(Enumerable.Repeat("é", 50)));
        using var reader = RecordingReader.Open(new MemoryStream(recording));
        await Assert.That(reader.Header.Bodies).IsEqualTo(101L);
    }

    [Test]
    public async Task Secret_headers_are_left_out_unless_redact_is_none()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["authorization"] = "Bearer secret", ["Accept"] = "text/plain", ["X-Key"] = "k" };
        var request = Emitted(new HttpRequest
        {
            Method = "GET", Url = "http://x/", Path = "/", Query = new Dictionary<string, string>(), Headers = headers, Body = default, Text = "",
        }, Module(1, "Listen"));

        var byDefault = (HttpRequest)RoundTrip([request]).Single().Message;
        var custom = (HttpRequest)RoundTrip([request], WriteOptions.Default with { Redact = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "x-key" } }).Single().Message;

        await Assert.That(byDefault.Headers["Authorization"]).IsEqualTo(LeftOut.Text);
        await Assert.That(byDefault.Headers["accept"]).IsEqualTo("text/plain");
        await Assert.That(custom.Headers["Authorization"]).IsEqualTo("Bearer secret");
        await Assert.That(custom.Headers["X-Key"]).IsEqualTo(LeftOut.Text);
    }

    [Test]
    public async Task A_message_that_cant_be_written_is_a_stub_with_the_reason_and_counted()
    {
        using var stream = new MemoryStream();
        using (var writer = new RecordingWriter(stream, new RecordingHeader(), leaveOpen: true))
        {
            writer.Add(Emitted(new Unwritable("a"), Module(1, "Make")));
            writer.Add(Emitted(new TextMessage("after"), Module(1, "Make")));
            writer.Flush();
            await Assert.That(writer.Unwritable).IsEqualTo(1L);
            await Assert.That(writer.Problems.Single()).Contains("this property can't be read");
        }

        var read = Read(stream.ToArray());

        await Assert.That(read[0].Message).IsTypeOf<MessageStub>();
        await Assert.That(((MessageStub)read[0].Message).Why!).Contains("this property can't be read");
        await Assert.That(((TextMessage)read[1].Message).Text).IsEqualTo("after");
    }

    [Test]
    public async Task An_exception_is_read_back_with_its_type_message_and_stack()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("outer", new FormatException("inner"));
        }
        catch (Exception exception)
        {
            thrown = exception;
        }
        var error = Emitted(new ErrorMessage { Error = "it failed", Exception = thrown }, Module(1, "Fetch"));

        var read = (ErrorMessage)RoundTrip([error]).Single().Message;

        var recorded = (RecordedException)read.Exception!;
        await Assert.That(recorded.TypeName).IsEqualTo("System.InvalidOperationException");
        await Assert.That(recorded.Message).IsEqualTo("outer");
        await Assert.That(recorded.StackTrace).IsEqualTo(thrown.StackTrace);
        await Assert.That(((RecordedException)recorded.InnerException!).TypeName).IsEqualTo("System.FormatException");
        await Assert.That(recorded.ToString()).Contains("System.InvalidOperationException: outer");
    }

    [Test]
    public async Task A_message_can_write_and_read_itself()
    {
        var before = SelfWritten.Reads;
        var message = Emitted(new SelfWritten("hello", 3), Module(1, "Make"));

        var recording = Write([message]);
        var read = (SelfWritten)Read(recording).Single().Message;

        await Assert.That(read.Secret).IsEqualTo("hello");
        await Assert.That(read.Count).IsEqualTo(3);
        await Assert.That(SelfWritten.Reads).IsGreaterThan(before);
        await Assert.That(Encoding.UTF8.GetString(Decompressed(recording)).Contains("olleh", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task A_type_that_isnt_loaded_is_read_back_as_a_recorded_message()
    {
        var nested = Emitted(new Nested([new Point(1, 2) { Label = "a" }], new Dictionary<string, IReadOnlyList<int>> { ["g"] = [1, 2] }, null), Module(1, "Make"));
        var json = Emitted(new JsonMessage(JsonDocument.Parse("""{"total":5}""").RootElement.Clone()), Module(2, "Parse"));

        var read = RoundTrip([nested, json], build: BuildOptions.Default with { FindType = _ => null });

        var recorded = (RecordedMessage)read[0].Message;
        await Assert.That(recorded.Type.Name).IsEqualTo(typeof(Nested).FullName);
        await Assert.That(recorded.TryGetMember("Points", out var points)).IsTrue();
        var point = (IReadOnlyDictionary<string, object?>)((List<object?>)points!)[0]!;
        await Assert.That(point["X"]).IsEqualTo(1.0);
        await Assert.That(point["Label"]).IsEqualTo("a");
        var value = (JsonElement)((RecordedMessage)read[1].Message).Fields["Value"]!;
        await Assert.That(value.GetProperty("total").GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task A_plugins_message_reads_back_as_its_own_type_while_the_plugin_is_loaded()
    {
        var context = new AssemblyLoadContext("codec-plugin", isCollectible: true);
        try
        {
            var path = Path.Combine(PluginLab.Build, "Meep2.TestPlugin.dll");
            var resolver = new AssemblyDependencyResolver(path);
            context.Resolving += (c, name) => resolver.ResolveAssemblyToPath(name) is { } found && !name.Name!.StartsWith("Meep2.SDK", StringComparison.Ordinal) ? c.LoadFromAssemblyPath(found) : null;
            var assembly = context.LoadFromAssemblyPath(path);
            var shouted = assembly.GetType("Meep2.TestPlugin.Shouted")!;
            var message = Emitted((Message)Activator.CreateInstance(shouted, "HEY")!, Module(1, "Shout"));

            var recording = Write([message]);
            var loaded = Read(recording).Single().Message;
            var notLoaded = Read(recording, BuildOptions.Default with { FindType = _ => null }).Single().Message;

            await Assert.That(loaded.GetType()).IsSameReferenceAs(shouted);
            await Assert.That(((IHasText)loaded).Text).IsEqualTo("HEY");
            await Assert.That(notLoaded).IsTypeOf<RecordedMessage>();
            await Assert.That(((RecordedMessage)notLoaded).Text).IsEqualTo("HEY");
            await Assert.That(((RecordedMessage)notLoaded).Type.Assembly).IsEqualTo("Meep2.TestPlugin");
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public async Task Security_messages_read_back_whole_but_never_genuine()
    {
        using var lab = await VerifyLab.CreateAsync();
        var credential = await lab.IssueAsync();
        var grant = lab.Grant(credential, "ReadNotes");
        using var ca = TestCa.Root();
        using var leaf = ca.Issue("CN=client");
        var certificate = Certificate.FromDer(leaf.RawData);
        var permission = new Permission(PermissionName.Parse("ReadNotes"));
        var verified = new VerifiedMessage(credential)
        {
            Kind = VerificationKind.Credential,
            Permissions = [permission.Name],
            Grants = [grant],
            TrustStoreVersion = 3,
            RevocationVersion = 5,
        };
        var owner = PipelineCredential.Owner();
        var key = AuthorityKey.Parse(lab.Granter.Public.Text);
        var denied = new PermissionDenied(Module(5, "Gate", "Door"), [permission.Name], ["no grant"]);
        Message[] messages = [credential, grant, certificate, permission, verified, owner, key, denied];
        foreach (var message in messages)
            Emitted(message, Module(1, "Make"));

        var read = RoundTrip(messages, WriteOptions.Default with { Family = FamilyRule.Full }).Select(r => r.Message).ToList();

        await Assert.That(((Credential)read[0]).Blob.Span.SequenceEqual(credential.Blob.Span)).IsTrue();
        await Assert.That(((Grant)read[1]).ToBlob().AsSpan().SequenceEqual(grant.ToBlob())).IsTrue();
        await Assert.That(((Certificate)read[2]).Der.Span.SequenceEqual(certificate.Der.Span)).IsTrue();
        await Assert.That(((Permission)read[3]).Name).IsEqualTo(permission.Name);
        var readVerified = (VerifiedMessage)read[4];
        await Assert.That(readVerified.IsGenuine).IsFalse();
        await Assert.That(readVerified.Success).IsTrue();
        await Assert.That(readVerified.Kind).IsEqualTo(VerificationKind.Credential);
        await Assert.That(readVerified.Subject).IsSameReferenceAs(read[0]);
        await Assert.That(readVerified.Grants.Single().ToBlob().AsSpan().SequenceEqual(grant.ToBlob())).IsTrue();
        await Assert.That(readVerified.TrustStoreVersion).IsEqualTo(3L);
        await Assert.That(((PipelineCredential)read[5]).ToText()).IsEqualTo(owner.ToText());
        await Assert.That(((AuthorityKey)read[6]).ToString()).IsEqualTo(key.ToString());
        await Assert.That(((PermissionDenied)read[7]).Error).IsEqualTo(denied.Error);
    }

    [Test]
    public async Task A_recording_cut_short_reads_its_whole_segments_then_says_where_it_was_cut()
    {
        var recording = Many(3);
        var problems = new List<string>();

        for (var length = 0; length < recording.Length; length += Math.Max(1, recording.Length / 400))
        {
            try
            {
                var read = Read(recording[..length]);
                if (read.Count > 3 * Per)
                    problems.Add($"{length}: read {read.Count} messages");
            }
            catch (RecordingFormatException)
            {
            }
            catch (Exception exception)
            {
                problems.Add($"{length}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", problems)).IsEqualTo("");
        using var reader = RecordingReader.Open(new MemoryStream(recording[..^10]));
        var segments = new List<RecordedSegment>();
        var cut = Assert.Throws<RecordingFormatException>(() => segments.AddRange(reader.ReadSegments()));
        await Assert.That(segments.Count).IsEqualTo(3);
        await Assert.That(cut.Message).Contains("cut short");
    }

    [Test]
    public async Task A_recording_that_wasnt_closed_reads_without_its_closing_block()
    {
        var recording = Many(2);
        var end = LastBlock(recording);

        using var reader = RecordingReader.Open(new MemoryStream(recording[..end]));
        var count = reader.ReadSegments().Sum(s => s.Read().Messages.Count);

        await Assert.That(count).IsEqualTo(2 * Per);
        await Assert.That(reader.End).IsNull();
        using var closed = RecordingReader.Open(new MemoryStream(recording));
        _ = closed.ReadSegments().Count();
        await Assert.That(closed.End!.Messages).IsEqualTo(2L * Per);
    }

    [Test]
    public async Task A_tampered_recording_fails_with_a_reason_and_never_otherwise()
    {
        var recording = Many(2);
        var problems = new List<string>();
        var caught = 0;

        for (var at = 0; at < recording.Length; at += Math.Max(1, recording.Length / 600))
        {
            var tampered = (byte[])recording.Clone();
            tampered[at] ^= 0x5A;
            try
            {
                _ = Read(tampered);
            }
            catch (RecordingFormatException)
            {
                caught++;
            }
            catch (Exception exception)
            {
                problems.Add($"{at}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", problems)).IsEqualTo("");
        await Assert.That(caught).IsGreaterThan(400);
    }

    // An unsigned segment is checked by its Zstandard frame's checksum, which covers what the frame decompresses to, not
    // the frame's own bytes. Some bits in a frame's tables change nothing that decompresses (about one recording in
    // eighteen has one among the bytes tried here), so a change there leaves the recording as it was. A signed
    // segment's signature covers the frame's bytes, and catches every change (SignedRecordingTests).
    [Test]
    public async Task A_change_inside_a_segments_frame_is_caught_unless_it_changes_nothing()
    {
        var recording = Many(1);
        var (start, length) = Frame(recording);
        var original = Decompressed(recording);
        var unnoticed = new List<int>();

        for (var at = start; at < start + length; at += 7)
        {
            var tampered = (byte[])recording.Clone();
            tampered[at] ^= 0x01;
            try
            {
                _ = Read(tampered);
            }
            catch (RecordingFormatException)
            {
                continue;
            }
            if (!Decompressed(tampered).AsSpan().SequenceEqual(original))
                unnoticed.Add(at - start);
        }

        await Assert.That(unnoticed).IsEmpty();
        await Assert.That(length).IsGreaterThan(100);
    }

    [Test]
    public async Task A_block_longer_than_the_limit_is_refused_before_its_read()
    {
        var recording = Many(1);
        var block = 8 + 5 + BitConverter.ToInt32([.. recording.AsSpan(9, 4).ToArray().Reverse()]);
        recording[block + 1] = 0x7F;

        using var reader = RecordingReader.Open(new MemoryStream(recording));
        var refused = Assert.Throws<RecordingFormatException>(() => _ = reader.ReadSegments().Count());

        await Assert.That(refused.Message).Contains("more than");
    }

    [Test]
    public async Task Segments_taken_out_or_moved_are_caught_by_their_numbers()
    {
        using var stream = new MemoryStream();
        using (var writer = new RecordingWriter(stream, new RecordingHeader(), leaveOpen: true))
        {
            for (var i = 0; i < 3; i++)
            {
                writer.Add(Emitted(new TextMessage($"m{i}"), Module(1, "Make")));
                writer.Flush();
            }
        }
        var recording = stream.ToArray();
        var blocks = Blocks(recording);
        var without = recording[..blocks[1].Start].Concat(recording[blocks[2].Start..]).ToArray();

        var refused = Assert.Throws<RecordingFormatException>(() => Read(without));

        await Assert.That(refused.Message).Contains("taken out or moved");
    }

    [Test]
    public async Task Not_a_recording_says_so()
    {
        var refused = Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(new MemoryStream("{\"json\": true}"u8.ToArray())));

        await Assert.That(refused.Message).Contains("isn't a Meep recording");
    }

    [Test]
    public async Task The_header_says_what_recorded_it_and_how()
    {
        var header = new RecordingHeader
        {
            MeepVersion = "2.0-test", Daemon = "daemon-1", Pipeline = "orders", PipelineText = "Listen.HTTP as Req\n-> Record", Recorder = new RecordedModule(2, "Record", null, null),
            Started = FakeTime.Start.UtcDateTime,
        };

        var recording = Write([Emitted(new TextMessage("x"), Module(1, "Listen", "Req"))], WriteOptions.Default with { FamNames = new HashSet<string> { "Req" } }, header);

        using var reader = RecordingReader.Open(new MemoryStream(recording));
        await Assert.That(reader.Header.Pipeline).IsEqualTo("orders");
        await Assert.That(reader.Header.PipelineText).IsEqualTo(header.PipelineText);
        await Assert.That(reader.Header.Recorder).IsEqualTo(header.Recorder);
        await Assert.That(reader.Header.Started).IsEqualTo(header.Started);
        await Assert.That(reader.Header.FamNames).IsEquivalentTo(["Req"]);
        await Assert.That(reader.Header.Redacted).Contains("Authorization");
        var segment = reader.ReadSegments().Single();
        await Assert.That(segment.Emitters.Single()).IsEqualTo(new RecordedModule(1, "Listen", "Req", null));
        await Assert.That(segment.Count).IsEqualTo(1);
    }

    private const int Per = 50;

    // A recording of `segments` segments of `Per` messages each, each with a parent.
    private static byte[] Many(int segments)
    {
        using var stream = new MemoryStream();
        using (var writer = new RecordingWriter(stream, new RecordingHeader { MeepVersion = "test" }, leaveOpen: true))
        {
            for (var s = 0; s < segments; s++)
            {
                for (var i = 0; i < Per; i++)
                {
                    var source = Emitted(new TextMessage($"source {s}.{i}"), Module(1, "Listen", "Src"));
                    writer.Add(Emitted(new BookItem("book", i, $"line {i} of segment {s}, with some words to compress"), Module(2, "Map"), source));
                }
                writer.Flush();
            }
        }
        return stream.ToArray();
    }

    private static List<(byte Kind, int Start, int Length)> Blocks(byte[] recording)
    {
        var blocks = new List<(byte, int, int)>();
        for (var at = 8; at < recording.Length;)
        {
            var length = (recording[at + 1] << 24) | (recording[at + 2] << 16) | (recording[at + 3] << 8) | recording[at + 4];
            blocks.Add((recording[at], at, length));
            at += 5 + length;
        }
        return blocks;
    }

    private static int LastBlock(byte[] recording) => Blocks(recording)[^1].Start;

    // Where the first segment's Zstandard frame is in the file, and how long it is.
    private static (int Start, int Length) Frame(byte[] recording)
    {
        var block = Blocks(recording).First(b => b.Kind == 2);
        var reader = new System.Formats.Cbor.CborReader(recording.AsMemory(block.Start + 5, block.Length));
        reader.ReadStartArray();
        reader.ReadByteString();
        var before = reader.BytesRemaining;
        var frame = reader.ReadByteString();
        var head = before - reader.BytesRemaining - frame.Length;
        return (block.Start + 5 + block.Length - before + head, frame.Length);
    }

    private static byte[] Decompressed(byte[] recording)
    {
        var (start, length) = Frame(recording);
        var output = new byte[1 << 20];
        System.IO.Compression.ZstandardDecoder.TryDecompress(recording.AsSpan(start, length), output, out var written);
        return output[..written];
    }

    /// <summary>A message as a later version has it, with a level this one's lacks.</summary>
    public sealed record LaterAlert(LaterLevel Level, string Text) : Message;

    /// <summary>The same message as this version has it.</summary>
    public sealed record Alert(Level Level, string Text) : Message;

    /// <summary>A later version's levels.</summary>
    public enum LaterLevel { Fine, Poor, Dire }

    /// <summary>This version's levels.</summary>
    public enum Level { Fine, Poor }

    [Test]
    public async Task A_message_with_a_choice_this_version_doesnt_know_is_unreadable() // rather than Fine (Q928)
    {
        Message[] sent = [Emitted(new LaterAlert(LaterLevel.Poor, "a"), Module(1, "Make")), Emitted(new LaterAlert(LaterLevel.Dire, "b"), Module(1, "Make"))];

        var read = RoundTrip(sent, build: BuildOptions.Default with { FindType = _ => typeof(Alert) }).Select(r => r.Message).ToList();

        await Assert.That(((Alert)read[0]).Level).IsEqualTo(Level.Poor);
        await Assert.That(read[1]).IsTypeOf<MessageStub>();
        await Assert.That(((MessageStub)read[1]).Why).IsEqualTo("CodecTests+LaterAlert couldn't be read: it has a Level of Dire, which this version doesn't know");
        await Assert.That(read[1].Id).IsEqualTo(sent[1].Id);
    }

    [Test]
    [Arguments("broken", AuditSeverity.Broken)] // as text, before Severity was an enumeration (Q926)
    [Arguments("Weak", AuditSeverity.Weak)]
    public async Task A_choice_recorded_as_text_of_another_case_is_read(string recorded, AuditSeverity expected) =>
        await Assert.That(ValueConverter.Convert(recorded, typeof(AuditSeverity), null!)).IsEqualTo(expected);
}
