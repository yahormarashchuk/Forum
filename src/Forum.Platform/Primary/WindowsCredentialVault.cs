using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Forum.Core.Primary;

namespace Forum.Platform.Primary;

/// <summary>
/// Endpoint secrets in Windows Credential Manager (generic credentials, per user, local persistence, never roaming).
/// Only the reference is stored anywhere else. Secret bytes are zeroed after use.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsCredentialVault : ISecretVault
{
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE: 5 × 512 bytes.</summary>
    public const int MaxSecretBytes = 5 * 512;

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    /// <param name="prefix">Target-name prefix, so each installation (and each test) has its own namespace.</param>
    public WindowsCredentialVault(string prefix = "Forum/primary/")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        Prefix = prefix;
    }

    public string Prefix { get; }

    public string? Read(string reference)
    {
        var target = Target(reference);
        if (!CredRead(target, CredTypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorNotFound ? null : throw new PrimaryEndpointException("VAULT_READ_FAILED", requestSent: false);
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero)
            {
                // An empty entry (for example written by another tool) holds no usable secret.
                return null;
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            try
            {
                return Encoding.Unicode.GetString(bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(handle);
        }
    }

    public void Write(string reference, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var target = Target(reference);
        var bytes = Encoding.Unicode.GetBytes(secret);
        if (bytes.Length > MaxSecretBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new PrimaryEndpointException("SECRET_TOO_LONG", requestSent: false);
        }

        var blob = Marshal.AllocHGlobal(bytes.Length);
        var targetName = Marshal.StringToHGlobalUni(target);
        var userName = Marshal.StringToHGlobalUni("forum");
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = targetName,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = userName,
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new PrimaryEndpointException("VAULT_WRITE_FAILED", requestSent: false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);

            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(targetName);
            Marshal.FreeHGlobal(userName);
        }
    }

    public bool Delete(string reference)
    {
        if (CredDelete(Target(reference), CredTypeGeneric, 0))
        {
            return true;
        }

        return Marshal.GetLastPInvokeError() == ErrorNotFound ? false : throw new PrimaryEndpointException("VAULT_DELETE_FAILED", requestSent: false);
    }

    private string Target(string reference)
    {
        if (string.IsNullOrEmpty(reference) || reference.Length > 128 || !reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-'))
        {
            throw new PrimaryProfileException("AUTH_INVALID");
        }

        return Prefix + reference;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(ref Credential credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
    private static partial void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }
}
