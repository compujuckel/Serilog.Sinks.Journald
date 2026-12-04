using System.Buffers;
using System.Globalization;
using System.Text;

namespace Serilog.Sinks.Journald;

internal sealed class Utf8BufferTextWriter : TextWriter
{
    private readonly Encoder _encoder = Encoding.UTF8.GetEncoder();

    public Utf8BufferTextWriter(ArrayBufferWriter<byte> output) : base(CultureInfo.InvariantCulture)
    {
        Output = output;
    }

    public ArrayBufferWriter<byte> Output { get; }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        ReadOnlySpan<char> chars = [value];
        WriteChars(chars);
    }

    public override void Write(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            WriteChars(value);
        }
    }

    public override void Write(char[] buffer, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        WriteChars(buffer.AsSpan(index, count));
    }

    public override void Write(ReadOnlySpan<char> buffer)
    {
        WriteChars(buffer);
    }

    public override void Flush()
    {
        var destination = Output.GetSpan(Encoding.UTF8.GetMaxByteCount(1));
        _encoder.Convert(ReadOnlySpan<char>.Empty, destination, flush: true, out _, out var bytesUsed, out _);
        Output.Advance(bytesUsed);
    }

    public void Reset()
    {
        Output.ResetWrittenCount();
        _encoder.Reset();
    }

    private void WriteChars(ReadOnlySpan<char> chars)
    {
        while (!chars.IsEmpty)
        {
            var destination = Output.GetSpan(16);
            _encoder.Convert(chars, destination, flush: false, out var charsUsed, out var bytesUsed, out _);
            Output.Advance(bytesUsed);
            chars = chars[charsUsed..];
        }
    }
}
