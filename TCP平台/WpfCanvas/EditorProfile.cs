using System.IO;
using System.Text.Json;
internal static class EditorProfile
{
    // The portable updater invokes the same versioned assembly as the startup hook.
    public static int Main(string[] args)=>args is ["--check-editor",var dll,var profile]
        ?EditorCompatibility.Check(dll,profile,requireCoordinateExtent:true):2;
    private static readonly Dictionary<string,string> Values=JsonSerializer.Deserialize<Dictionary<string,string>>(
        File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(typeof(EditorProfile).Assembly.Location)!,"editor-profile.json")))!;
    internal static string Get(string key)=>Values[key];
    internal static object? Graph(object? canvas)
    {
        if(canvas==null)return null;
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
        return canvas.GetType().GetField(Get("graphField"),flags)?.GetValue(canvas)
            ??canvas.GetType().GetField(Get("compoundGraphField"),flags)?.GetValue(canvas);
    }
}
