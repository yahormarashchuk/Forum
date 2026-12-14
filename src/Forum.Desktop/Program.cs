namespace Forum.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        // F08 replaces this placeholder with the Avalonia application host.
        _ = Forum.Core.ForumVersion.ProductName;
        return 0;
    }
}
