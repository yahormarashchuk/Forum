using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Forum.Worker.Native;

/// <summary>Security facts read from the actual primary token of a launched (still suspended) process.</summary>
internal sealed record TokenFacts(
    string UserSid,
    bool IsAppContainer,
    bool? IsLessPrivilegedAppContainer,
    string? AppContainerSid,
    ImmutableArray<string> Capabilities,
    string IntegrityLevel)
{
    public const string LowIntegrity = "S-1-16-4096";

    public static TokenFacts Read(IntPtr process)
    {
        if (IntPtr.Size != 8)
        {
            // The TOKEN_SECURITY_ATTRIBUTE_V1 offsets below are the 64-bit layout; a 32-bit Worker cannot verify LPAC.
            throw new InvalidOperationException("TokenFacts requires a 64-bit process.");
        }

        if (!Interop.OpenProcessToken(process, Interop.TokenQuery, out var token))
        {
            throw AttemptJob.Failure("OpenProcessToken");
        }

        try
        {
            var user = WithBuffer(token, Interop.TokenUser, b => new SecurityIdentifier(Marshal.ReadIntPtr(b)).Value);
            var isAppContainer = WithBuffer(token, Interop.TokenIsAppContainer, b => Marshal.ReadInt32(b) != 0);
            // TokenIsLessPrivilegedAppContainer is not available on every build; the kernel also records LPAC as the
            // token security attribute WIN://NOALLAPPPKG, which is read when the class query is unsupported.
            bool? lpac = TryWithBuffer(token, Interop.TokenIsLessPrivilegedAppContainer, b => Marshal.ReadInt32(b) != 0, out var value)
                ? value
                : TryWithBuffer(token, Interop.TokenSecurityAttributes, NoAllApplicationPackages, out var attribute) ? attribute : null;
            var container = WithBuffer(token, Interop.TokenAppContainerSid, b =>
            {
                var sid = Marshal.ReadIntPtr(b);
                return sid == IntPtr.Zero ? null : new SecurityIdentifier(sid).Value;
            });
            var capabilities = WithBuffer(token, Interop.TokenCapabilities, b =>
            {
                var count = Marshal.ReadInt32(b);
                var offset = IntPtr.Size; // TOKEN_GROUPS: DWORD count, aligned SID_AND_ATTRIBUTES[]
                var stride = Marshal.SizeOf<Interop.SidAndAttributes>();
                var builder = ImmutableArray.CreateBuilder<string>(count);
                for (var i = 0; i < count; i++)
                {
                    builder.Add(new SecurityIdentifier(Marshal.ReadIntPtr(b, offset + (i * stride))).Value);
                }

                builder.Sort(StringComparer.Ordinal);
                return builder.ToImmutable();
            });
            var integrity = WithBuffer(token, Interop.TokenIntegrityLevel, b => new SecurityIdentifier(Marshal.ReadIntPtr(b)).Value);
            return new TokenFacts(user, isAppContainer, lpac, container, capabilities, integrity);
        }
        finally
        {
            Interop.CloseHandle(token);
        }
    }

    /// <summary>
    /// Admission check before the process is resumed. Any mismatch means the confinement did not take effect;
    /// the caller must terminate the suspended process rather than run it with a broader token.
    /// </summary>
    public IReadOnlyList<string> Violations(string expectedContainerSid, bool expectLessPrivileged, IEnumerable<string> expectedCapabilities)
    {
        ArgumentNullException.ThrowIfNull(expectedCapabilities);
        var violations = new List<string>();
        if (!IsAppContainer)
        {
            violations.Add("TOKEN_NOT_APPCONTAINER");
        }

        if (!string.Equals(AppContainerSid, expectedContainerSid, StringComparison.Ordinal))
        {
            violations.Add("TOKEN_APPCONTAINER_SID_MISMATCH");
        }

        if (expectLessPrivileged && IsLessPrivilegedAppContainer != true)
        {
            violations.Add(IsLessPrivilegedAppContainer is null ? "TOKEN_LPAC_UNVERIFIED" : "TOKEN_NOT_LPAC");
        }

        var expected = expectedCapabilities.Order(StringComparer.Ordinal).ToImmutableArray();
        if (!Capabilities.SequenceEqual(expected, StringComparer.Ordinal))
        {
            violations.Add("TOKEN_CAPABILITY_MISMATCH");
        }

        if (!string.Equals(IntegrityLevel, LowIntegrity, StringComparison.Ordinal))
        {
            violations.Add("TOKEN_INTEGRITY_NOT_LOW");
        }

        return violations;
    }

    // TOKEN_SECURITY_ATTRIBUTES_INFORMATION { WORD Version; WORD Reserved; DWORD Count; TOKEN_SECURITY_ATTRIBUTE_V1* Attributes }
    // TOKEN_SECURITY_ATTRIBUTE_V1 { UNICODE_STRING Name; WORD ValueType; WORD Reserved; DWORD Flags; DWORD ValueCount; void* Values }
    // UNICODE_STRING { USHORT Length; USHORT MaximumLength; PWSTR Buffer } (Length in bytes, not terminated).
    private static bool NoAllApplicationPackages(IntPtr information)
    {
        var count = Marshal.ReadInt32(information, 4);
        var attributes = Marshal.ReadIntPtr(information, 8);
        var nameSize = 2 * IntPtr.Size;
        var stride = nameSize + 16 + IntPtr.Size;
        for (var i = 0; i < count && attributes != IntPtr.Zero; i++)
        {
            var entry = attributes + (i * stride);
            var length = (ushort)Marshal.ReadInt16(entry);
            var buffer = Marshal.ReadIntPtr(entry, IntPtr.Size);
            if (buffer == IntPtr.Zero || Marshal.PtrToStringUni(buffer, length / 2) != "WIN://NOALLAPPPKG")
            {
                continue;
            }

            var valueType = Marshal.ReadInt16(entry, nameSize);
            var valueCount = Marshal.ReadInt32(entry, nameSize + 8);
            var values = Marshal.ReadIntPtr(entry, nameSize + 16);
            const short Int64Type = 1;
            const short UInt64Type = 2;
            return valueCount > 0 && valueType is Int64Type or UInt64Type && values != IntPtr.Zero && Marshal.ReadInt64(values) != 0;
        }

        return false;
    }

    private static T WithBuffer<T>(IntPtr token, int infoClass, Func<IntPtr, T> read) =>
        TryWithBuffer(token, infoClass, read, out var value)
            ? value
            : throw new InvalidOperationException("GetTokenInformation(" + infoClass.ToString(CultureInfo.InvariantCulture) + ") failed: " + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture));

    private static bool TryWithBuffer<T>(IntPtr token, int infoClass, Func<IntPtr, T> read, out T value)
    {
        value = default!;
        Interop.GetTokenInformation(token, infoClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0)
        {
            needed = 4;
        }

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!Interop.GetTokenInformation(token, infoClass, buffer, needed, out _))
            {
                return false;
            }

            value = read(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
