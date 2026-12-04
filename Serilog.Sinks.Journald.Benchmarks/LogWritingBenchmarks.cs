using System.Net;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Serilog.Core;

namespace Serilog.Sinks.Journald.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class LogWritingBenchmarks
{
    private readonly string _socketPath = Path.Combine(Path.GetTempPath(), $"journald-bench-{Guid.NewGuid():N}.sock");
    private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"file-bench-{Guid.NewGuid():N}.log");
    private volatile bool _draining;
    private Socket? _receiver;
    private Thread? _drainThread;
    private readonly DateTime _dateTime = new(2025, 6, 16, 13, 45, 03, 343);
    private readonly IPEndPoint _ipEndPoint = new(IPAddress.Loopback, 12345);

    private SerilogJournaldSink? _journaldSink;
    private ILogger _journaldLogger = null!;
    private Logger _fileLogger = null!;

    [GlobalSetup]
    public void Setup()
    {
        _receiver = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        _receiver.ReceiveTimeout = 100;
        _receiver.Bind(new UnixDomainSocketEndPoint(_socketPath));

        _draining = true;
        _drainThread = new Thread(() => Drain(_receiver)) { IsBackground = true };
        _drainThread.Start();

        _journaldSink = new SerilogJournaldSink(_socketPath);

        _journaldLogger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Sink(_journaldSink)
            .CreateLogger();

        _fileLogger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(_filePath, fileSizeLimitBytes: null)
            .CreateLogger();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _draining = false;
        _drainThread?.Join();

        _fileLogger?.Dispose();
        _journaldSink?.Dispose();
        _receiver?.Dispose();
        System.IO.File.Delete(_socketPath);
        System.IO.File.Delete(_filePath);
    }
    
    [BenchmarkCategory("Simple"), Benchmark(Baseline = true)]
    public void FileSimpleMessage()
    {
        _fileLogger.Information("Hello, world");
    }

    [BenchmarkCategory("Properties"), Benchmark(Baseline = true)]
    public void FileMessageWithProperties()
    {
        _fileLogger.Information("User {UserId} logged in from {Address} after {Attempts} attempts", 42, "10.0.0.1", 3);
    }
    
    [BenchmarkCategory("Complex"), Benchmark(Baseline = true)]
    public void FileMessageWithComplexProperties()
    {
        _fileLogger.Information("Long: {Long:00'\n'00}, Double: {Double:F2}, DateTime: {DateTime:U}\nA random endpoint: {MyRandomEndpoint}", 1234567890123456789L,
            1234567890.123456789, _dateTime, _ipEndPoint);
    }

    [BenchmarkCategory("Simple"), Benchmark]
    public void JournaldSimpleMessage()
    {
        _journaldLogger.Information("Hello, world");
    }

    [BenchmarkCategory("Properties"), Benchmark]
    public void JournaldMessageWithProperties()
    {
        _journaldLogger.Information("User {UserId} logged in from {Address} after {Attempts} attempts", 42, "10.0.0.1", 3);
    }

    [BenchmarkCategory("Complex"), Benchmark]
    public void JournaldMessageWithComplexProperties()
    {
        _journaldLogger.Information("Long: {Long:00'\n'00}, Double: {Double:F2}, DateTime: {DateTime:U}\nA random endpoint: {MyRandomEndpoint}", 1234567890123456789L,
            1234567890.123456789, _dateTime, _ipEndPoint);
    }

    private void Drain(Socket receiver)
    {
        var buffer = new byte[64 * 1024];
        while (_draining)
        {
            try
            {
                receiver.Receive(buffer);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
            }
        }
    }
}
