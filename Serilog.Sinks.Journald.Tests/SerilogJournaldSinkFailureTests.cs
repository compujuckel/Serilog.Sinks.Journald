using System.Net.Sockets;
using Serilog.Debugging;
using Serilog.Events;

namespace Serilog.Sinks.Journald.Tests;

public sealed class SerilogJournaldSinkFailureTests : IDisposable
{
    private readonly string _socketPath = Path.Combine(Path.GetTempPath(), $"journald-missing-{Guid.NewGuid():N}.sock");
    private readonly StringWriter _selfLog = new();

    public SerilogJournaldSinkFailureTests()
    {
        SelfLog.Enable(_selfLog);
    }

    public void Dispose()
    {
        SelfLog.Disable();
        _selfLog.Dispose();
    }

    [Fact]
    public void ConstructionDoesNotThrowWhenSocketDoesNotExist()
    {
        var exception = Record.Exception(() =>
        {
            using var sink = new SerilogJournaldSink(_socketPath);
        });

        Assert.Null(exception);
    }

    [Fact]
    public void EmitThrowsWhenSocketDoesNotExist()
    {
        using var sink = new SerilogJournaldSink(_socketPath);
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, MessageTemplate.Empty, []);

        Assert.ThrowsAny<SocketException>(() => sink.Emit(logEvent));
    }

    [Fact]
    public void EmitSucceedsAfterJournaldSocketIsRecreated()
    {
        var serverPath = Path.Combine(Path.GetTempPath(), $"journald-restart-{Guid.NewGuid():N}.sock");
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, MessageTemplate.Empty, []);
        Socket? server = null;

        try
        {
            server = BindServer(serverPath);
            using var sink = new SerilogJournaldSink(serverPath);
            sink.Emit(logEvent);

            // Simulate a journald restart: the old socket goes away and a new one is created at the same path.
            server.Dispose();
            File.Delete(serverPath);
            Assert.ThrowsAny<SocketException>(() => sink.Emit(logEvent));

            server = BindServer(serverPath);
            sink.Emit(logEvent);

            var buffer = new byte[4096];
            Assert.True(server.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead));
            Assert.True(server.Receive(buffer) > 0);
        }
        finally
        {
            server?.Dispose();
            File.Delete(serverPath);
        }
    }

    [Fact]
    public void EmitSucceedsWhenJournaldSocketAppearsAfterConstruction()
    {
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, MessageTemplate.Empty, []);
        using var sink = new SerilogJournaldSink(_socketPath);
        Assert.ThrowsAny<SocketException>(() => sink.Emit(logEvent));

        using var server = BindServer(_socketPath);
        try
        {
            sink.Emit(logEvent);

            var buffer = new byte[4096];
            Assert.True(server.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead));
            Assert.True(server.Receive(buffer) > 0);
        }
        finally
        {
            File.Delete(_socketPath);
        }
    }

    private static Socket BindServer(string path)
    {
        var server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(path));
        return server;
    }

    [Fact]
    public void EmitThrowsWhenSocketBecomesUnreachable()
    {
        var serverPath = Path.Combine(Path.GetTempPath(), $"journald-gone-{Guid.NewGuid():N}.sock");
        var server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(serverPath));

        try
        {
            using var sink = new SerilogJournaldSink(serverPath);
            server.Dispose();

            var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, MessageTemplate.Empty, []);
            Assert.ThrowsAny<SocketException>(() => sink.Emit(logEvent));
        }
        finally
        {
            server.Dispose();
            File.Delete(serverPath);
        }
    }
}
