using System.Text;
using SendAlerts.Services;

namespace SendAlerts.Tests;

public class PipeMessageReaderTests
{
    private const int NoLimit = 1024 * 1024;

    // Long enough that a test which should not depend on the timeout never reaches it
    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static Task<string> ReadAsync(Stream stream, int maxBytes = NoLimit)
        => PipeMessageReader.ReadAsync(stream, maxBytes, LongTimeout, TestToken);

    [Fact]
    public async Task ReadAsync_MessageSplitOverReads_ReturnsWholeMessage()
    {
        var stream = new ChunkStream([Utf8("Crit"), Utf8("ical|GPU"), Utf8(" hot")]);

        Assert.Equal("Critical|GPU hot", await ReadAsync(stream));
    }

    [Fact]
    public async Task ReadAsync_MessageLargerThanBuffer_ReturnsWholeMessage()
    {
        var message = "Critical|" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"{i},"));

        Assert.Equal(message, await ReadAsync(new MemoryStream(Utf8(message))));
    }

    [Theory]
    [InlineData("警報|溫度過高")]
    [InlineData("Critical|🔥 fire")]
    [InlineData("Info|Überhitzung")]
    public async Task ReadAsync_MultiByteCharactersSplitOverReads_DecodesCorrectly(string message)
    {
        var oneBytePerRead = Utf8(message).Select(b => new[] { b }).ToArray();

        Assert.Equal(message, await ReadAsync(new ChunkStream(oneBytePerRead)));
    }

    [Fact]
    public async Task ReadAsync_Utf8Bom_IsRemoved()
    {
        // The BOM itself is split over two reads
        var stream = new ChunkStream([[0xEF, 0xBB], [0xBF, .. Utf8("Default|Hi")]]);

        // Ordinal: a culture-sensitive comparison ignores U+FEFF
        Assert.Equal("Default|Hi", await ReadAsync(stream), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("Default|Hi\r\n", "Default|Hi")]
    [InlineData("  Default|two words \n", "Default|two words")]
    [InlineData("\r\n", "")]
    [InlineData("", "")]
    public async Task ReadAsync_SurroundingWhitespace_IsTrimmed(string sent, string expected)
    {
        Assert.Equal(expected, await ReadAsync(new MemoryStream(Utf8(sent))));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task ReadAsync_SizeLimit_AppliesToTotalOfAllReads(int length, bool accepted)
    {
        var message = new string('x', length);
        var stream = new ChunkStream([Utf8(message[..6]), Utf8(message[6..])]);

        Assert.Equal(accepted ? message : string.Empty, await ReadAsync(stream, maxBytes: 10));
    }

    [Fact]
    public async Task ReadAsync_SizeLimitExceeded_StopsReading()
    {
        var stream = new ChunkStream([Utf8("12345678"), Utf8("12345678"), Utf8("never read")]);

        await ReadAsync(stream, maxBytes: 10);

        Assert.Equal(2, stream.ChunksRead);
    }

    [Theory]
    [InlineData("Critical|no close")]
    [InlineData("")]
    public async Task ReadAsync_ClientNeverCloses_ReturnsReceivedDataAfterIdleTimeout(string sent)
    {
        byte[][] chunks = sent.Length == 0 ? [] : [Utf8(sent)];
        var stream = new ChunkStream(chunks) { StaysOpen = true };

        var result = await PipeMessageReader
            .ReadAsync(stream, NoLimit, TimeSpan.FromMilliseconds(50), TestToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        Assert.Equal(sent, result);
    }

    [Fact]
    public async Task ReadAsync_SlowButActiveClient_IdleTimeoutRestartsOnEachRead()
    {
        // Together the reads take longer than the timeout, each one alone does not
        var stream = new ChunkStream([Utf8("a"), Utf8("b"), Utf8("c"), Utf8("d"), Utf8("e")])
        {
            DelayPerChunk = TimeSpan.FromMilliseconds(200)
        };

        var result = await PipeMessageReader.ReadAsync(stream, NoLimit, TimeSpan.FromMilliseconds(800), TestToken);

        Assert.Equal("abcde", result);
    }

    [Fact]
    public async Task ReadAsync_CallerCancels_EndsWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        var stream = new ChunkStream([Utf8("partial")]) { StaysOpen = true, OnWaiting = cts.Cancel };

        var read = PipeMessageReader.ReadAsync(stream, NoLimit, LongTimeout, cts.Token);

        Assert.Null(await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(10), TestToken)));
    }

    /// <summary>
    /// Returns one chunk per read, then either ends or waits for cancellation like an open pipe
    /// </summary>
    private sealed class ChunkStream(byte[][] chunks) : Stream
    {
        public bool StaysOpen { get; init; }
        public TimeSpan DelayPerChunk { get; init; }
        public Action? OnWaiting { get; init; }
        public int ChunksRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ChunksRead == chunks.Length)
            {
                if (!StaysOpen) return 0;
                OnWaiting?.Invoke();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (DelayPerChunk > TimeSpan.Zero)
                await Task.Delay(DelayPerChunk, cancellationToken);

            var chunk = chunks[ChunksRead++];
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
