using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Forum.Protocol;

/// <summary>
/// Canonical JSON text for protocol messages, independent of runtime encoder tables: no insignificant
/// whitespace, members in the given order, integers as written, and strings escaped only where JSON
/// requires it — '"', '\' and U+0000..U+001F (\b \t \n \f \r or \u00xx). Every other character, including
/// non-BMP scalars, is written as raw UTF-8. This matches ECMAScript JSON.stringify for well-formed text.
/// </summary>
public static class CanonicalJson
{
    public static byte[] Write(JsonElement element)
    {
        var builder = new StringBuilder();
        Append(element, builder);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    /// <summary>True when the text has no unpaired UTF-16 surrogate (and so has exactly one UTF-8 form).</summary>
    public static bool IsWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void Append(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var firstMember = true;
                foreach (var member in element.EnumerateObject())
                {
                    if (!firstMember)
                    {
                        builder.Append(',');
                    }

                    firstMember = false;
                    AppendString(member.Name, builder);
                    builder.Append(':');
                    Append(member.Value, builder);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }

                    firstItem = false;
                    Append(item, builder);
                }

                builder.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(element.GetString()!, builder);
                break;
            case JsonValueKind.Number:
                builder.Append(element.TryGetInt64(out var integer)
                    ? integer.ToString(CultureInfo.InvariantCulture)
                    : throw new InvalidOperationException("Protocol messages carry integers only."));
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            case JsonValueKind.Null:
                builder.Append("null");
                break;
            default:
                throw new InvalidOperationException("Unsupported JSON value.");
        }
    }

    private static void AppendString(string value, StringBuilder builder)
    {
        if (!IsWellFormed(value))
        {
            throw new InvalidOperationException("Protocol text must be well-formed Unicode.");
        }

        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                case < ' ': builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: builder.Append(c); break;
            }
        }

        builder.Append('"');
    }
}
