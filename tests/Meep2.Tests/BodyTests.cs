using Meep2.Modules;

namespace Meep2.Tests;

/// <summary>Reading request bodies: a declared length must not decide how much is allocated before the bytes come.</summary>
public class BodyTests
{
    [Test]
    public async Task A_declared_length_does_not_allocate_the_body_up_front()
    {
        // A client can declare 16 MiB and send nothing. The read still fails, as it should, but it must not have
        // reserved 16 MiB first: the first buffer it asks the stream for is small.
        var stream = new RecordingStream();

        await Assert.That(async () => await Bodies.ReadAsync(stream, declaredLength: 16 * 1024 * 1024, limit: 32 * 1024 * 1024, CancellationToken.None))
            .Throws<EndOfStreamException>();

        await Assert.That(stream.FirstReadBytes ?? int.MaxValue).IsLessThanOrEqualTo(64 * 1024)
            .Because("the body is read as it arrives, not allocated from Content-Length");
    }

    // A stream that reads nothing, and records how large the first buffer it was offered was.
    private sealed class RecordingStream : Stream
    {
        public int? FirstReadBytes { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            FirstReadBytes ??= count;
            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            FirstReadBytes ??= buffer.Length;
            return ValueTask.FromResult(0);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            FirstReadBytes ??= count;
            return Task.FromResult(0);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
