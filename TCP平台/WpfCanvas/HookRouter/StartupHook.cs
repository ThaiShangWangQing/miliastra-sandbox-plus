using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

// The launcher passes this hook only in its process tree. Never install globally.
// The editor bootstraps a second instance. Keep the hook in its environment until
// the WPF Application exists, otherwise only the short-lived launcher receives it.
public static class StartupHook
{
    public static void Initialize()
    {
        string expected = Environment.GetEnvironmentVariable("BEYOND_PLUS_EDITOR") ?? "";
        if (expected.Length == 0) return;
        try
        {
            using var current = Process.GetCurrentProcess();
            string? file = current.MainModule?.FileName;
            if (!string.Equals(Path.GetFileName(file), "BeyondEditor.exe", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(file, expected, StringComparison.OrdinalIgnoreCase)) return;
            string[] args = Environment.GetCommandLineArgs();
            string? Arg(string key)
            {
                int i = Array.FindIndex(args, arg => string.Equals(arg, key, StringComparison.OrdinalIgnoreCase));
                return i >= 0 && i + 1 < args.Length ? args[i+1] : null;
            }
            if (!int.TryParse(Arg("-sourcepid"), out int source) || source <= 0 ||
                !string.Equals(Arg("-sourceapp"),"genshin",StringComparison.OrdinalIgnoreCase)) return;
            using var owner = Process.GetProcessById(source);
            if (!string.Equals(owner.MainModule?.FileName, Environment.GetEnvironmentVariable("BEYOND_PLUS_SOURCE"),
                    StringComparison.OrdinalIgnoreCase) || owner.StartTime > current.StartTime) return;
            var path = Path.Combine(Path.GetDirectoryName(file)!, "BeyondEditor.dll");
            using var input = File.OpenRead(path);
            using var md5 = MD5.Create();
            string fingerprint = BitConverter.ToString(md5.ComputeHash(input)).Replace("-", "");
            if (!string.Equals(fingerprint, Environment.GetEnvironmentVariable("BEYOND_PLUS_MD5"),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("千星沙箱已更新，跳过本版扩展。");
            var dir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
            var module = Assembly.LoadFrom(Path.Combine(dir, "MiliastraGameCanvas73.dll"));
            var entry = module.GetType("StartupHook",true)!.GetMethod("Initialize",BindingFlags.Static|BindingFlags.Public)!;
            Environment.SetEnvironmentVariable("BEYOND_PLUS_MODE","game");
            entry.Invoke(null,null);
        }
        catch (Exception ex)
        {
            // Always allow the original editor to continue on an incompatible update.
            try {
                string? logs = Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LOGS");
                if (!string.IsNullOrWhiteSpace(logs))
                    File.AppendAllText(Path.Combine(logs!,"online-startup.log"), DateTime.UtcNow.ToString("O")+" "+ex.GetBaseException().Message+Environment.NewLine);
            } catch { }
        }
    }
}
