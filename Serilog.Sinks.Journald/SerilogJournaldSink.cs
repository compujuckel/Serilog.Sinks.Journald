using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Formatting.Json;


namespace Serilog.Sinks.Journald;

/// <summary>
/// A Serilog sink that writes log events to the systemd journal using the native journal protocol.
/// </summary>
public sealed class SerilogJournaldSink : ILogEventSink, IDisposable
{
    private const string JournalSocketPath = "/run/systemd/journal/socket";
    private const int MaxFieldNameLength = 64;

    [ThreadStatic]
    private static Utf8BufferTextWriter? _cachedWriter;

    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", CultureInfo.InvariantCulture);
    private static readonly JsonValueFormatter JsonFormatter = new();

    private readonly Socket? _socket;

    /// <summary>
    /// Creates a sink that connects to the journald socket at <c>/run/systemd/journal/socket</c>.
    /// If journald is not reachable (for example in containers, WSL, macOS or non-systemd distributions),
    /// the failure is reported to <see cref="SelfLog"/> and the sink silently discards all events.
    /// </summary>
    public SerilogJournaldSink()
        : this(JournalSocketPath)
    {
    }

    internal SerilogJournaldSink(string socketPath)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            _socket = socket;
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            SelfLog.WriteLine("Serilog.Sinks.Journald: unable to connect to the journald socket '{0}', events will be discarded: {1}", socketPath, ex);
        }
    }

    /// <summary>
    /// Determines whether standard error is connected to the journal stream named by the <c>JOURNAL_STREAM</c> environment variable.
    /// </summary>
    /// <returns><see langword="true"/> if stderr is connected to the journal; otherwise, <see langword="false"/>.</returns>
    public static bool IsStderrConnectedToJournal()
    {
        return JournalStreamDetector.IsStderrConnectedToJournal();
    }

    private static byte MapPriority(LogEventLevel level)
    {
        return level switch
        {
            LogEventLevel.Fatal => 0x32,
            LogEventLevel.Error => 0x33,
            LogEventLevel.Warning => 0x34,
            LogEventLevel.Information => 0x36,
            LogEventLevel.Debug => 0x37,
            LogEventLevel.Verbose => 0x37,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown LogEventLevel")
        };
    }

    private static int NormalizeFieldName(string propertyName, Span<byte> destination)
    {
        var length = 0;
        for (var i = 0; i < propertyName.Length && length < destination.Length; i++)
        {
            var c = propertyName[i];
            if (char.IsAsciiLetterOrDigit(c))
            {
                if (IsWordBoundary(propertyName, i))
                {
                    length = AppendSeparator(destination, length);
                }

                if (length == destination.Length)
                {
                    break;
                }

                destination[length++] = (byte)char.ToUpperInvariant(c);
            }
            else
            {
                length = AppendSeparator(destination, length);
            }
        }

        if (length == destination.Length)
        {
            length = MaxFieldNameLength;
        }
        else if (length > 0 && destination[length - 1] == (byte)'_')
        {
            length--;
        }

        if (length == 0 || char.IsAsciiDigit((char)destination[0]))
        {
            return 0;
        }

        return length;
    }

    private static bool IsWordBoundary(string name, int index)
    {
        if (index == 0 || !char.IsUpper(name[index]))
        {
            return false;
        }

        var previous = name[index - 1];
        if (char.IsLower(previous) || char.IsDigit(previous))
        {
            return true;
        }

        return char.IsUpper(previous) && index + 1 < name.Length && char.IsLower(name[index + 1]);
    }

    private static int AppendSeparator(Span<byte> destination, int length)
    {
        if (length > 0 && length < destination.Length && destination[length - 1] != (byte)'_')
        {
            destination[length++] = (byte)'_';
        }

        return length;
    }

    private static bool IsReservedFieldName(ReadOnlySpan<byte> name)
    {
        return name.SequenceEqual("MESSAGE"u8)
            || name.SequenceEqual("PRIORITY"u8)
            || name.SequenceEqual("EXCEPTION"u8)
            || name.SequenceEqual("MESSAGE_TEMPLATE"u8);
    }

    private static void WriteField(Utf8BufferTextWriter writer, ReadOnlySpan<byte> name, LogEventPropertyValue value)
    {
        var buffer = writer.Output;
        var messageStartPosition = StartProperty(buffer, name);
        
        if (value is ScalarValue { Value: IUtf8SpanFormattable formattable })
        {
            var isDate = formattable is DateOnly or DateTime or DateTimeOffset or TimeOnly;
            var span = writer.Output.GetSpan(36); // large enough to fit ISO 8601 timestamp (DateTimeOffset.ToString("O"))
            if (formattable.TryFormat(span, out var bytesWritten, isDate ? "O" : null, CultureInfo.InvariantCulture))
            {
                writer.Output.Advance(bytesWritten);
                goto Finish;
            }
        }
        
        if (value is ScalarValue)
        {
            var isString = value is ScalarValue { Value: string };
            value.Render(writer, isString ? "l" : null, CultureInfo.InvariantCulture);
        }
        else
        {
            JsonFormatter.Format(value, writer);
        }

        writer.Flush();
        
        Finish:
        EndProperty(buffer, messageStartPosition);
    }

    private static int StartProperty(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> name)
    {
        buffer.Write(name);
        buffer.Write("\n\0\0\0\0\0\0\0\0"u8);

        return buffer.WrittenCount;
    }

    private static void EndProperty(ArrayBufferWriter<byte> buffer, int messageStartPosition)
    {
        var msgLength = buffer.WrittenCount - messageStartPosition;
        buffer.Write("\n"u8);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.WrittenArray.AsSpan(messageStartPosition - 8, 8), (ulong)msgLength);
    }

    private static void WritePropertyString(Utf8BufferTextWriter writer, ReadOnlySpan<byte> name, ReadOnlySpan<char> text)
    {
        var messageStartPosition = StartProperty(writer.Output, name);
        writer.Write(text);
        writer.Flush();
        EndProperty(writer.Output, messageStartPosition);
    }

    private static void WriteMessage(Utf8BufferTextWriter writer, LogEvent logEvent, string? exception)
    {
        var messageStartPosition = StartProperty(writer.Output, "MESSAGE"u8);
        
        MessageFormatter.Format(logEvent, writer);
        
        if (exception is not null)
        {
            writer.Write('\n');
            writer.Write(exception);
        }

        writer.Flush();
        
        EndProperty(writer.Output, messageStartPosition);
    }

    /// <summary>
    /// Sends a log event to the journal as a single datagram. Does nothing if the sink could not connect to journald;
    /// send failures are thrown so that Serilog can report them to <see cref="SelfLog"/>.
    /// </summary>
    /// <param name="logEvent">The log event to write.</param>
    public void Emit(LogEvent logEvent)
    {
        var socket = _socket;
        if (socket is null) return;

        var writer = _cachedWriter ?? new Utf8BufferTextWriter(new ArrayBufferWriter<byte>());
        _cachedWriter = null;

        try
        {
            EmitCore(writer, logEvent, socket);
        }
        finally
        {
            writer.Reset();
            _cachedWriter = writer;
        }
    }

    private static void EmitCore(Utf8BufferTextWriter writer, LogEvent logEvent, Socket socket)
    {
        var buffer = writer.Output;

        buffer.Write("PRIORITY="u8);
        buffer.Write([MapPriority(logEvent.Level)]);
        buffer.Write("\n"u8);

        var exception = logEvent.Exception?.ToString();
        WriteMessage(writer, logEvent, exception);
        
        if (exception is not null)
        {
            WritePropertyString(writer, "EXCEPTION"u8, exception);
        }

        WritePropertyString(writer, "MESSAGE_TEMPLATE"u8, logEvent.MessageTemplate.Text);

        Span<byte> fieldName = stackalloc byte[MaxFieldNameLength + 1];
        foreach (var property in logEvent.Properties)
        {
            var length = NormalizeFieldName(property.Key, fieldName);
            var name = fieldName[..length];
            if (length > 0 && !IsReservedFieldName(name))
            {
                WriteField(writer, name, property.Value);
            }
        }

        socket.Send(buffer.WrittenMemory.Span);
    }

    /// <summary>
    /// Closes the connection to the journald socket.
    /// </summary>
    public void Dispose()
    {
        _socket?.Dispose();
    }
}
