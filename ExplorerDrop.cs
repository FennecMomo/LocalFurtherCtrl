using System.Runtime.InteropServices;

namespace LocalFurtherCtrl;

internal static class ExplorerDrop
{
    [DllImport("LfcShell", EntryPoint = "ExplorerPaths")]
    [return: MarshalAs(UnmanagedType.BStr)]
    private static extern string? Paths(int x, int y, bool selection);

    [DllImport("LfcShell")]
    private static extern bool ExplorerPoint(int x, int y);

    public static bool IsExplorer(Point point)
    {
        try { return ExplorerPoint(point.X, point.Y); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public static Point OnPrimary(int x, int y)
    {
        var size = DesktopSource.Primary;
        static int Pixel(int n, int length) => (int)((Math.Clamp(n, 0, 65535) * (long)(length - 1) + 32767) / 65535);
        return new(Pixel(x, size.Width), Pixel(y, size.Height));
    }

    // Explorer is a separate COM server. Keep shell calls off the video, input
    // and WinForms threads. Look up a path only in response to a drop gesture.
    private static Task<string?> Query(Point point, bool selection)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.TrySetResult(Paths(point.X, point.Y, selection)); }
            catch (Exception) { done.TrySetResult(null); }
        }) { IsBackground = true, Name = "Explorer drop" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    public static async Task<string?> Folder(Point point)
    {
        try { return await Query(point, false).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }

    public static async Task<string[]> Selection(Point point)
    {
        try
        {
            var value = await Query(point, true).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return value?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
        }
        catch (TimeoutException) { return []; }
    }
}
