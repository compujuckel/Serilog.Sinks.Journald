namespace Serilog.Sinks.Journald;

/// <summary>
/// Converts Serilog property names into valid journal field names.
/// Field names consist of uppercase ASCII letters, digits and underscores, must not start with an underscore or a digit
/// and are limited to <see cref="MaxFieldNameLength"/> characters.
/// </summary>
internal static class PropertyNames
{
    /// <summary>
    /// The maximum length of a journal field name.
    /// </summary>
    public const int MaxFieldNameLength = 64;

    private static ReadOnlySpan<byte> PropertyPrefix => "PROP_"u8;

    /// <summary>
    /// Writes the journal field name for <paramref name="propertyName"/> into <paramref name="destination"/>.
    /// Names are converted to <c>UPPER_SNAKE_CASE</c>, characters other than ASCII letters and digits become separators,
    /// names starting with a digit or clashing with a field written by the sink itself (see <see cref="IsReserved"/>) are prefixed with <c>PROP_</c>,
    /// and the result is cut to <see cref="MaxFieldNameLength"/> characters.
    /// The result never starts or ends with an underscore.
    /// </summary>
    /// <param name="propertyName">The Serilog property name.</param>
    /// <param name="destination">The buffer that receives the field name, at least <see cref="MaxFieldNameLength"/> bytes long.</param>
    /// <returns>The length of the field name, or 0 if the property name contains no ASCII letters or digits.</returns>
    public static int Normalize(string propertyName, Span<byte> destination)
    {
        var limit = Math.Min(destination.Length, MaxFieldNameLength);
        var length = 0;

        for (var i = 0; i < propertyName.Length && length < limit; i++)
        {
            var c = propertyName[i];
            if (!char.IsAsciiLetterOrDigit(c))
            {
                length = AppendSeparator(destination, length, limit);
                continue;
            }

            if (IsWordBoundary(propertyName, i))
            {
                length = AppendSeparator(destination, length, limit);
                if (length == limit)
                {
                    break;
                }
            }

            if (length == 0 && char.IsAsciiDigit(c))
            {
                var prefix = PropertyPrefix;
                if (prefix.Length >= limit)
                {
                    return 0;
                }

                prefix.CopyTo(destination);
                length = prefix.Length;
            }

            destination[length++] = (byte)char.ToUpperInvariant(c);
        }

        // Cutting the name or a trailing separator can leave underscores at the end.
        while (length > 0 && destination[length - 1] == (byte)'_')
        {
            length--;
        }

        if (length > 0 && IsReserved(destination[..length]))
        {
            var prefix = PropertyPrefix;
            destination[..length].CopyTo(destination[prefix.Length..]);
            prefix.CopyTo(destination);
            length += prefix.Length;
        }

        return length;
    }

    /// <summary>
    /// Determines whether <paramref name="fieldName"/> is written by the sink itself. Properties with such a name are sent with the <c>PROP_</c> prefix.
    /// </summary>
    public static bool IsReserved(ReadOnlySpan<byte> fieldName)
    {
        return fieldName.SequenceEqual("MESSAGE"u8)
            || fieldName.SequenceEqual("PRIORITY"u8)
            || fieldName.SequenceEqual("EXCEPTION"u8)
            || fieldName.SequenceEqual("MESSAGE_TEMPLATE"u8);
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

    private static int AppendSeparator(Span<byte> destination, int length, int limit)
    {
        if (length > 0 && length < limit && destination[length - 1] != (byte)'_')
        {
            destination[length++] = (byte)'_';
        }

        return length;
    }
}
