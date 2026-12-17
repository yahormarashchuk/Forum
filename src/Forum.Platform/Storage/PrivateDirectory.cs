using System.Security.AccessControl;
using System.Security.Principal;
using Forum.Core.Chats;

namespace Forum.Platform.Storage;

/// <summary>
/// The per-profile data directory: on a local fixed volume, never a reparse point, owned by the current user, with a
/// protected DACL granting only that user and SYSTEM. Database, WAL, SHM and backups inherit it.
/// </summary>
internal static class PrivateDirectory
{
    public static string Ensure(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ChatStoreException("DATA_DIRECTORY_NOT_LOCAL");
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows())
        {
            var drive = new DriveInfo(Path.GetPathRoot(full)!);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
            {
                throw new ChatStoreException("DATA_DIRECTORY_NOT_LOCAL");
            }

            EnsureWindows(full);
        }
        else
        {
            Directory.CreateDirectory(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return full;
    }

    /// <summary>The DACL a private directory must carry, for tests and evidence.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static DirectorySecurity Security()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(CurrentUser());
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool OwnedBySelf(SecurityIdentifier owner)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return owner == identity.User || owner == identity.Owner;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EnsureWindows(string full)
    {
        var directory = new DirectoryInfo(full);
        if (!directory.Exists)
        {
            if (directory.Parent is { Exists: false } parent)
            {
                parent.Create();
            }

            directory.Create(Security());
            return;
        }

        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ChatStoreException("DATA_DIRECTORY_REPARSE_POINT");
        }

        var owner = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        // The user, or the default owner this process's own token stamps on new objects (BUILTIN\Administrators for an
        // elevated token). Anything else was created by another principal. The protected DACL below then re-owns the
        // directory to the user.
        if (owner is not SecurityIdentifier sid || !OwnedBySelf(sid))
        {
            throw new ChatStoreException("DATA_DIRECTORY_OWNER_UNEXPECTED");
        }

        // Re-apply the protected DACL, then make every existing child (database, WAL, lock, backups) inherit only it:
        // explicit ACEs or a protected DACL placed on a child are removed. Reparse points are never followed.
        directory.SetAccessControl(Security());
        foreach (var child in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (child is DirectoryInfo childDirectory)
            {
                var inherited = new DirectorySecurity();
                inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                childDirectory.SetAccessControl(inherited);
            }
            else if (child is FileInfo file)
            {
                var inherited = new FileSecurity();
                inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                file.SetAccessControl(inherited);
            }
        }
    }
}
