using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

// 由 DOTNET_STARTUP_HOOKS 加载的路由钩子：只对游戏拉起的 BeyondEditor.exe 生效，
// 再把真正的画布扩展 OfflineCanvas.dll 载入同一进程。其他 .NET 进程只会执行一次进程名判断。
public static class StartupHook
{
    public static void Initialize()
    {
        try
        {
            string? exe = null;
            try { exe = Process.GetCurrentProcess().MainModule?.FileName; } catch { }
            if (string.IsNullOrEmpty(exe) ||
                !string.Equals(Path.GetFileName(exe), "BeyondEditor.exe", StringComparison.OrdinalIgnoreCase))
                return;

            string[] args = Environment.GetCommandLineArgs();
            if (!args.Any(a => string.Equals(a, "-sourcepid", StringComparison.OrdinalIgnoreCase)))
                return;

            string dir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location) ?? string.Empty;
            string hook = Path.Combine(dir, "OfflineCanvas.dll");
            if (!File.Exists(hook)) return;

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LOGS")))
            {
                string logs = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BeyondEditorMCP", "logs");
                Environment.SetEnvironmentVariable("BEYOND_OFFLINE_LOGS", logs);
            }

            Assembly assembly = Assembly.LoadFrom(hook);
            Type? type = assembly.GetType("StartupHook", false);
            type?.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            TryLog(ex);
        }
    }

    private static void TryLog(Exception ex)
    {
        try
        {
            string logs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BeyondEditorMCP", "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "router-error.log"),
                DateTime.Now.ToString("s") + " " + ex + Environment.NewLine);
        }
        catch { }
    }
}
