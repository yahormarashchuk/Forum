using System.Collections.Immutable;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Forum.Worker.Native;
using Microsoft.Win32.SafeHandles;

namespace Forum.Worker.Staging;

internal enum AreaAccess
{
    /// <summary>List, read and execute only. Immutable inputs and Worker-owned tools.</summary>
    ReadExecute,

    /// <summary>Create, write and delete below the area root; the root itself cannot be deleted or renamed.</summary>
    Modify,
}

internal sealed record WorkspaceArea(string Name, AreaAccess Access);

/// <summary>One file to materialize: area, validated relative path, exact bytes and their expected digest.</summary>
internal sealed record StagedFile(string Area, string Path, ReadOnlyMemory<byte> Content, string Digest);

internal sealed record ManifestEntry(string Area, string Path, long Size, string Digest);

/// <summary>The attempt's staged inputs and the actual DACL grants on each area.</summary>
internal sealed record WorkspaceManifest(
    string AttemptId,
    string AppContainerSid,
    ImmutableArray<ManifestEntry> Entries,
    ImmutableSortedDictionary<string, string> AreaSddl,
    string Digest);

internal enum SnapshotIssueKind
{
    ReparsePoint,
    HardLink,
    AlternateStream,
    TooManyEntries,
    TooManyBytes,
    Unreadable,
}

internal sealed record SnapshotIssue(SnapshotIssueKind Kind, string Area, string Path);

internal enum ChangeKind
{
    Added,
    Modified,
    Deleted,
}

internal sealed record WorkspaceChange(ChangeKind Kind, string Area, string Path, long? Size, string? Digest);

/// <summary>Regular-file state of the whole tree after the attempt's Job is empty.</summary>
internal sealed record WorkspaceSnapshot(ImmutableArray<ManifestEntry> Files, ImmutableArray<SnapshotIssue> Issues, ImmutableArray<WorkspaceChange> Changes)
{
    public bool Clean => Issues.IsEmpty;
}

internal sealed record CleanupResult(bool Removed, int Attempts, int RemainingEntries, string? LastError, int? ProfileDeleteResult)
{
    /// <summary>The directory or the AppContainer profile (whose storage the attempt could write) is still present.</summary>
    public bool Quarantined => !Removed || ProfileDeleteResult is not (null or 0);
}

internal sealed class StagingException(string code, string detail) : Exception(code + ": " + detail)
{
    public string Code { get; } = code;
}

/// <summary>
/// A fresh per-attempt directory under a controlled root. The attempt directory itself grants the attempt's
/// AppContainer nothing; each area grants exactly its declared access, with inheritance from the parent disabled.
/// </summary>
internal sealed class AttemptWorkspace
{
    public const int MaxSnapshotEntries = 50_000;

    /// <summary>The snapshot stops hashing past this many bytes; the attempt is then not clean.</summary>
    public const long MaxSnapshotBytes = 2L << 30;

    private static readonly FileSystemRights AreaSelfModify =
        FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories
        | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles;

    private readonly ImmutableArray<WorkspaceArea> _areas;
    private readonly SecurityIdentifier _attemptSid;
    private ImmutableArray<ManifestEntry> _staged = [];

    private AttemptWorkspace(string attemptId, string path, SecurityIdentifier attemptSid, ImmutableArray<WorkspaceArea> areas)
    {
        AttemptId = attemptId;
        Root = path;
        _attemptSid = attemptSid;
        _areas = areas;
    }

    public string AttemptId { get; }

    public string Root { get; }

    public string AreaPath(string area) =>
        _areas.Any(a => a.Name == area) ? Path.Join(Root, area) : throw new ArgumentException("Unknown area " + area, nameof(area));

    /// <summary>Creates (or validates) the controlled root: owner and SYSTEM only, not a reparse point.</summary>
    public static string EnsureControlledRoot(string controlledRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlledRoot);
        if (!Path.IsPathFullyQualified(controlledRoot) || controlledRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new StagingException("ROOT_NOT_LOCAL_ABSOLUTE", controlledRoot);
        }

        var full = Path.GetFullPath(controlledRoot);
        var info = new DirectoryInfo(full);
        if (!info.Exists)
        {
            info.Create(OwnerOnly());
            info.Refresh();
        }

        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new StagingException("ROOT_REPARSE_POINT", full);
        }

        var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (owner is null || !owner.Equals(CurrentUser()))
        {
            throw new StagingException("ROOT_OWNER_UNEXPECTED", full);
        }

        return full;
    }

    /// <summary>Attempt ids are 1–40 characters of [a-z0-9-]; the host must never reuse one (the AppContainer SID derives from it).</summary>
    public static bool IsValidAttemptId(string? attemptId) =>
        !string.IsNullOrEmpty(attemptId) && attemptId.Length <= 40 && attemptId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static AttemptWorkspace Create(string controlledRoot, string attemptId, SecurityIdentifier attemptSid, IEnumerable<WorkspaceArea> areas)
    {
        ArgumentNullException.ThrowIfNull(attemptSid);
        ArgumentNullException.ThrowIfNull(areas);
        if (!IsValidAttemptId(attemptId))
        {
            throw new StagingException("ATTEMPT_ID_INVALID", attemptId ?? string.Empty);
        }

        var root = EnsureControlledRoot(controlledRoot);
        var path = Path.Join(root, attemptId);
        if (Path.Exists(path))
        {
            throw new StagingException("ATTEMPT_EXISTS", attemptId);
        }

        var areaList = areas.ToImmutableArray();
        if (areaList.IsEmpty || areaList.Any(a => StagedPath.Reject(a.Name) is not null || a.Name.Contains('/', StringComparison.Ordinal))
            || areaList.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != areaList.Length)
        {
            throw new StagingException("AREA_INVALID", string.Join(",", areaList.Select(a => a.Name)));
        }

        new DirectoryInfo(path).Create(OwnerOnly());
        foreach (var area in areaList)
        {
            var security = OwnerOnly();
            if (area.Access == AreaAccess.ReadExecute)
            {
                security.AddAccessRule(new FileSystemAccessRule(attemptSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            else
            {
                // The area root: list, create and delete children, but no DELETE/WRITE_DAC on the root itself.
                security.AddAccessRule(new FileSystemAccessRule(attemptSid, AreaSelfModify | FileSystemRights.Synchronize,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(attemptSid, FileSystemRights.Modify | FileSystemRights.Synchronize,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
            }

            new DirectoryInfo(Path.Join(path, area.Name)).Create(security);
        }

        return new AttemptWorkspace(attemptId, path, attemptSid, areaList);
    }

    /// <summary>Writes each file with create-new semantics after checking its digest, then confirms identity by handle.</summary>
    public WorkspaceManifest Stage(IReadOnlyCollection<StagedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
        {
            if (!_areas.Any(a => a.Name == file.Area))
            {
                throw new StagingException("AREA_UNKNOWN", file.Area);
            }

            if (StagedPath.Reject(file.Path) is { } reason)
            {
                throw new StagingException(reason, file.Path);
            }
        }

        var collisions = StagedPath.Collisions(files.Select(f => f.Area + "/" + f.Path));
        if (collisions.Count > 0)
        {
            throw new StagingException("PATH_COLLISION", collisions[0]);
        }

        var entries = ImmutableArray.CreateBuilder<ManifestEntry>(files.Count);
        foreach (var file in files.OrderBy(f => f.Area, StringComparer.Ordinal).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            var digest = Digest(file.Content.Span);
            if (!string.Equals(digest, file.Digest, StringComparison.Ordinal))
            {
                throw new StagingException("DIGEST_MISMATCH", file.Area + "/" + file.Path);
            }

            var areaRoot = AreaPath(file.Area);
            var target = StagedPath.ToNative(areaRoot, file.Path);
            var parent = Path.GetDirectoryName(target)!;
            if (!string.Equals(parent, areaRoot, StringComparison.Ordinal))
            {
                Directory.CreateDirectory(parent);
            }

            using (var handle = File.OpenHandle(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var final = FinalPath(handle);
                if (!string.Equals(final, target, StringComparison.OrdinalIgnoreCase))
                {
                    throw new StagingException("PATH_ALIAS", file.Area + "/" + file.Path);
                }

                RandomAccess.Write(handle, file.Content.Span, 0);
                if (LinkCount(handle) != 1)
                {
                    throw new StagingException("HARD_LINK", file.Area + "/" + file.Path);
                }
            }

            entries.Add(new ManifestEntry(file.Area, file.Path, file.Content.Length, digest));
        }

        _staged = entries.ToImmutable();
        var sddl = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal,
            _areas.Select(a => KeyValuePair.Create(a.Name, AreaSddl(a.Name))));
        return new WorkspaceManifest(AttemptId, _attemptSid.Value, _staged, sddl, ManifestDigest(_staged));
    }

    /// <summary>The DACL actually on an area root, with the attempt SID shown as "ATTEMPT".</summary>
    public string AreaSddl(string area) =>
        new DirectoryInfo(AreaPath(area)).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access)
            .Replace(_attemptSid.Value, "ATTEMPT", StringComparison.Ordinal)
            .Replace(CurrentUser().Value, "OWNER", StringComparison.Ordinal);

    /// <summary>
    /// Enumerates every area without following reparse points. Must run only after the attempt's Job is empty.
    /// </summary>
    public WorkspaceSnapshot Snapshot()
    {
        var files = ImmutableArray.CreateBuilder<ManifestEntry>();
        var issues = ImmutableArray.CreateBuilder<SnapshotIssue>();
        var visited = 0;
        var hashed = 0L;
        foreach (var area in _areas)
        {
            var pending = new Stack<(string Native, string Relative)>();
            pending.Push((AreaPath(area.Name), string.Empty));
            while (pending.Count > 0)
            {
                var (directory, relative) = pending.Pop();
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    if (++visited > MaxSnapshotEntries)
                    {
                        issues.Add(new SnapshotIssue(SnapshotIssueKind.TooManyEntries, area.Name, relative));
                        return Finish(files, issues);
                    }

                    var path = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        issues.Add(new SnapshotIssue(SnapshotIssueKind.ReparsePoint, area.Name, path));
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        pending.Push((entry.FullName, path));
                        continue;
                    }

                    try
                    {
                        if (HasAlternateStream(entry.FullName))
                        {
                            issues.Add(new SnapshotIssue(SnapshotIssueKind.AlternateStream, area.Name, path));
                        }

                        using var handle = File.OpenHandle(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (LinkCount(handle) != 1)
                        {
                            issues.Add(new SnapshotIssue(SnapshotIssueKind.HardLink, area.Name, path));
                            continue;
                        }

                        var length = RandomAccess.GetLength(handle);
                        if ((hashed += length) > MaxSnapshotBytes)
                        {
                            issues.Add(new SnapshotIssue(SnapshotIssueKind.TooManyBytes, area.Name, path));
                            return Finish(files, issues);
                        }

                        files.Add(new ManifestEntry(area.Name, path, length, Digest(handle)));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        issues.Add(new SnapshotIssue(SnapshotIssueKind.Unreadable, area.Name, path));
                    }
                }
            }
        }

        return Finish(files, issues);
    }

    /// <summary>
    /// Deletes the attempt directory without following links, retrying a bounded number of times. A failure leaves
    /// the directory quarantined for a later fenced retry.
    /// </summary>
    public CleanupResult Cleanup(AppContainerIdentity? identity = null, int attempts = 5)
    {
        string? lastError = null;
        var tries = 0;
        for (var delay = 50; tries < attempts; delay *= 2)
        {
            tries++;
            try
            {
                if (Directory.Exists(Root))
                {
                    DeleteTree(new DirectoryInfo(Root));
                }

                lastError = null;
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                lastError = e.GetType().Name + ": " + e.Message.Replace(Root, "<attempt>", StringComparison.OrdinalIgnoreCase);
                if (tries < attempts)
                {
                    Thread.Sleep(delay);
                }
            }
        }

        identity?.Dispose();
        var remaining = Directory.Exists(Root) ? CountEntries(Root) : 0;
        return new CleanupResult(!Directory.Exists(Root), tries, remaining, lastError, identity?.DeleteResult);
    }

    /// <summary>
    /// Leaves the attempt directory untouched for a fenced retry, used when the Job could not be confirmed empty:
    /// a live process could still swap entries under a delete.
    /// </summary>
    public CleanupResult Quarantine(AppContainerIdentity? identity, string reason)
    {
        // The profile stays with the quarantined directory; host reconciliation removes both.
        identity?.Release(deleteProfile: false);
        return new CleanupResult(false, 0, Directory.Exists(Root) ? CountEntries(Root) : 0, reason, null);
    }

    public static string Digest(ReadOnlySpan<byte> content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    private static string Digest(SafeFileHandle handle)
    {
        using var stream = new FileStream(handle, FileAccess.Read, 0, false);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private WorkspaceSnapshot Finish(ImmutableArray<ManifestEntry>.Builder files, ImmutableArray<SnapshotIssue>.Builder issues)
    {
        var current = files.ToDictionary(f => (f.Area, f.Path));
        var changes = ImmutableArray.CreateBuilder<WorkspaceChange>();
        foreach (var staged in _staged)
        {
            if (!current.TryGetValue((staged.Area, staged.Path), out var now))
            {
                changes.Add(new WorkspaceChange(ChangeKind.Deleted, staged.Area, staged.Path, null, null));
            }
            else if (now.Digest != staged.Digest)
            {
                changes.Add(new WorkspaceChange(ChangeKind.Modified, staged.Area, staged.Path, now.Size, now.Digest));
            }
        }

        var stagedKeys = _staged.Select(s => (s.Area, s.Path)).ToHashSet();
        changes.AddRange(files.Where(f => !stagedKeys.Contains((f.Area, f.Path)))
            .Select(f => new WorkspaceChange(ChangeKind.Added, f.Area, f.Path, f.Size, f.Digest)));
        var ordered = changes.OrderBy(c => c.Area, StringComparer.Ordinal).ThenBy(c => c.Path, StringComparer.Ordinal).ToImmutableArray();
        return new WorkspaceSnapshot(
            [.. files.OrderBy(f => f.Area, StringComparer.Ordinal).ThenBy(f => f.Path, StringComparer.Ordinal)],
            [.. issues.OrderBy(i => i.Area, StringComparer.Ordinal).ThenBy(i => i.Path, StringComparer.Ordinal)],
            ordered);
    }

    private static void DeleteTree(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }

            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Remove the link itself; never descend into or delete its target.
                if (entry is DirectoryInfo link)
                {
                    link.Delete(false);
                }
                else
                {
                    entry.Delete();
                }
            }
            else if (entry is DirectoryInfo child)
            {
                DeleteTree(child);
            }
            else
            {
                entry.Delete();
            }
        }

        directory.Delete(false);
    }

    private static int CountEntries(string root)
    {
        try
        {
            return new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Count();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static string ManifestDigest(ImmutableArray<ManifestEntry> entries)
    {
        var builder = new StringBuilder("forum-workspace-manifest-v1\n");
        foreach (var entry in entries)
        {
            builder.Append(entry.Area).Append('\t').Append(entry.Path).Append('\t')
                .Append(entry.Size.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(entry.Digest).Append('\n');
        }

        return Digest(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static DirectorySecurity OwnerOnly()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(CurrentUser());
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    private static uint LinkCount(SafeFileHandle handle) =>
        Interop.GetFileInformationByHandle(handle, out var info) ? info.NumberOfLinks : throw AttemptJob.Failure("GetFileInformationByHandle");

    private static unsafe string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[32768];
        uint length;
        fixed (char* pointer = buffer)
        {
            length = Interop.GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
        }

        if (length == 0 || length >= buffer.Length)
        {
            throw AttemptJob.Failure("GetFinalPathNameByHandle");
        }

        var path = new string(buffer, 0, (int)length);
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static bool HasAlternateStream(string path)
    {
        var find = Interop.FindFirstStream(path, Interop.FindStreamInfoStandard, out var data, 0);
        if (find == new IntPtr(-1))
        {
            return false;
        }

        try
        {
            var count = 0;
            do
            {
                count++;
                if (count > 1 || StreamName(data) != "::$DATA")
                {
                    return true;
                }
            }
            while (Interop.FindNextStream(find, out data));

            return false;
        }
        finally
        {
            Interop.FindClose(find);
        }
    }

    private static unsafe string StreamName(Interop.Win32FindStreamData data) => new(data.StreamName);
}
