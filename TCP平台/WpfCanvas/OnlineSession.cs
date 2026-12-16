using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

// 1022.f1 is replaced on every load, even when re-opening the same level.
// Never attach the offline writer to a GIL being edited by the game.
internal static class OnlineSession
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("BEYOND_PLUS_MODE") == "game";
    internal static string? OfflineFile => Enabled ? null : Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL");
    internal sealed record Current(string Token, uint Uid, uint Level, string? FileName);
    private sealed class Identity { internal readonly string Id=Guid.NewGuid().ToString("N"); }
    private static readonly ConditionalWeakTable<object,Identity> Sessions = new();
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private static bool reported;
    internal static Current? Read()
    {
        if (!Enabled || Application.Current?.Dispatcher.CheckAccess()!=true) return null;
        try
        {
            var editor = Assembly.Load("BeyondEditor");
            var codec = editor.GetType(EditorProfile.Get("graphCodec"),true)!;
            var manager = codec.GetMethod(EditorProfile.Get("onlineInstance"),Any)!.Invoke(null,null);
            if (manager == null) return null;
            var envelope = codec.GetField(EditorProfile.Get("onlineEnvelope"),Any)!.GetValue(manager);
            if (envelope == null) return null;
            object? Call(string key,object arg)
            {
                var parts=EditorProfile.Get(key).Split('/');
                var d=(Delegate)editor.GetType(parts[0],true)!.GetField(parts[1],Any)!.GetValue(null)!;
                return d.DynamicInvoke(arg);
            }
            var context=Call("onlineContext",envelope);
            if(context==null)return null;
            uint id=Convert.ToUInt32(Call("onlineLevel",context));
            uint uid=Convert.ToUInt32(Call("onlineUid",context));
            if(uid==0 || id==0)return null;
            string token=Sessions.GetOrCreateValue(context).Id;
            var local=Environment.GetEnvironmentVariable("BEYOND_PLUS_LOCALLOW") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"AppData","LocalLow","miHoYo","原神","BeyondLocal");
            string number=id.ToString(CultureInfo.InvariantCulture);
            string folder=Path.Combine(local,uid.ToString(CultureInfo.InvariantCulture),"Beyond_Local_Save_Level",number);
            string file=Path.Combine(folder,number+".gil");
            // Match the path received from the game as well as both IDs. Never search for
            // an approximate filename or pick the latest save of another account.
            var lua=Call("onlineLua",context) as string;
            bool match=!string.IsNullOrEmpty(lua) && Path.IsPathFullyQualified(lua)
                && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(lua)),
                    Path.GetFullPath(Path.Combine(folder,"external_lua_file")),StringComparison.OrdinalIgnoreCase);
            return new(token,uid,id,match && File.Exists(file)?file:null);
        }
        catch(Exception ex)
        {
            if(!reported){reported=true;EditorEvents.Log("online","ContextUnavailable",ex.GetBaseException().Message);}
            return null;
        }
    }
    internal static string? LevelPath => Enabled ? Read()?.FileName : OfflineFile;
    internal static string Styles()
    {
        var current=Read() ?? throw new IOException("游戏尚未提供当前账号和关卡信息。");
        if(current.FileName is string file)return file+".comments.json";
        var root=Environment.GetEnvironmentVariable("BEYOND_OFFLINE_ROOT") ?? throw new IOException("未提供项目目录。");
        var dir=Path.Combine(root,"数据","在线注释",current.Uid.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir,current.Level.ToString(CultureInfo.InvariantCulture)+".comments.json");
    }
}
