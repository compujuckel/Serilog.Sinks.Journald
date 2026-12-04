using System.Text;

namespace Serilog.Sinks.Journald.Tests;

public sealed class PropertyNamesTests
{
    [Theory]
    [InlineData("answer", "ANSWER")]
    [InlineData("ClientName", "CLIENT_NAME")]
    [InlineData("HTTPServerName", "HTTP_SERVER_NAME")]
    [InlineData("1stTry", "PROP_1ST_TRY")]
    [InlineData("42", "PROP_42")]
    [InlineData("-1", "PROP_1")]
    [InlineData("trailing--", "TRAILING")]
    [InlineData("---", "")]
    [InlineData("Message", "PROP_MESSAGE")]
    [InlineData("priority", "PROP_PRIORITY")]
    [InlineData("Exception", "PROP_EXCEPTION")]
    [InlineData("message_template", "PROP_MESSAGE_TEMPLATE")]
    [InlineData("", "")]
    [InlineData("é", "")]
    public void NormalizeProducesExpectedFieldName(string propertyName, string expected)
    {
        Assert.Equal(expected, Normalize(propertyName));
    }

    [Fact]
    public void NormalizeDoesNotEndWithUnderscoreWhenCutAtSeparator()
    {
        var propertyName = new string('a', 63) + "-b";

        Assert.Equal(new string('A', 63), Normalize(propertyName));
    }

    [Fact]
    public void NormalizeDoesNotEndWithUnderscoreWhenCutAtWordBoundary()
    {
        var propertyName = new string('a', 63) + "B";

        Assert.Equal(new string('A', 63), Normalize(propertyName));
    }

    [Fact]
    public void NormalizeCutsPrefixedNamesTo64Characters()
    {
        var result = Normalize("1" + new string('a', 100));

        Assert.Equal(64, result.Length);
        Assert.StartsWith("PROP_1AAA", result);
    }

    [Theory]
    [InlineData("MESSAGE")]
    [InlineData("PRIORITY")]
    [InlineData("EXCEPTION")]
    [InlineData("MESSAGE_TEMPLATE")]
    public void ReservedNamesAreDetected(string name)
    {
        Assert.True(PropertyNames.IsReserved(Encoding.ASCII.GetBytes(name)));
    }

    [Fact]
    public void OrdinaryNamesAreNotReserved()
    {
        Assert.False(PropertyNames.IsReserved("MESSAGE_2"u8));
    }

    private static string Normalize(string propertyName)
    {
        Span<byte> buffer = stackalloc byte[PropertyNames.MaxFieldNameLength];
        var length = PropertyNames.Normalize(propertyName, buffer);
        return Encoding.ASCII.GetString(buffer[..length]);
    }
}
