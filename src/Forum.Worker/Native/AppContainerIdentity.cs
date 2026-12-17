using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Forum.Worker.Native;

/// <summary>
/// A fresh AppContainer profile for one attempt. Its SID is the only principal granted to the attempt's workspace.
/// Capabilities are named explicitly; network capabilities are never requested. Disposal deletes the profile.
/// </summary>
internal sealed class AppContainerIdentity : IDisposable
{
    private IntPtr _sid;
    private readonly List<IntPtr> _capabilitySidBlocks = [];
    private bool _deleted;

    private AppContainerIdentity(string name, IntPtr sid, ImmutableArray<(string Name, SecurityIdentifier Sid, IntPtr Pointer)> capabilities, bool lessPrivileged)
    {
        Name = name;
        _sid = sid;
        Sid = new SecurityIdentifier(sid);
        Capabilities = capabilities;
        LessPrivileged = lessPrivileged;
    }

    public string Name { get; }

    public SecurityIdentifier Sid { get; }

    /// <summary>True for a less privileged AppContainer: ALL APPLICATION PACKAGES grants do not apply.</summary>
    public bool LessPrivileged { get; }

    public ImmutableArray<(string Name, SecurityIdentifier Sid, IntPtr Pointer)> Capabilities { get; }

    public IntPtr SidPointer => _sid != IntPtr.Zero ? _sid : throw new ObjectDisposedException(nameof(AppContainerIdentity));

    /// <summary>HRESULT of the profile deletion, once disposed.</summary>
    public int? DeleteResult { get; private set; }

    public static AppContainerIdentity Create(string attemptId, bool lessPrivileged, IEnumerable<string> capabilityNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentNullException.ThrowIfNull(capabilityNames);
        var name = "forum.attempt." + attemptId;
        if (name.Length > 64)
        {
            throw new ArgumentException("AppContainer names are limited to 64 characters.", nameof(attemptId));
        }

        var hr = Interop.CreateAppContainerProfile(name, name, "Forum attempt", IntPtr.Zero, 0, out var sid);
        if (hr != 0)
        {
            throw new InvalidOperationException("CreateAppContainerProfile failed: 0x" + hr.ToString("X8", CultureInfo.InvariantCulture));
        }

        var blocks = new List<IntPtr>();
        var capabilities = ImmutableArray.CreateBuilder<(string, SecurityIdentifier, IntPtr)>();
        try
        {
            foreach (var capability in capabilityNames.Distinct(StringComparer.Ordinal))
            {
                if (!Interop.DeriveCapabilitySidsFromName(capability, out var groups, out var groupCount, out var sids, out var count) || count == 0)
                {
                    throw new InvalidOperationException("DeriveCapabilitySidsFromName failed for " + capability + ": " + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture));
                }

                blocks.Add(groups);
                blocks.Add(sids);
                for (var i = 0; i < groupCount; i++)
                {
                    blocks.Add(Marshal.ReadIntPtr(groups, i * IntPtr.Size));
                }

                for (var i = 0; i < count; i++)
                {
                    var pointer = Marshal.ReadIntPtr(sids, i * IntPtr.Size);
                    blocks.Add(pointer);
                    if (i == 0)
                    {
                        capabilities.Add((capability, new SecurityIdentifier(pointer), pointer));
                    }
                }
            }
        }
        catch
        {
            foreach (var block in blocks)
            {
                Interop.LocalFree(block);
            }

            Interop.DeleteAppContainerProfile(name);
            Interop.FreeSid(sid);
            throw;
        }

        var identity = new AppContainerIdentity(name, sid, capabilities.ToImmutable(), lessPrivileged);
        identity._capabilitySidBlocks.AddRange(blocks);
        return identity;
    }

    public void Dispose() => Release(deleteProfile: true);

    /// <summary>
    /// Frees the in-process SIDs. Keeping the profile (for a quarantined workspace) keeps its name taken, so a reused
    /// attempt id fails to create a profile instead of re-deriving the SID the quarantined ACEs still grant.
    /// </summary>
    public void Release(bool deleteProfile)
    {
        if (_deleted)
        {
            return;
        }

        _deleted = true;
        if (deleteProfile)
        {
            DeleteResult = Interop.DeleteAppContainerProfile(Name);
        }

        foreach (var block in _capabilitySidBlocks)
        {
            Interop.LocalFree(block);
        }

        _capabilitySidBlocks.Clear();
        if (_sid != IntPtr.Zero)
        {
            Interop.FreeSid(_sid);
            _sid = IntPtr.Zero;
        }
    }
}
