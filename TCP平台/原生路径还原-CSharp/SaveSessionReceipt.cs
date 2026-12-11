using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

// One current receipt per live TCP host. The named mapping disappears when the host exits.
internal sealed class SaveSessionReceipt : IDisposable
{
    private const int Capacity = 8192;
    private readonly MemoryMappedFile memory;
    private readonly Mutex gate;
    private readonly string pathHash;
    private sealed record Receipt(string PathHash, string Revision, bool Success, DateTimeOffset Time, string Detail);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    private static int ReplacementAccessError(string path)
    {
        // ReplaceFileW requests GENERIC_READ | DELETE | SYNCHRONIZE on the existing target,
        // sharing read, write and delete. OPEN_EXISTING only tests that access and sharing.
        using var handle = CreateFileW(path, 0x80000000 | 0x10000 | 0x100000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    private static string Name(int pid) => @"Local\BeyondOfflineSaveReceipt-" + pid;
    private static string PathHash(string path) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));

    private SaveSessionReceipt(string path)
    {
        pathHash = PathHash(path);
        string name = Name(Environment.ProcessId);
        memory = MemoryMappedFile.CreateNew(name, Capacity);
        gate = new Mutex(false, name + "-lock");
    }

    internal static SaveSessionReceipt? ForHost(string path)
    {
        try { return new SaveSessionReceipt(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("本次会话无法发布保存回执：" + ex.Message); return null; }
    }

    private static bool Enter(Mutex mutex)
    {
        try { return mutex.WaitOne(TimeSpan.FromSeconds(1)); }
        catch (AbandonedMutexException) { return true; }
    }

    internal void Publish(byte[] revision, bool success, string detail)
    {
        try
        {
            var receipt = new Receipt(pathHash, Convert.ToHexString(revision), success, DateTimeOffset.UtcNow,
                detail[..Math.Min(detail.Length, 512)]);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(receipt);
            if (!Enter(gate)) return;
            try
            {
                using var view = memory.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Write);
                view.Write(0, 0);
                view.WriteArray(sizeof(int), json, 0, json.Length);
                view.Write(0, json.Length);
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("记录离线保存回执失败：" + ex.Message); }
    }

    internal static ValidationRow Check(string path, string revision, int? hostPid)
    {
        const string title = "关卡保存结果";
        ValidationRow Result(string status, string detail) => new("playtest", status, "6103", title, detail);
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            return Result("error", "当前 GIL 带有只读属性，离线平台无法用正常的文件替换操作提交保存。");
        int accessError = ReplacementAccessError(path);
        if (accessError == 32)
            return Result("error", "当前有句柄不共享替换 GIL 所需的访问权。此时离线平台无法原子替换存档，请关闭占用后重新校验。");
        if (accessError == 5)
            return Result("error", "Windows 拒绝此次按文件替换所需权限打开 GIL，离线平台当前无法原子替换此存档。");
        if (hostPid is int pid && pid > 0)
        {
            try
            {
                string name = Name(pid);
                using var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                using var mutex = Mutex.OpenExisting(name + "-lock");
                if (!Enter(mutex)) return Result("unavailable", "当前关卡保存中，请在本次提交结束后重新校验。");
                try
                {
                    using var view = map.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Read);
                    int length = view.ReadInt32(0);
                    if (length is > 0 and <= Capacity - sizeof(int))
                    {
                        var data = new byte[length];
                        view.ReadArray(sizeof(int), data, 0, length);
                        var receipt = JsonSerializer.Deserialize<Receipt>(data);
                        if (receipt?.PathHash == PathHash(path) &&
                            receipt.Revision.Equals(revision, StringComparison.OrdinalIgnoreCase))
                            return Result(receipt.Success ? "passed" : "error",
                                $"本次离线 TCP 会话对这一版 GIL 的最近落盘结果（{receipt.Time.ToLocalTime():HH:mm:ss}）：{receipt.Detail}");
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                WaitHandleCannotBeOpenedException or JsonException)
            { return Result("unavailable", "未能读取当前 TCP 会话的保存回执。" + ex.Message); }
        }
        string probe = accessError == 0 ? "已核实当前进程能够按原子替换所需权限打开目标文件。" :
            $"目标文件的替换权限检查返回 Windows 状态 {accessError}。";
        return Result("unavailable", probe + "当前版本尚无实际保存回执；提交修改后可核验该次落盘结果。");
    }

    public void Dispose() { gate.Dispose(); memory.Dispose(); }
}
