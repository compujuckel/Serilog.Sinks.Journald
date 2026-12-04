using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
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
    private const int MaxCachedBufferCapacity = 131072;

    [ThreadStatic]
    private static Utf8BufferTextWriter? _cachedWriter;

    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", CultureInfo.InvariantCulture);
    private static readonly JsonValueFormatter JsonFormatter = new();

    private readonly Socket? _socket;
    private readonly SocketAddress? _address;

    /// <summary>
    /// Creates a sink that sends datagrams to the journald socket at <c>/run/systemd/journal/socket</c>.
    /// The socket is not connected; the destination is supplied on every send (like <c>sd_journal_sendv</c> does),
    /// so the sink keeps working when journald restarts and recreates its socket.
    /// If journald is not reachable (for example in containers, WSL, macOS or non-systemd distributions),
    /// sending fails and the exception is thrown from <see cref="Emit"/> so that Serilog reports it to <see cref="SelfLog"/>.
    /// Events that are too large for a single datagram (<c>EMSGSIZE</c>) are passed to journald through a sealed memfd, like <c>sd_journal_sendv</c> does.
    /// </summary>
    public SerilogJournaldSink()
        : this(JournalSocketPath)
    {
    }

    internal SerilogJournaldSink(string socketPath)
    {
        try
        {
            _address = new UnixDomainSocketEndPoint(socketPath).Serialize();
            _socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        }
        catch (Exception ex)
        {
            _address = null;
            SelfLog.WriteLine("Serilog.Sinks.Journald: unable to create a socket for journald at '{0}', events will be discarded: {1}", socketPath, ex);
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
    /// Sends a log event to the journal as a single datagram. If the datagram is too large to be sent (<c>EMSGSIZE</c>),
    /// the payload is written to a sealed memfd and the file descriptor is sent instead.
    /// Does nothing if the sink could not create its socket;
    /// send failures (for example while journald is not running) are thrown so that Serilog can report them to <see cref="SelfLog"/>.
    /// Later events succeed again once journald is reachable.
    /// </summary>
    /// <param name="logEvent">The log event to write.</param>
    public void Emit(LogEvent logEvent)
    {
        var socket = _socket;
        var address = _address;
        if (socket is null || address is null) return;

        var writer = _cachedWriter ?? new Utf8BufferTextWriter(new ArrayBufferWriter<byte>());
        _cachedWriter = null;

        try
        {
            EmitCore(writer, logEvent, socket, address);
        }
        finally
        {
            // Don't keep a huge buffer alive after an unusually large event.
            if (writer.Output.Capacity <= MaxCachedBufferCapacity)
            {
                writer.Reset();
                _cachedWriter = writer;
            }
        }
    }

    private static void EmitCore(Utf8BufferTextWriter writer, LogEvent logEvent, Socket socket, SocketAddress address)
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

        try
        {
            socket.SendTo(buffer.WrittenSpan, SocketFlags.None, address);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
        {
            MemfdSender.Send(socket, address, buffer.WrittenSpan);
        }
    }

    /// <summary>
    /// Closes the socket used to send to journald.
    /// </summary>
    public void Dispose()
    {
        _socket?.Dispose();
    }
}
