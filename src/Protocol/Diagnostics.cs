using System.Text;

namespace Forum.Protocol;

public enum DiagnosticSeverity
{
    Warning,
    Error,
}

/// <summary>A bounded, stable diagnostic. Messages come from fixed templates plus sanitized short tokens.</summary>
public sealed record Diagnostic(string Code, DiagnosticSeverity Severity, string Field, string Message);

/// <summary>Stable diagnostic codes (docs/TASK-COMPILER.md "Diagnostics and revisions").</summary>
public static class DiagnosticCodes
{
    public const string PacketTooLarge = "PACKET_TOO_LARGE";
    public const string MalformedJson = "MALFORMED_JSON";
    public const string DepthExceeded = "DEPTH_EXCEEDED";
    public const string UnknownField = "UNKNOWN_FIELD";
    public const string PrivateField = "PRIVATE_FIELD";
    public const string DuplicateField = "DUPLICATE_FIELD";
    public const string MissingField = "MISSING_FIELD";
    public const string InvalidType = "INVALID_TYPE";
    public const string InvalidValue = "INVALID_VALUE";
    public const string TooLong = "TOO_LONG";
    public const string TooManyItems = "TOO_MANY_ITEMS";
    public const string EmptyCollection = "EMPTY_COLLECTION";
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string UnsafeText = "UNSAFE_TEXT";
    public const string InvalidPath = "INVALID_PATH";
    public const string DuplicateEntry = "DUPLICATE_ENTRY";
    public const string ManifestOrder = "MANIFEST_ORDER";
    public const string ContractMissing = "CONTRACT_MISSING";
    public const string ChangeConflict = "CHANGE_CONFLICT";
    public const string BudgetExceeded = "BUDGET_EXCEEDED";
    public const string NonCanonical = "NON_CANONICAL";
    public const string TooManyDiagnostics = "TOO_MANY_DIAGNOSTICS";
}

/// <summary>Collects at most <see cref="ProtocolLimits.MaxDiagnostics"/> entries, then records one overflow marker.</summary>
public sealed class DiagnosticBag
{
    private const int MaxTokenLength = 64;
    private const int MaxFieldLength = 256;
    private readonly List<Diagnostic> _items = [];
    private bool _overflowed;

    public IReadOnlyList<Diagnostic> Items => _items;

    public bool HasErrors => _items.Exists(d => d.Severity == DiagnosticSeverity.Error);

    public void Error(string code, string field, string message) => Add(code, DiagnosticSeverity.Error, field, message);

    public void Warning(string code, string field, string message) => Add(code, DiagnosticSeverity.Warning, field, message);

    public void AddRange(IEnumerable<Diagnostic> diagnostics)
    {
        foreach (var d in diagnostics)
        {
            Add(d.Code, d.Severity, d.Field, d.Message);
        }
    }

    /// <summary>Quotes an input-derived token (such as an unknown field name) safely and briefly.</summary>
    public static string Token(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, MaxTokenLength) + 2);
        builder.Append('\'');
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count++ == MaxTokenLength)
            {
                builder.Append('…');
                break;
            }

            builder.Append(rune.Value is >= 0x20 and < 0x7F ? (char)rune.Value : '?');
        }

        return builder.Append('\'').ToString();
    }

    private void Add(string code, DiagnosticSeverity severity, string field, string message)
    {
        if (_items.Count >= ProtocolLimits.MaxDiagnostics)
        {
            if (!_overflowed)
            {
                _overflowed = true;
                _items[^1] = new Diagnostic(DiagnosticCodes.TooManyDiagnostics, DiagnosticSeverity.Error, string.Empty,
                    "Further diagnostics were suppressed.");
            }

            return;
        }

        _items.Add(new Diagnostic(code, severity, field.Length > MaxFieldLength ? field[..MaxFieldLength] : field, message));
    }
}
