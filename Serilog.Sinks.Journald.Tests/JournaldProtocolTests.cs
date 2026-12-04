using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace Serilog.Sinks.Journald.Tests;

public sealed class JournaldProtocolTests : IDisposable
{
    private readonly string _socketPath = Path.Combine(Path.GetTempPath(), $"journald-test-{Guid.NewGuid():N}.sock");
    private readonly Socket _server;

    public JournaldProtocolTests()
    {
        _server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        _server.ReceiveTimeout = 5000;
        _server.Bind(new UnixDomainSocketEndPoint(_socketPath));
    }

    public void Dispose()
    {
        _server.Dispose();
        File.Delete(_socketPath);
    }

    [Theory]
    [InlineData(LogEventLevel.Fatal, "2")]
    [InlineData(LogEventLevel.Error, "3")]
    [InlineData(LogEventLevel.Warning, "4")]
    [InlineData(LogEventLevel.Information, "6")]
    [InlineData(LogEventLevel.Debug, "7")]
    [InlineData(LogEventLevel.Verbose, "7")]
    public void PriorityIsSentAsSyslogSeverityDigit(LogEventLevel level, string expectedPriority)
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Write(level, "message");

        var fields = ParseDatagram(Receive());
        Assert.Equal(expectedPriority, GetSingleValue(fields, "PRIORITY"));
    }

    [Fact]
    public void MessageIsSentAsLengthPrefixedFieldWithExactBytes()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("Hello");

        var length = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, 5);
        byte[] expected = [.. Encoding.ASCII.GetBytes("PRIORITY=6\nMESSAGE\n"), .. length, .. "Hello\nMESSAGE_TEMPLATE\n\x05\0\0\0\0\0\0\0Hello\n"u8.ToArray()];
        Assert.Equal(expected, Receive());
    }

    [Fact]
    public void MessageWithEmbeddedNewlinesIsPreservedIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("line1\nline2\nline3");

        var fields = ParseDatagram(Receive());
        var message = fields.Single(f => f.Name == "MESSAGE");
        Assert.True(message.Binary);
        Assert.Equal("line1\nline2\nline3", Encoding.UTF8.GetString(message.Value));
    }

    [Fact]
    public void FieldWithoutNewlineIsAlsoSentAsLengthPrefixedField()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("greeting", "hello").Information("message");

        var raw = Receive();
        AssertContainsBytes(raw, "GREETING\n\x05\0\0\0\0\0\0\0hello\n"u8.ToArray());

        var field = ParseDatagram(raw).Single(f => f.Name == "GREETING");
        Assert.True(field.Binary);
        Assert.Equal("hello", Encoding.UTF8.GetString(field.Value));
    }

    [Fact]
    public void FieldWithNewlineUsesLengthPrefixedSerialization()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("stack", "frame1\nframe2").Information("message");

        var raw = Receive();
        var length = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, 13);
        byte[] expectedField = [.. Encoding.ASCII.GetBytes("STACK\n"), .. length, .. "frame1\nframe2\n"u8.ToArray()];
        AssertContainsBytes(raw, expectedField);

        var field = ParseDatagram(raw).Single(f => f.Name == "STACK");
        Assert.True(field.Binary);
        Assert.Equal("frame1\nframe2", Encoding.UTF8.GetString(field.Value));
    }

    [Fact]
    public void EmptyValueIsSentAsLengthPrefixedFieldWithZeroLength()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("empty", "").Information("message");

        var raw = Receive();
        AssertContainsBytes(raw, "EMPTY\n\0\0\0\0\0\0\0\0\n"u8.ToArray());
        Assert.Empty(GetSingleField(ParseDatagram(raw), "EMPTY").Value);
    }

    [Fact]
    public void NonAsciiValueIsEncodedAsUtf8()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("city", "Zürich").Information("message");

        var field = GetSingleField(ParseDatagram(Receive()), "CITY");
        Assert.Equal(Encoding.UTF8.GetBytes("Zürich"), field.Value);
    }

    [Fact]
    public void NumericValueIsRenderedAsText()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("answer", 42).Information("message");

        Assert.Equal("42", GetSingleValue(ParseDatagram(Receive()), "ANSWER"));
    }

    [Theory]
    [InlineData("answer", "ANSWER")]
    [InlineData("ClientName", "CLIENT_NAME")]
    [InlineData("HTTPServerName", "HTTP_SERVER_NAME")]
    [InlineData("user-id", "USER_ID")]
    [InlineData("user.name", "USER_NAME")]
    [InlineData("  spaced key ", "SPACED_KEY")]
    [InlineData("__private", "PRIVATE")]
    [InlineData("_x", "X")]
    [InlineData("a__b", "A_B")]
    [InlineData("trailing-", "TRAILING")]
    [InlineData("naïve", "NA_VE")]
    [InlineData("1stTry", "PROP_1ST_TRY")]
    [InlineData("123abc", "PROP_123ABC")]
    [InlineData("_9lives", "PROP_9LIVES")]
    [InlineData("7", "PROP_7")]
    public void PropertyNamesAreNormalizedToUpperCaseFieldNames(string propertyName, string expectedFieldName)
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext(propertyName, "value").Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal("value", GetSingleValue(fields, expectedFieldName));
    }

    [Theory]
    [InlineData("---")]
    [InlineData("_")]
    [InlineData("é")]
    public void PropertyNamesWithoutValidFieldNameAreDropped(string propertyName)
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext(propertyName, "value").Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal(new[] { "PRIORITY", "MESSAGE", "MESSAGE_TEMPLATE" }, fields.Select(f => f.Name).ToArray());
    }

    [Fact]
    public void LongPropertyNameIsTruncatedTo64Characters()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext(new string('a', 80), "value").Information("message");

        var field = ParseDatagram(Receive()).Single(f => f.Name.Length == 64);
        Assert.Equal(new string('A', 64), field.Name);
    }

    [Fact]
    public void SentFieldNamesOnlyContainUppercaseLettersDigitsAndUnderscores()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger
            .ForContext("user-id", 1)
            .ForContext("ünïcode key", 2)
            .ForContext("with space", 3)
            .ForContext("_protected", 4)
            .ForContext("key123", 5)
            .Information("message");

        foreach (var field in ParseDatagram(Receive()))
        {
            Assert.Matches("^[A-Z][A-Z0-9_]*$", field.Name);
        }
    }

    [Fact]
    public void ClientNeverSendsTrustedUnderscorePrefixedFields()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("_PID", 1234).ForContext("__COMM", "evil").Information("message");

        var fields = ParseDatagram(Receive());
        Assert.All(fields, f => Assert.False(f.Name.StartsWith('_')));
    }

    [Fact]
    public void ReservedMessageAndPriorityPropertiesDoNotDuplicateCoreFields()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger
            .ForContext("Message", "overridden")
            .ForContext("priority", 1)
            .ForContext("Exception", "overridden")
            .ForContext("message_template", "overridden")
            .Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal(
            new[] { "MESSAGE", "MESSAGE_TEMPLATE", "PRIORITY", "PROP_EXCEPTION", "PROP_MESSAGE", "PROP_MESSAGE_TEMPLATE", "PROP_PRIORITY" },
            fields.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("message", GetSingleValue(fields, "MESSAGE"));
        Assert.Equal("6", GetSingleValue(fields, "PRIORITY"));
        Assert.Equal("message", GetSingleValue(fields, "MESSAGE_TEMPLATE"));
        Assert.Equal("overridden", GetSingleValue(fields, "PROP_MESSAGE"));
        Assert.Equal("1", GetSingleValue(fields, "PROP_PRIORITY"));
        Assert.Equal("overridden", GetSingleValue(fields, "PROP_EXCEPTION"));
        Assert.Equal("overridden", GetSingleValue(fields, "PROP_MESSAGE_TEMPLATE"));
    }

    [Fact]
    public void ExceptionIsAppendedToMessageField()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var exception = new InvalidOperationException("boom");

        logger.Information(exception, "Hello");

        Assert.Equal($"Hello\n{exception}", GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void ExceptionIsSentAsSeparateField()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var exception = new InvalidOperationException("boom");

        logger.Information(exception, "Hello");

        Assert.Equal(exception.ToString(), GetSingleValue(ParseDatagram(Receive()), "EXCEPTION"));
    }

    [Fact]
    public void ExceptionFieldIsNotSentWhenNoExceptionIsPresent()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("Hello");

        Assert.DoesNotContain(ParseDatagram(Receive()), f => f.Name == "EXCEPTION");
    }

    [Fact]
    public void MessageTemplateIsSentAsField()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("User {UserId} logged in", 42);

        var fields = ParseDatagram(Receive());
        Assert.Equal("User {UserId} logged in", GetSingleValue(fields, "MESSAGE_TEMPLATE"));
        Assert.Equal("User 42 logged in", GetSingleValue(fields, "MESSAGE"));
    }

    [Fact]
    public void MessageIsWrittenWithoutExceptionWhenNoneIsPresent()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("Hello");

        Assert.Equal("Hello", GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void StringPropertyValuesInMessageAreNotQuoted()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("User {UserId} logged in from {Address} after {Attempts} attempts", 42, "10.0.0.1", 3);

        Assert.Equal("User 42 logged in from 10.0.0.1 after 3 attempts", GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void NonStringPropertyValuesInMessageAreRenderedAsJson()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("Flags {Flags} enabled {Enabled}", new[] { "abc", "def" }, true);

        Assert.Equal("Flags [\"abc\",\"def\"] enabled true", GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void EachLogEventIsSentAsSeparateDatagram()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.Information("first");
        logger.Error("second");

        var first = ParseDatagram(Receive());
        var second = ParseDatagram(Receive());

        Assert.Equal("first", GetSingleValue(first, "MESSAGE"));
        Assert.Equal("3", GetSingleValue(second, "PRIORITY"));
        Assert.Equal("second", GetSingleValue(second, "MESSAGE"));
    }

    [Fact]
    public void EveryDatagramStartsWithPriorityThenMessage()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger.ForContext("answer", 42).Information("Hello\nWorld");

        var raw = Receive();
        Assert.Equal(Encoding.ASCII.GetBytes("PRIORITY=6\nMESSAGE\n"), raw.AsSpan(0, 19).ToArray());
        Assert.Equal((byte)'\n', raw[^1]);
    }

    [Fact]
    public void LargeMessageIsSentIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var message = CreateMixedText(40_000);

        logger.Information(message);

        Assert.Equal(message, GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void SurrogatePairSplitAcrossEncoderChunksIsEncodedIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var message = string.Concat(Enumerable.Repeat(new string('a', 511) + "😀" + "b", 3));

        logger.Information(message);

        Assert.Equal(message, GetSingleValue(ParseDatagram(Receive()), "MESSAGE"));
    }

    [Fact]
    public void LargePropertyValueWithoutNewlineIsSentIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var value = CreateMixedText(20_000).Replace('\n', ' ');

        logger.ForContext("payload", value).Information("message");

        var raw = Receive();
        var field = GetSingleField(ParseDatagram(raw), "PAYLOAD");
        Assert.True(field.Binary);
        Assert.Equal(value, Encoding.UTF8.GetString(field.Value));
    }

    [Fact]
    public void LargePropertyValueWithNewlinesIsSentIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var value = CreateMixedText(20_000);

        logger.ForContext("payload", value).Information("message");

        var raw = Receive();
        var field = GetSingleField(ParseDatagram(raw), "PAYLOAD");
        Assert.True(field.Binary);
        Assert.Equal(value, Encoding.UTF8.GetString(field.Value));
    }

    [Theory]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(1024)]
    public void PropertyValuesAroundStackBufferSizeWithNewlineAreSentIntact(int byteLength)
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var value = new string('a', byteLength - 1) + "\n";

        logger.ForContext("payload", value).Information("message");

        var field = GetSingleField(ParseDatagram(Receive()), "PAYLOAD");
        Assert.True(field.Binary);
        Assert.Equal(byteLength, field.Value.Length);
        Assert.Equal(value, Encoding.UTF8.GetString(field.Value));
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(1000)]
    public void PropertyNamesLongerThanFieldLimitAreCappedAt64Characters(int nameLength)
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var expectedName = new string('A', Math.Min(nameLength, 64));

        logger.ForContext(new string('a', nameLength), "value").Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal("value", GetSingleValue(fields, expectedName));
    }

    [Fact]
    public void PropertyNameTruncatedAfterNormalizationKeepsUnderscoreSeparatorsButNoTrailingUnderscore()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var propertyName = string.Concat(Enumerable.Repeat("a-", 100));

        logger.ForContext(propertyName, "value").Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal("value", GetSingleValue(fields, string.Concat(Enumerable.Repeat("A_", 31)) + "A"));
    }

    [Fact]
    public void PropertyNamesCollidingAfterNormalizationAreSentAsMultiValueField()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger
            .ForContext("fooBar", "first")
            .ForContext("foo_bar", "second")
            .ForContext("FOO-BAR", "third")
            .Information("message");

        var fields = ParseDatagram(Receive());
        var values = fields.Where(field => field.Name == "FOO_BAR").Select(field => Encoding.UTF8.GetString(field.Value));
        Assert.Equal(["first", "second", "third"], values.Order());
    }

    [Fact]
    public void ManyLargePropertiesAreSentIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var value = new string('v', 200);
        var contextLogger = logger;

        for (var i = 0; i < 100; i++)
        {
            contextLogger = contextLogger.ForContext($"prop{i}", value);
        }

        contextLogger.Information("message");

        var fields = ParseDatagram(Receive());
        Assert.Equal(103, fields.Count);
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(value, GetSingleValue(fields, $"PROP{i}"));
        }
    }

    public static TheoryData<object, string> UnusualNumberCases => new()
    {
        { double.NaN, "NaN" },
        { double.PositiveInfinity, "Infinity" },
        { double.NegativeInfinity, "-Infinity" },
        { -0.0, "-0" },
        { 1e-7, "1E-07" },
        { double.Epsilon, "5E-324" },
        { double.MaxValue, "1.7976931348623157E+308" },
        { 0.1f, "0.1" },
        { 1.20m, "1.20" },
        { decimal.MaxValue, "79228162514264337593543950335" },
        { long.MinValue, "-9223372036854775808" },
        { ulong.MaxValue, "18446744073709551615" },
        { (sbyte)-128, "-128" },
        { (byte)255, "255" },
    };

    [Theory]
    [MemberData(nameof(UnusualNumberCases))]
    public void UnusualNumberFormatsAreSentAsInvariantText(object value, string expected)
    {
        Assert.Equal(expected, GetSingleValue(SendProperty("number", value), "NUMBER"));
    }

    [Fact]
    public void NumbersAreFormattedInvariantlyRegardlessOfCurrentCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        List<JournalField> fields;
        try
        {
            fields = SendProperty("amount", 1234.5);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        Assert.Equal("1234.5", GetSingleValue(fields, "AMOUNT"));
    }

    public static TheoryData<object, string> DateTimeCases => new()
    {
        { new DateTime(2026, 12, 3, 23, 19, 5, DateTimeKind.Unspecified), "2026-12-03T23:19:05.0000000" },
        { new DateTime(2026, 12, 3, 23, 19, 5, DateTimeKind.Utc), "2026-12-03T23:19:05.0000000Z" },
        { new DateTime(2026, 12, 3, 23, 19, 5, 123, DateTimeKind.Unspecified).AddTicks(4567), "2026-12-03T23:19:05.1234567" },
        { new DateTimeOffset(2026, 12, 3, 23, 19, 5, TimeSpan.Zero), "2026-12-03T23:19:05.0000000+00:00" },
        { new DateTimeOffset(2026, 12, 3, 23, 19, 5, TimeSpan.FromHours(5.5)), "2026-12-03T23:19:05.0000000+05:30" },
        { new DateTimeOffset(2026, 12, 3, 23, 19, 5, TimeSpan.FromHours(-8)), "2026-12-03T23:19:05.0000000-08:00" },
        { new DateOnly(2026, 12, 3), "2026-12-03" },
        { new TimeOnly(23, 19, 5), "23:19:05.0000000" },
    };

    [Theory]
    [MemberData(nameof(DateTimeCases))]
    public void DateTimeValuesAreSentAsIso8601WithOrWithoutOffset(object value, string expected)
    {
        Assert.Equal(expected, GetSingleValue(SendProperty("when", value), "WHEN"));
    }

    [Fact]
    public void LocalDateTimeIsSentWithLocalOffset()
    {
        var value = new DateTime(2026, 12, 3, 23, 19, 5, DateTimeKind.Local);
        var expected = new DateTimeOffset(value).ToString("O", CultureInfo.InvariantCulture);

        Assert.Equal(expected, GetSingleValue(SendProperty("when", value), "WHEN"));
    }

    [Fact]
    public void DateTimeOffsetKeepsItsOffsetWhenSent()
    {
        var value = new DateTimeOffset(2026, 12, 3, 23, 19, 5, TimeSpan.FromHours(5.5));
        var text = GetSingleValue(SendProperty("when", value), "WHEN");

        var parsed = DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture);
        Assert.Equal(value, parsed);
        Assert.Equal(TimeSpan.FromHours(5.5), parsed.Offset);
    }

    [Fact]
    public void ArrayValueIsSentAsSequence()
    {
        Assert.Equal("[1,2,3]", GetSingleValue(SendProperty("values", new[] { 1, 2, 3 }, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void StringArrayValueIsSentAsSequence()
    {
        Assert.Equal("[\"abc\",\"def\"]", GetSingleValue(SendProperty("values", new[] { "abc", "def" }, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void EmptyArrayValueIsSentAsEmptySequence()
    {
        Assert.Equal("[]", GetSingleValue(SendProperty("values", Array.Empty<int>(), destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void NestedArrayValueIsSentAsNestedSequence()
    {
        var value = new[] { new[] { 1, 2 }, new[] { 3 } };

        Assert.Equal("[[1,2],[3]]", GetSingleValue(SendProperty("values", value, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void ArrayValueContainingNewlineKeepsFramingIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);

        logger
            .ForContext("values", new[] { "a\nb", "c" }, destructureObjects: true)
            .ForContext("after", "x")
            .Information("message");

        var fields = ParseDatagram(Receive());
        Assert.True(GetSingleField(fields, "VALUES").Binary);
        Assert.Equal("[\"a\\nb\",\"c\"]", GetSingleValue(fields, "VALUES"));
        Assert.Equal("x", GetSingleValue(fields, "AFTER"));
    }

    [Fact]
    public void DictionaryValueIsSentAsMapping()
    {
        var value = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };

        Assert.Equal("{\"a\":1,\"b\":2}", GetSingleValue(SendProperty("values", value, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void EmptyDictionaryValueIsSentAsEmptyMapping()
    {
        var value = new Dictionary<string, int>();

        Assert.Equal("{}", GetSingleValue(SendProperty("values", value, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void DictionaryWithNonStringKeysIsSentAsMapping()
    {
        var value = new Dictionary<int, string> { [1] = "one" };

        Assert.Equal("{\"1\":\"one\"}", GetSingleValue(SendProperty("values", value, destructureObjects: true), "VALUES"));
    }

    [Fact]
    public void DictionaryValueContainingNewlineKeepsFramingIntact()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var value = new Dictionary<string, string> { ["multi"] = "l1\nl2" };

        logger
            .ForContext("values", value, destructureObjects: true)
            .ForContext("after", "x")
            .Information("message");

        var fields = ParseDatagram(Receive());
        Assert.True(GetSingleField(fields, "VALUES").Binary);
        Assert.Equal("{\"multi\":\"l1\\nl2\"}", GetSingleValue(fields, "VALUES"));
        Assert.Equal("x", GetSingleValue(fields, "AFTER"));
    }

    private List<JournalField> SendProperty(string name, object? value, bool destructureObjects = false)
    {
        using var sink = CreateSink();
        CreateLogger(sink).ForContext(name, value, destructureObjects).Information("message");

        return ParseDatagram(Receive());
    }

    private static string CreateMixedText(int length)
    {
        const string pattern = "Zürich 😀 line\n";
        var builder = new StringBuilder(length + pattern.Length);
        while (builder.Length < length)
        {
            builder.Append(pattern);
        }

        var text = builder.ToString(0, length);
        return char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }

    [Fact]
    public void EventLargerThanSocketSendBufferIsSentThroughSealedMemfd()
    {
        using var sink = CreateSink();
        var logger = CreateLogger(sink);
        var text = new string('x', 1024 * 1024);

        logger.Information("{Big}", text);

        var (datagram, fileDescriptor) = FileDescriptorReceiver.Receive(_server);
        using (fileDescriptor)
        {
            Assert.Empty(datagram);
            Assert.NotNull(fileDescriptor);

            const int sealSeal = 1, sealShrink = 2, sealGrow = 4, sealWrite = 8;
            Assert.Equal(sealSeal | sealShrink | sealGrow | sealWrite, FileDescriptorReceiver.GetSeals(fileDescriptor));

            var fields = ParseDatagram(FileDescriptorReceiver.ReadAll(fileDescriptor));
            Assert.Equal(text, GetSingleValue(fields, "MESSAGE"));
            Assert.Equal(text, GetSingleValue(fields, "BIG"));
            Assert.Equal("{Big}", GetSingleValue(fields, "MESSAGE_TEMPLATE"));
            Assert.Equal("6", GetSingleValue(fields, "PRIORITY"));
        }
    }

    [Fact]
    public void SmallEventIsSentInline()
    {
        using var sink = new SerilogJournaldSink(_socketPath);
        var logger = CreateLogger(sink);
        var text = new string('z', 1000);

        logger.Information(text);

        var (datagram, fileDescriptor) = FileDescriptorReceiver.Receive(_server);
        using (fileDescriptor)
        {
            Assert.Null(fileDescriptor);
            Assert.Equal(text, GetSingleValue(ParseDatagram(datagram), "MESSAGE"));
        }
    }

    private SerilogJournaldSink CreateSink()
    {
        return new SerilogJournaldSink(_socketPath);
    }

    private static ILogger CreateLogger(ILogEventSink sink)
    {
        return new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
    }

    private byte[] Receive()
    {
        var buffer = new byte[256 * 1024];
        var length = _server.Receive(buffer);
        return buffer.AsSpan(0, length).ToArray();
    }

    private static string GetSingleValue(List<JournalField> fields, string name)
    {
        return Encoding.UTF8.GetString(GetSingleField(fields, name).Value);
    }

    private static JournalField GetSingleField(List<JournalField> fields, string name)
    {
        return fields.Single(f => f.Name == name);
    }

    private static List<JournalField> ParseDatagram(byte[] data)
    {
        var fields = new List<JournalField>();
        var pos = 0;

        while (pos < data.Length)
        {
            var nameEnd = pos;
            while (nameEnd < data.Length && data[nameEnd] != (byte)'=' && data[nameEnd] != (byte)'\n')
            {
                nameEnd++;
            }

            if (nameEnd >= data.Length)
            {
                throw new InvalidDataException("Field name is not terminated");
            }

            var name = Encoding.ASCII.GetString(data, pos, nameEnd - pos);

            if (data[nameEnd] == (byte)'=')
            {
                pos = nameEnd + 1;
                var valueEnd = Array.IndexOf(data, (byte)'\n', pos);
                if (valueEnd < 0)
                {
                    throw new InvalidDataException($"Value of {name} is not terminated");
                }

                fields.Add(new JournalField(name, data[pos..valueEnd], false));
                pos = valueEnd + 1;
            }
            else
            {
                pos = nameEnd + 1;
                if (pos + sizeof(ulong) > data.Length)
                {
                    throw new InvalidDataException($"Size of {name} is truncated");
                }

                var size = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, sizeof(ulong)));
                pos += sizeof(ulong);
                if ((ulong)(data.Length - pos) < size + 1)
                {
                    throw new InvalidDataException($"Value of {name} is truncated");
                }

                var valueLength = (int)size;
                fields.Add(new JournalField(name, data[pos..(pos + valueLength)], true));
                pos += valueLength;

                if (data[pos] != (byte)'\n')
                {
                    throw new InvalidDataException($"Value of {name} is not newline-terminated");
                }

                pos++;
            }
        }

        return fields;
    }

    private sealed record JournalField(string Name, byte[] Value, bool Binary);

    private static void AssertContainsBytes(byte[] data, byte[] expected)
    {
        Assert.True(data.AsSpan().IndexOf(expected) >= 0, $"Expected datagram to contain {Encoding.ASCII.GetString(expected)}");
    }
}
