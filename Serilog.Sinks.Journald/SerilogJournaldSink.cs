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
    private const int MaxCachedBufferCapacity = 65536;

    [ThreadStatic]
    private static Utf8BufferTextWriter? _cachedWriter;

    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}", CultureInfo.InvariantCulture);
    private static readonly JsonValueFormatter JsonFormatter = new();

    private readonly UnixDomainSocketEndPoint? _endpoint;
    private readonly SocketAddress? _address;
    private readonly Lock _connectLock = new();
    private volatile Socket? _socket;
    private bool _disposed;

    /// <summary>
    /// Creates a sink that sends datagrams to the journald socket at <c>/run/systemd/journal/socket</c>.
    /// The socket is connected once so that each send is cheap. When a send fails because the connection went stale
    /// (for example because journald restarted and recreated its socket), the sink reconnects and retries the send once,
    /// so it keeps working after journald restarts and also when journald only appears later.
    /// If journald is not reachable (for example in containers, WSL, macOS or non-systemd distributions),
    /// the connection attempt fails and the exception is thrown from <see cref="Emit"/> so that Serilog reports it to <see cref="SelfLog"/>.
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
            _endpoint = new UnixDomainSocketEndPoint(socketPath);
            _address = _endpoint.Serialize();
        }
        catch (Exception ex)
        {
            _endpoint = null;
            _address = null;
            SelfLog.WriteLine("Serilog.Sinks.Journald: invalid journald socket path '{0}', events will be discarded: {1}", socketPath, ex);
            return;
        }

        try
        {
            Connect(null);
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("Serilog.Sinks.Journald: unable to connect to journald at '{0}', will retry when sending: {1}", socketPath, ex);
        }
    }

    /// <summary>
    /// Replaces <paramref name="staleSocket"/> with a freshly connected socket.
    /// A new socket is required because a <see cref="Socket"/> cannot be reconnected after a send failed on it.
    /// </summary>
    private Socket Connect(Socket? staleSocket)
    {
        lock (_connectLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var current = _socket;
            if (current is not null && current != staleSocket)
            {
                // Another thread has already reconnected.
                return current;
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            try
            {
                socket.Connect(_endpoint!);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            _socket = socket;
            current?.Dispose();
            return socket;
        }
    }

    private static bool IsStaleConnection(Exception ex)
    {
        return ex is ObjectDisposedException
            or SocketException
            {
                SocketErrorCode: SocketError.ConnectionRefused
                    or SocketError.ConnectionReset
                    or SocketError.NotConnected
                    or SocketError.DestinationAddressRequired
            };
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
        
        if (value is ScalarValue scalarValue)
        {
            if (scalarValue is { Value: string strValue })
            {
                writer.Write(strValue);
            }
            else
            {
                scalarValue.Render(writer, null, CultureInfo.InvariantCulture);
            }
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
    /// Does nothing if the journald socket path is invalid;
    /// send failures (for example while journald is not running) are thrown so that Serilog can report them to <see cref="SelfLog"/>.
    /// Later events succeed again once journald is reachable.
    /// </summary>
    /// <param name="logEvent">The log event to write.</param>
    public void Emit(LogEvent logEvent)
    {
        if (_endpoint is null || _address is null) return;

        var writer = _cachedWriter ?? new Utf8BufferTextWriter(new ArrayBufferWriter<byte>());
        _cachedWriter = null;

        try
        {
            EmitCore(writer, logEvent);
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

    private void EmitCore(Utf8BufferTextWriter writer, LogEvent logEvent)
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

        Span<byte> fieldName = stackalloc byte[PropertyNames.MaxFieldNameLength];

        // Serilog stores properties in a Dictionary, enumerating it directly saves an enumerator allocation.
        // Fall back to the interface enumerator if that ever changes.
        if (logEvent.Properties is Dictionary<string, LogEventPropertyValue> propDict)
        {
            foreach (var property in propDict)
            {
                WriteProperty(writer, property.Key, property.Value, fieldName);
            }
        }
        else
        {
            foreach (var property in logEvent.Properties)
            {
                WriteProperty(writer, property.Key, property.Value, fieldName);
            }
        }

        SendDatagram(buffer.WrittenSpan);
    }

    private static void WriteProperty(Utf8BufferTextWriter writer, string name, LogEventPropertyValue value, Span<byte> fieldName)
    {
        var length = PropertyNames.Normalize(name, fieldName);
        if (length == 0)
        {
            return;
        }

        WriteField(writer, fieldName[..length], value);
    }

    private void SendDatagram(ReadOnlySpan<byte> payload)
    {
        var socket = _socket ?? Connect(null);

        try
        {
            SendConnected(socket, payload);
        }
        catch (Exception ex) when (IsStaleConnection(ex))
        {
            // journald probably restarted and recreated its socket: reconnect and retry once.
            socket = Connect(socket);
            SendConnected(socket, payload);
        }
    }

    private void SendConnected(Socket socket, ReadOnlySpan<byte> payload)
    {
        try
        {
            socket.Send(payload);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
        {
            MemfdSender.Send(socket, _address!, payload);
        }
    }

    /// <summary>
    /// Closes the socket used to send to journald.
    /// </summary>
    public void Dispose()
    {
        lock (_connectLock)
        {
            _disposed = true;
            _socket?.Dispose();
            _socket = null;
        }
    }
}
