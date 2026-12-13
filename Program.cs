using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace LocalFurtherCtrl;

internal static class Program
{
    private const string ElevatedLaunch = "--elevated";
    internal static bool IsAdministrator { get; } = CheckAdministrator();

    private static bool CheckAdministrator()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // Resolve elevation before the home window starts discovery or accepts a connection.
        if (!IsAdministrator && !args.Contains("--normal", StringComparer.OrdinalIgnoreCase))
        {
            if (args.Contains(ElevatedLaunch))
                MessageBox.Show("未获得管理员权限，程序已退出。", "LocalFurtherCtrl");
            else if (!TryStartAsAdministrator(out var error) && error != null)
                MessageBox.Show(error, "LocalFurtherCtrl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // No tray, discovery, capture or listener until the update check admits this build.
        using (var gate = new StartupUpdate())
            if (gate.ShowDialog() != DialogResult.OK) return;
        Application.Run(new Home());
    }

    internal static bool TryStartAsAdministrator(out string? error)
    {
        error = null;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "请直接运行 LocalFurtherCtrl.exe。";
            return false;
        }
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", Arguments = ElevatedLaunch,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            });
            if (elevated != null) return true;
            error = "无法以管理员身份启动。";
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { /* User cancelled UAC. */ }
        catch (Exception e) { error = $"无法以管理员身份启动。{e.Message}"; }
        return false;
    }
}
