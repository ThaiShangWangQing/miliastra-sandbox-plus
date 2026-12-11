using System.Runtime.InteropServices;
using System.Text;

internal static class TrialLuaValidation
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("BeyondLuaSyntax.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "check_lua_source")]
    private static extern int Compile(byte[] source, nuint length,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] diagnostic, nuint capacity);

    internal static void Check(List<ValidationRow> rows, ulong id, string name, string key,
        byte[]? saved, string? externalPath)
    {
        string idText = id.ToString();
        void Row(string code, string status, string detail) =>
            rows.Add(new("playtest", status, code, "Lua 脚本编译", detail, idText, name));
        void CheckSource(string code, byte[] source, string origin)
        {
            if (source.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            {
                Row(code, "error", $"{origin}以 UTF-8 BOM 开头。原生 578453 在此条件下拒绝交给编译器。");
                return;
            }
            try
            {
                string chunk = "@" + key + ".lua";
                var diagnostic = new byte[4096];
                int result = Compile(source, (nuint)source.Length, chunk, diagnostic, (nuint)diagnostic.Length);
                int end = Array.IndexOf(diagnostic, (byte)0);
                string message = Encoding.UTF8.GetString(diagnostic, 0, end < 0 ? diagnostic.Length : end);
                Row(code, result switch { 0 => "passed", 3 => "error", _ => "unavailable" },
                    result == 0 ? $"{origin}通过 Lua 5.3.5 源码编译及字节码写出检查。编译范围为脚本自身。"
                                : $"{origin}，Lua 5.3.5 编译返回 {result}。{message}");
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                Row(code, "unavailable", "随包 Lua 编译器无法加载。" + ex.Message);
            }
        }
        if (saved != null) CheckSource("6111", saved, "已保存正文");
        try
        {
            if (externalPath != null && File.Exists(externalPath))
            {
                byte[] external = LevelEdits.ReadLuaSource(externalPath);
                if (saved == null || !external.AsSpan().SequenceEqual(saved))
                    CheckSource(saved == null ? "6111" : "LUA-EXTERNAL", external, "外部映射文件");
            }
            else if (saved == null)
                Row("6111", "unavailable", "该映射缺少已保存的脚本正文，也未能取得外部文件。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            Row(saved == null ? "6111" : "LUA-EXTERNAL", "unavailable", "读取外部脚本失败。" + ex.Message);
        }
    }
}
