namespace Forum.Platform;

/// <summary>Anchor for the Platform assembly until host IO services are added.</summary>
public static class PlatformAssembly
{
    /// <summary>The Core product name, demonstrating the permitted Platform to Core reference.</summary>
    public static string ProductName => Forum.Core.ForumVersion.ProductName;
}
