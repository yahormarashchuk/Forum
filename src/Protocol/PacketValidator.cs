using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Forum.Protocol;

/// <summary>Semantic checks on a typed packet that a closed schema cannot express.</summary>
public static partial class PacketValidator
{
    private static readonly string[] ReservedDeviceNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "COM0", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "CONIN$", "CONOUT$"];

    public static IReadOnlyList<Diagnostic> Validate(SealedPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        var bag = new DiagnosticBag();

        if (packet.SchemaVersion != ProtocolLimits.SchemaVersion)
        {
            bag.Error(DiagnosticCodes.UnsupportedVersion, "/schemaVersion", "Only protocol version " + ProtocolLimits.SchemaVersion + " is supported.");
        }

        LocalId(packet.TaskId, "/taskId", bag);
        if (packet.Revision is < 1 or > ProtocolLimits.MaxRevision)
        {
            bag.Error(DiagnosticCodes.InvalidValue, "/revision", "Revision must be a positive integer.");
        }

        Prose(packet.Objective, "/objective", bag, required: true);
        Prose(packet.AuthorizedPurpose, "/authorizedPurpose", bag, required: true);
        for (var i = 0; i < packet.Constraints.Count; i++)
        {
            Prose(packet.Constraints[i], $"/constraints/{i}", bag, required: true);
        }

        var requirementIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < packet.Requirements.Count; i++)
        {
            var r = packet.Requirements[i];
            LocalId(r.Id, $"/requirements/{i}/id", bag);
            Unique(requirementIds, r.Id, $"/requirements/{i}/id", bag);
            Prose(r.Statement, $"/requirements/{i}/statement", bag, required: true);
        }

        var inputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exactInputPaths = new HashSet<string>(StringComparer.Ordinal);
        long totalInput = 0;
        for (var i = 0; i < packet.InputFiles.Count; i++)
        {
            var f = packet.InputFiles[i];
            var field = $"/inputFiles/{i}";
            RelativePath(f.Path, field + "/path", bag);
            Unique(inputPaths, f.Path, field + "/path", bag);
            exactInputPaths.Add(f.Path);
            if (i > 0 && string.CompareOrdinal(packet.InputFiles[i - 1].Path, f.Path) >= 0)
            {
                bag.Error(DiagnosticCodes.ManifestOrder, field + "/path", "Input files must be sorted by path in ordinal order.");
            }

            Sha256(f.Digest, field + "/digest", bag);
            if (f.Size is < 0 or > ProtocolLimits.MaxInputFileBytes)
            {
                bag.Error(DiagnosticCodes.BudgetExceeded, field + "/size", $"File size must be 0..{ProtocolLimits.MaxInputFileBytes} bytes.");
            }

            totalInput += Math.Max(0, f.Size);
        }

        if (totalInput > ProtocolLimits.MaxTotalInputBytes)
        {
            bag.Error(DiagnosticCodes.BudgetExceeded, "/inputFiles", $"Input files exceed {ProtocolLimits.MaxTotalInputBytes} bytes in total.");
        }

        var interfaceNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < packet.Interfaces.Count; i++)
        {
            var c = packet.Interfaces[i];
            var field = $"/interfaces/{i}";
            if (!ContractName().IsMatch(c.Name))
            {
                bag.Error(DiagnosticCodes.InvalidValue, field + "/name", "Interface name must be an identifier.");
            }

            Unique(interfaceNames, c.Name, field + "/name", bag);
            if (!VersionToken().IsMatch(c.Version))
            {
                bag.Error(DiagnosticCodes.InvalidValue, field + "/version", "Interface version must be a short version token.");
            }

            if (RelativePath(c.Source, field + "/source", bag) && !exactInputPaths.Contains(c.Source))
            {
                bag.Error(DiagnosticCodes.ContractMissing, field + "/source", "Interface source bytes are not among the input files.");
            }
        }

        var dependencyNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < packet.DependencyInputs.Count; i++)
        {
            LocalId(packet.DependencyInputs[i].Name, $"/dependencyInputs/{i}/name", bag);
            Unique(dependencyNames, packet.DependencyInputs[i].Name, $"/dependencyInputs/{i}/name", bag);
            Sha256(packet.DependencyInputs[i].Digest, $"/dependencyInputs/{i}/digest", bag);
        }

        var changePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < packet.PermittedChanges.Count; i++)
        {
            var change = packet.PermittedChanges[i];
            var field = $"/permittedChanges/{i}";
            if (!RelativePath(change.Path, field + "/path", bag))
            {
                continue;
            }

            Unique(changePaths, change.Path, field + "/path", bag);
            if (change.Operation == ChangeOperation.Create && inputPaths.Contains(change.Path))
            {
                bag.Error(DiagnosticCodes.ChangeConflict, field, "A created file must not already be an input file (in any letter case).");
            }
            else if (change.Operation != ChangeOperation.Create && !exactInputPaths.Contains(change.Path))
            {
                bag.Error(DiagnosticCodes.ChangeConflict, field, "A modified or deleted file needs its preimage among the input files, with identical letter case.");
            }
        }

        FileDirectoryCollisions(packet, bag);

        if (packet.PermittedChanges.Count > ProtocolLimits.MaxResultFiles)
        {
            bag.Error(DiagnosticCodes.BudgetExceeded, "/permittedChanges", "More permitted changes than result files allowed.");
        }

        var criterionIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < packet.Criteria.Count; i++)
        {
            var c = packet.Criteria[i];
            var field = $"/criteria/{i}";
            LocalId(c.Id, field + "/id", bag);
            Unique(criterionIds, c.Id, field + "/id", bag);
            Prose(c.Given, field + "/given", bag, required: true);
            Prose(c.When, field + "/when", bag, required: true);
            Prose(c.Then, field + "/then", bag, required: true);
            if (c.Evidence.Distinct().Count() != c.Evidence.Count)
            {
                bag.Error(DiagnosticCodes.DuplicateEntry, field + "/evidence", "Evidence kinds must be distinct.");
            }
        }

        if (packet.ExpectedArtifacts.Distinct().Count() != packet.ExpectedArtifacts.Count)
        {
            bag.Error(DiagnosticCodes.DuplicateEntry, "/expectedArtifacts", "Artifact kinds must be distinct.");
        }

        LocalId(packet.BuildRecipeId, "/buildRecipeId", bag);
        Prose(packet.Completion, "/completion", bag, required: true);

        var budgets = packet.Budgets;
        if (budgets.MaxResultBytes is < 1 or > ProtocolLimits.MaxResultBytes)
        {
            bag.Error(DiagnosticCodes.BudgetExceeded, "/budgets/maxResultBytes", $"Result bytes must be 1..{ProtocolLimits.MaxResultBytes}.");
        }

        if (budgets.MaxResultFiles is < 1 or > ProtocolLimits.MaxResultFiles)
        {
            bag.Error(DiagnosticCodes.BudgetExceeded, "/budgets/maxResultFiles", $"Result files must be 1..{ProtocolLimits.MaxResultFiles}.");
        }

        if (budgets.MaxDurationSeconds is < 1 or > ProtocolLimits.MaxDurationSeconds)
        {
            bag.Error(DiagnosticCodes.BudgetExceeded, "/budgets/maxDurationSeconds", $"Duration must be 1..{ProtocolLimits.MaxDurationSeconds} seconds.");
        }

        if (!DateTime.TryParseExact(packet.ExpiresAt, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out _))
        {
            bag.Error(DiagnosticCodes.InvalidValue, "/expiresAt", "Expiry must be UTC in the form yyyy-MM-ddTHH:mm:ssZ.");
        }

        return bag.Items;
    }

    /// <summary>
    /// A safe staged relative path: forward slashes, no empty, '.', '..' or reserved segments, no drive,
    /// UNC, device, stream or trailing dot/space forms, printable ASCII-compatible characters only.
    /// </summary>
    public static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 260 || path[0] == '/' || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return false;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.StartsWith(' ') || segment.StartsWith('-') || !PathSegment().IsMatch(segment))
            {
                return false;
            }

            // Windows resolves 'NUL', 'nul.txt' and (on some versions) 'NUL .cs' to devices.
            var stem = segment.Split('.')[0].TrimEnd(' ');
            if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A path may not be both a file and a parent directory of another path (case-insensitively).</summary>
    private static void FileDirectoryCollisions(SealedPacket packet, DiagnosticBag bag)
    {
        var all = packet.InputFiles.Select(f => f.Path).Concat(packet.PermittedChanges.Select(c => c.Path))
            .Where(IsSafeRelativePath).ToList();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in all)
        {
            for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash > 0; slash = path.IndexOf('/', slash + 1))
            {
                directories.Add(path[..slash]);
            }
        }

        foreach (var path in all.Where(directories.Contains).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bag.Error(DiagnosticCodes.InvalidPath, "/permittedChanges", "A path is used both as a file and as a directory.");
        }
    }

    private static bool RelativePath(string path, string field, DiagnosticBag bag)
    {
        if (IsSafeRelativePath(path))
        {
            return true;
        }

        bag.Error(DiagnosticCodes.InvalidPath, field, "Path must be a safe relative path with '/' separators.");
        return false;
    }

    private static void LocalId(string value, string field, DiagnosticBag bag)
    {
        if (!LocalIdPattern().IsMatch(value))
        {
            bag.Error(DiagnosticCodes.InvalidValue, field, "Identifier must match [A-Za-z][A-Za-z0-9._-]{0,63}.");
        }
    }

    private static void Sha256(string value, string field, DiagnosticBag bag)
    {
        if (!DigestPattern().IsMatch(value))
        {
            bag.Error(DiagnosticCodes.InvalidValue, field, "Digest must be 'sha256:' followed by 64 lowercase hex digits.");
        }
    }

    private static void Unique(HashSet<string> seen, string value, string field, DiagnosticBag bag)
    {
        if (!seen.Add(value))
        {
            bag.Error(DiagnosticCodes.DuplicateEntry, field, "Value is not unique.");
        }
    }

    /// <summary>Rejects blank prose and characters that can hide or reorder text (controls, bidi overrides, zero-width).</summary>
    private static void Prose(string value, string field, DiagnosticBag bag, bool required)
    {
        if (required && string.IsNullOrWhiteSpace(value))
        {
            bag.Error(DiagnosticCodes.InvalidValue, field, "Text is required.");
            return;
        }

        if (!CanonicalJson.IsWellFormed(value))
        {
            bag.Error(DiagnosticCodes.UnsafeText, field, "Text contains an unpaired surrogate.");
            return;
        }

        foreach (var rune in value.EnumerateRunes())
        {
            if (IsHiddenOrControl(rune))
            {
                bag.Error(DiagnosticCodes.UnsafeText, field, $"Text contains a control, format or invisible character U+{rune.Value:X4}.");
                return;
            }
        }
    }

    /// <summary>
    /// Characters a reviewer cannot see or that reorder text: controls, line/paragraph separators, format
    /// characters (bidi controls, zero-width, word joiner, soft hyphen, Unicode tags), private use,
    /// surrogates, unassigned code points and other default-ignorable characters such as variation selectors.
    /// </summary>
    public static bool IsHiddenOrControl(Rune rune)
    {
        var c = rune.Value;
        if (c is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFFA0
            or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0000 and <= 0xE0FFF))
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    [GeneratedRegex(ProtocolPatterns.LocalId, RegexOptions.CultureInvariant)]
    private static partial Regex LocalIdPattern();

    [GeneratedRegex(ProtocolPatterns.Digest, RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    [GeneratedRegex(ProtocolPatterns.ContractName, RegexOptions.CultureInvariant)]
    private static partial Regex ContractName();

    [GeneratedRegex(ProtocolPatterns.Version, RegexOptions.CultureInvariant)]
    private static partial Regex VersionToken();

    [GeneratedRegex(ProtocolPatterns.PathSegment, RegexOptions.CultureInvariant)]
    private static partial Regex PathSegment();
}
