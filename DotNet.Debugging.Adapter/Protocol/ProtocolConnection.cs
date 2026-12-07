using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using DotNet.Debugging.Common.Logging;

namespace DotNet.Debugging.Protocol;

internal class ProtocolConnection {
    private const int MaxHeadersSize = 16 * 1024;
    private const int MaxRetainedBufferSize = 1024 * 1024;

    private readonly PipeReader reader;
    private readonly Stream output;
    private readonly object writeLock;
    private readonly Utf8JsonWriter writer;
    private ArrayBufferWriter<byte> writeBuffer;

    public ProtocolConnection(Stream input, Stream output) {
        this.reader = PipeReader.Create(input);
        this.output = output;
        this.writeLock = new object();
        this.writeBuffer = new ArrayBufferWriter<byte>();
        this.writer = new Utf8JsonWriter(writeBuffer, new JsonWriterOptions { Encoder = ProtocolSerializer.Options.Encoder });
    }

    // Returns null when the input stream is closed. Throws JsonException when the content is not a valid
    // message (the stream stays in sync) and InvalidDataException when the framing itself is broken.
    public async ValueTask<ProtocolMessage?> ReadAsync(CancellationToken cancellationToken) {
        try {
            var contentLength = await ReadHeadersAsync(cancellationToken).ConfigureAwait(false);
            if (contentLength < 0)
                return null;

            var result = await reader.ReadAtLeastAsync(contentLength, cancellationToken).ConfigureAwait(false);
            if (result.Buffer.Length < contentLength) {
                reader.AdvanceTo(result.Buffer.End);
                return null;
            }

            var content = result.Buffer.Slice(0, contentLength);
            try {
                return Deserialize(content) ?? throw new JsonException("Message is empty");
            }
            finally {
                reader.AdvanceTo(content.End);
            }
        }
        catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is OperationCanceledException) {
            CurrentSessionLogger.Debug($"Failed to read a message, the input stream is closed: {e.Message}");
            return null;
        }
    }
    public void Write(ProtocolMessage message) {
        lock (writeLock) {
            if (writeBuffer.Capacity > MaxRetainedBufferSize)
                writeBuffer = new ArrayBufferWriter<byte>();

            writeBuffer.ResetWrittenCount();
            writer.Reset(writeBuffer);
            JsonSerializer.Serialize(writer, message, ProtocolSerializer.Options);
            writer.Flush();

            Span<byte> header = stackalloc byte[32];
            "Content-Length: "u8.CopyTo(header);
            Utf8Formatter.TryFormat(writeBuffer.WrittenCount, header.Slice(16), out var digits);
            "\r\n\r\n"u8.CopyTo(header.Slice(16 + digits));

            try {
                output.Write(header.Slice(0, 16 + digits + 4));
                output.Write(writeBuffer.WrittenSpan);
                output.Flush();
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException) {
                CurrentSessionLogger.Debug($"Failed to write a message, the output stream is closed: {e.Message}");
            }
        }
    }

    private async ValueTask<int> ReadHeadersAsync(CancellationToken cancellationToken) {
        while (true) {
            var result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (TryParseHeaders(buffer, out var contentLength, out var consumed)) {
                reader.AdvanceTo(consumed);
                return contentLength;
            }
            if (buffer.Slice(consumed).Length > MaxHeadersSize)
                throw new InvalidDataException("Message headers are too long");

            reader.AdvanceTo(consumed, buffer.End);
            if (result.IsCompleted)
                return -1;
        }
    }

    // Whatever comes ahead of the header is skipped, e.g. the greeting a remote shell prints before the debugger it starts
    private static bool TryParseHeaders(ReadOnlySequence<byte> buffer, out int contentLength, out SequencePosition consumed) {
        var sequenceReader = new SequenceReader<byte>(buffer);
        contentLength = -1;
        consumed = buffer.Start;

        while (sequenceReader.TryReadTo(out ReadOnlySpan<byte> line, (byte)'\n')) {
            line = line.TrimEnd((byte)'\r');
            if (line.IsEmpty && contentLength >= 0) {
                consumed = sequenceReader.Position;
                return true;
            }
            if (TryParseContentLength(line, out var value))
                contentLength = value;
            // The lines before the header are of no use anymore, the header itself is read again once all of it is there
            if (contentLength < 0)
                consumed = sequenceReader.Position;
        }

        return false;
    }
    // The header is looked for at the end of the line, not at its start: stray text without a line end, or what is
    // left of a damaged message, sits right before it. That way such damage costs one message, not the conversation
    private static bool TryParseContentLength(ReadOnlySpan<byte> line, out int contentLength) {
        var name = "Content-Length"u8;
        var separator = line.LastIndexOf((byte)':');
        contentLength = -1;
        if (separator < name.Length || !Ascii.EqualsIgnoreCase(line.Slice(separator - name.Length, name.Length), name))
            return false;

        var value = line.Slice(separator + 1).Trim((byte)' ');
        return Utf8Parser.TryParse(value, out contentLength, out var bytesConsumed) && bytesConsumed == value.Length && contentLength >= 0;
    }
    private static ProtocolMessage? Deserialize(ReadOnlySequence<byte> content) {
        var jsonReader = new Utf8JsonReader(content);
        return JsonSerializer.Deserialize<ProtocolMessage>(ref jsonReader, ProtocolSerializer.Options);
    }
}
