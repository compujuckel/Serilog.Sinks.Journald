namespace Serilog.Sinks.Journald.Playground;

internal static class Program
{
    public static void Main(string[] args)
    {
        Console.WriteLine("Start");

        var log = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Journald()
            .WriteTo.Console()
            .CreateLogger();

        log.Information("Hello World! {Test}, {Answer}", "test", 42);

        try
        {
            throw new Exception("Something went wrong");
        }
        catch (Exception ex)
        {
            log.Error(ex, "Exception thrown");
        }

        log.Information("{MyMessage}", new string('x', 128 * 1024));

        log.Verbose("Verbose");
        log.Debug("Debug");
        log.Information("Information");
        log.Warning("Warning");
        log.Error("Error");
        
        log.Debug("huh {List}", new List<string> { "abc", "def", "ghi" });
        
        log.Fatal("Fatal");
        
        log.Information("Long: {Long}, Double: {Double}, DateTime: {DateTime}", 1234567890123456789L, 1234567890.123456789, DateTime.Now);
        
        log.Information("Long: {Long:00'\n'00}, Double: {Double:F2}, DateTime: {DateTime:U}", 1234567890123456789L, 1234567890.123456789, DateTime.Now);

        Console.WriteLine("End");
    }
}