using Forum.Core.Primary;

namespace Forum.Platform.Primary;

/// <summary>Creates the adapter for a frozen profile, reading its optional secret from the vault.</summary>
public static class PrimaryClients
{
    /// <summary>
    /// The adapter for <paramref name="profile"/>. A profile with auth needs its secret in <paramref name="vault"/>;
    /// otherwise SECRET_MISSING is thrown before any request.
    /// </summary>
    public static PrimaryChatClient Create(FrozenProfile profile, ISecretVault? vault, IPrimaryTelemetry? telemetry = null, CapabilityReport? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string? secret = null;
        if (profile.Profile.Auth is { } auth)
        {
            secret = vault?.Read(auth.SecretReference) ?? throw new PrimaryEndpointException(PrimaryErrorCodes.SecretMissing, requestSent: false);
        }

        var streamUsage = !profile.Profile.DisabledCapabilities.Contains(PrimaryCapability.StreamUsage)
            && capabilities?.State(PrimaryCapability.StreamUsage) != CapabilityState.ObservedFailing;
        return Create(profile, secret, telemetry, streamUsage);
    }

    internal static PrimaryChatClient Create(FrozenProfile profile, string? secret, IPrimaryTelemetry? telemetry, bool streamUsage) =>
        profile.Profile.Transport switch
        {
            PrimaryTransport.OpenAiCompatible => new OpenAiCompatibleChatClient(profile, secret, telemetry, streamUsage),
            PrimaryTransport.OllamaNative => new OllamaChatClient(profile, secret, telemetry),
            _ => throw new PrimaryProfileException("TRANSPORT_INVALID"),
        };
}
