using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

internal sealed record NoteRun(string Text,bool Bold=false,bool Italic=false,string? Color=null,
    double? Size=null,string? Href=null,string? Label=null,string? ImageData=null,
    double? ImageWidth=null,double? ImageHeight=null,bool Underline=false,bool Strike=false,
    string? Highlight=null,string? Family=null,string? Align=null,string? VideoPath=null)
{
    internal static string Normalize(string text)=>text.Replace("\r\n","\n").Replace('\r','\n');
    internal static string NativeText(List<NoteRun> runs)
    {
        var text=System.Text.RegularExpressions.Regex.Replace(string.Concat(runs.Select(r=>r.Text)),
            @"https?://[^\s<>""“”]+","链接",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return text.Trim().Length==0 && runs.Any(r=>r.ImageData!=null||r.Href!=null||r.VideoPath!=null)?"注释":text;
    }
    internal static bool Web(string? address,out Uri? uri)=>Uri.TryCreate(address,UriKind.Absolute,out uri) && uri.Scheme is "https" or "http" && uri.Host.Length!=0;
    internal Inline Inline(FrameworkElement container,bool editing=false)
    {
        if(VideoPath!=null){
            try{
                var player=NoteVideo.Create(VideoPath,container,ImageWidth,ImageHeight);
                var inline=new InlineUIContainer(player){Tag=this};
                player.Tag=this;
                if(player is NoteImage.ImageFrame frame)frame.SetNoteRun(this);
                player.SetValue(NoteImage.OwnerProperty,inline);
                return inline;
            }
            catch(Exception ex) when(!editing){
                return new Run("〔视频不可读〕"){ToolTip=ex.Message};
            }
        }
        if(ImageData!=null){
            try{
                var picture=NoteImage.Create(ImageData,container,ImageWidth,ImageHeight);
                var inline=new InlineUIContainer(picture){Tag=this};
                picture.Tag=this;
                if(picture is NoteImage.ImageFrame frame)frame.SetNoteRun(this);
                picture.SetValue(NoteImage.OwnerProperty,inline);
                return inline;
            }
            catch(Exception ex) when(!editing && ex is FormatException or IOException or NotSupportedException or ArgumentException){
                return new Run("〔图片不可读〕"){ToolTip=ex.Message};
            }
        }
        // Leave normal weight/style unset so the value can be inherited from an enclosing
        // editor element. Setting Normal explicitly made the inline editor drop italic.
        var content=Label??Text;
        var run=new Run(content);
        if(Bold)run.FontWeight=FontWeights.Bold;
        if(Italic)run.FontStyle=FontStyles.Italic;
        if(Size is >=1 and <=35791)run.FontSize=Size.Value;
        if(Color is {} color && IsColor(color))run.Foreground=Brush(color);
        if(Highlight is {} highlight && IsColor(highlight))run.Background=Brush(highlight);
        if(Family is {Length:>0} family)
            try{run.FontFamily=new FontFamily(family);}catch(ArgumentException){}
        var decorations=new TextDecorationCollection();
        if(Underline)decorations.Add(TextDecorations.Underline[0]);
        if(Strike)decorations.Add(TextDecorations.Strikethrough[0]);
        if(decorations.Count>0)run.TextDecorations=decorations;
        if(Web(Href,out var uri))
        {
            var link=new Hyperlink(run){NavigateUri=uri,Tag=this,ToolTip=Href};
            if(!editing)link.Click+=(_,_)=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri!.AbsoluteUri){UseShellExecute=true});
            return link;
        }
        return run;
    }
    private static bool IsColor(string value)=>System.Text.RegularExpressions.Regex.IsMatch(value,"^#[0-9a-fA-F]{6}$");
    private static SolidColorBrush Brush(string value)=>new((Color)ColorConverter.ConvertFromString(value));
}

internal static class NoteStyles
{
    private static string? onlineFile;
    private static string FileName
    {
        get
        {
            if(OnlineSession.Enabled)return OnlineSession.Styles();
            var level=OnlineSession.OfflineFile;
            if(!string.IsNullOrEmpty(level))return level+".comments.json";
            // Online the level is streamed from the game and has no local .gil file. Comment keys
            // already carry the level's graph guid, so one store per account is unambiguous.
            if(onlineFile==null)
            {
                var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BeyondEditorMCP","comments");
                Directory.CreateDirectory(directory);
                onlineFile=Path.Combine(directory,"online-"+Account()+".comments.json");
                EditorEvents.Log("comment","Store",onlineFile);
            }
            return onlineFile;
        }
    }
    private static string Account()
    {
        var args=Environment.GetCommandLineArgs();
        for(int i=0;i+1<args.Length;i++)
            if(string.Equals(args[i],"-uid",StringComparison.OrdinalIgnoreCase) && args[i+1].Length>0 &&
               args[i+1].All(char.IsDigit))
                return args[i+1];
        return "0";
    }
    private static (string Path,long Stamp,long Size) cachedKey;
    // The active views keep their own runs. Large embedded images and all the
    // old versions in the sidecar should not be pinned by the global cache.
    private static readonly WeakReference<Dictionary<string,List<NoteRun>>> cached=new(null!);
    private static Dictionary<string,List<NoteRun>> Load(bool refresh=false)
    {
        var info=new FileInfo(FileName);
        var key=(info.FullName,info.Exists?info.LastWriteTimeUtc.Ticks:0,info.Exists?info.Length:0);
        if(!refresh && key==cachedKey && cached.TryGetTarget(out var items))return items;
        if(info.Exists)
        {
            using var stream = new FileStream(info.FullName,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete);
            items=JsonSerializer.Deserialize<Dictionary<string,List<NoteRun>>>(stream)??[];
        }
        else items=[];
        // Never expose a partially modified dictionary if a write fails.
        if(!refresh){cached.SetTarget(items);cachedKey=key;}
        return items;
    }
    private static bool Matches(List<NoteRun>? runs,string text)=>runs!=null &&
        (NoteRun.NativeText(runs)==text ||
         runs.All(r=>r.ImageData==null && r.Href==null && r.VideoPath==null) && string.Concat(runs.Select(r=>r.Text))==text);
    internal static List<NoteRun>? Read(string key,string text)
    {
        try
        {
            var data=Load();
            if(data.TryGetValue(key,out var runs) && Matches(runs,text))return runs;
            // Native undo/redo changes the plain text, so the newest runs may not match.
            // Every save also keeps a text-keyed version, which lets the old rich text be
            // restored when undo returns to that text.
            if(data.TryGetValue(VersionKey(key,text),out var version) && Matches(version,text))return version;
            return null;
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException)
        { EditorEvents.Log("comment","StyleReadFailed",ex.Message);return null; }
    }
    private static string VersionKey(string key,string text)=>
        key+"/v/"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..10];
    internal static void SaveVersion(string key,string text,List<NoteRun> runs)
    {
        if(runs.Count==0 || !HasStyle(runs))return;
        try { Update(data=>data[VersionKey(key,text)]=runs); }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException)
        { EditorEvents.Log("comment","VersionSaveFailed",ex.Message); }
    }
    private static bool HasStyle(List<NoteRun> runs)=>runs.Any(r=>r.Bold||r.Italic||r.Color!=null||r.Size!=null||
        r.ImageData!=null||r.Href!=null||r.Underline||r.Strike||r.Highlight!=null||r.Family!=null||r.Align!=null||r.VideoPath!=null);
    private static void Update(Action<Dictionary<string,List<NoteRun>>> edit)
    {
        var path=FileName;
        using var mutex=new Mutex(false,"Local\\OfflineNoteStyles-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))));
        try { if(!mutex.WaitOne(TimeSpan.FromSeconds(3)))throw new IOException("注释样式文件正在写入"); }
        catch(AbandonedMutexException) { }
        try
        {
            var data=Load(true);edit(data);
            if(data.Count==0 && !File.Exists(path))return;
            // A streamed level may not have a local GIL or a style directory yet.
            // Resolve the path on read and create its directory only for a write.
            if (OnlineSession.Enabled) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    JsonSerializer.Serialize(file,data);
                File.Move(temp,path,true);
                cachedKey=default;
                cached.SetTarget(null!);
            }
            finally { if(File.Exists(temp))File.Delete(temp); }
        }
        finally {mutex.ReleaseMutex();}
    }
    internal static void Save(string key,List<NoteRun> runs)=>Update(data=>{
        var text=NoteRun.NativeText(runs);
        if(HasStyle(runs))
        {
            if(data.TryGetValue(key,out var previous) && !previous.SequenceEqual(runs) && HasStyle(previous))
                data[VersionKey(key,NoteRun.NativeText(previous))]=previous;
            data[key]=runs;
            data[VersionKey(key,text)]=runs;
        }
        else
        {
            data.Remove(key);
            // Undo to plain text must not reload the formatting just removed.
            data.Remove(VersionKey(key,text));
        }
    });

    internal static void SetComment(string key, List<NoteRun>? runs, (double Width, double Height)? frame) =>
        Update(data =>
        {
            if (data.Remove(key, out var old) && HasStyle(old))
                data[VersionKey(key, NoteRun.NativeText(old))] = old;
            if (runs != null)
            {
                var version = VersionKey(key, NoteRun.NativeText(runs));
                if (HasStyle(runs)) data[key] = data[version] = runs;
                else data.Remove(version);
            }
            if (frame is {} size) data[key+"/frame"] = [new NoteRun("", ImageWidth:size.Width, ImageHeight:size.Height)];
            else data.Remove(key+"/frame");
        });
    // Frame width/height live beside the rich text under a "/frame" key so the JSON shape
    // stays a dictionary of note runs and copy/move logic can treat it like any other key.
    internal static (double Width,double Height)? ReadFrame(string key)
    {
        try
        {
            if(Load().TryGetValue(key+"/frame",out var runs) && runs is {Count:>0})
            {
                var width=runs[0].ImageWidth;var height=runs[0].ImageHeight;
                if(width is >0 && height is >0)return (width.Value,height.Value);
            }
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException)
        { EditorEvents.Log("comment","FrameReadFailed",ex.Message); }
        return null;
    }
    internal static void SaveFrame(string key,double width,double height)=>Update(data=>{
        data[key+"/frame"]=[new NoteRun("",ImageWidth:width,ImageHeight:height)];
    });
    internal static void Move(string old,string next,List<NoteRun> runs)=>Update(data=>{
        if(old==next)return;
        if(data.TryGetValue(old,out var previous) && previous.SequenceEqual(runs)){data.Remove(old);data[next]=runs;}
        foreach(var (key,value) in data.Where(x=>x.Key.StartsWith(old+"/v/",StringComparison.Ordinal)).ToArray())
        {
            data.Remove(key);
            data[next+key[old.Length..]]=value;
        }
    });
    internal static void MoveFrame(string old,string next)=>Update(data=>{
        if(old==next)return;
        if(data.Remove(old+"/frame",out var frame)) data[next+"/frame"]=frame;
    });
    internal static void CopyGraph(object graph,string newId)
    {
        if(!File.Exists(FileName))return;
        var tag=graph.GetType().GetProperty("resourceItemTextGuid")?.GetValue(graph)?.ToString()??"";
        var end=System.Text.RegularExpressions.Regex.Match(tag,@"[0-9]+$");
        if(!end.Success||!uint.TryParse(newId,out _))throw new InvalidDataException("无法解析副本图键");
        var kind=graph.GetType().GetProperty("resourceItemTextType")?.GetValue(graph)+"/";
        var prefix=kind+tag+"/";var target=kind+tag[..end.Index]+newId+"/";
        Update(data=>{foreach(var (key,runs) in data.Where(x=>x.Key.StartsWith(prefix,StringComparison.Ordinal)).ToArray())
            data[target+key[prefix.Length..]]=runs;});
    }
}
