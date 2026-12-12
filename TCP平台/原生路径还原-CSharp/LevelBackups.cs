using System.Globalization;
using System.Security.Cryptography;

// The caller holds the same cross-process mutex as a GIL commit. The timestamp
// in the name is the snapshot date; File.Replace may inherit a much older mtime.
internal sealed class LevelBackups(string file)
{
    internal static readonly TimeSpan Interval=TimeSpan.FromMinutes(3);
    private readonly string directory=Path.Combine(Path.GetDirectoryName(file)!,"TCP平台备份");
    private readonly string prefix=Path.GetFileName(file)+".";
    private bool hasBaseline;
    private readonly DateTimeOffset firstCheckDue=DateTimeOffset.UtcNow+Interval;
    private static readonly CultureInfo Culture=CultureInfo.InvariantCulture;

    private void CheckDirectory()
    {
        if((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("备份目录指向其他位置，无法维护。");
    }

    internal IEnumerable<(string Path,DateTimeOffset Saved)> Files()
    {
        if(!Directory.Exists(directory))yield break;
        CheckDirectory();
        foreach(var path in Directory.EnumerateFiles(directory)){
            var name=Path.GetFileName(path);
            if(!name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            var parts=name[prefix.Length..].Split('.');
            if(parts.Length!=3 || parts[2]!="bak" || !Guid.TryParseExact(parts[1],"N",out _))continue;
            if(!DateTimeOffset.TryParseExact(parts[0],"yyyyMMdd'T'HHmmssfff'Z'",Culture,DateTimeStyles.AssumeUniversal,out var saved)
                && !DateTimeOffset.TryParseExact(parts[0],"yyyyMMdd-HHmmss",Culture,DateTimeStyles.AssumeLocal,out saved))continue;
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)yield return(path,saved);
        }
    }

    private string Name(DateTimeOffset now)=>Path.Combine(directory,prefix+
        now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'",Culture)+"."+Guid.NewGuid().ToString("N")+".bak");

    internal void ReplaceLevel(string temporary,DateTimeOffset now)
    {
        string? baseline=null;
        if(!hasBaseline){
            Directory.CreateDirectory(directory);
            if(!Files().Any())baseline=Name(now);
        }
        File.Replace(temporary,file,baseline);
        hasBaseline=true;
    }

    internal TimeSpan Checkpoint(DateTimeOffset now)
    {
        string? latest=null;var newest=DateTimeOffset.MinValue;
        var cutoff=now.ToLocalTime().AddMonths(-1);
        foreach(var (path,saved) in Files()){
            if(saved<cutoff){
                try{File.Delete(path);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Console.Error.WriteLine($"清理备份失败 {path} {ex.Message}");}
            }else if(saved>newest){latest=path;newest=saved;}
        }
        hasBaseline=latest!=null;
        var due=latest==null?firstCheckDue:newest+Interval;
        if(due>now)return due-now>Interval?Interval:due-now;
        using var current=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(latest!=null){
            using var previous=File.OpenRead(latest);
            if(current.Length==previous.Length && SHA256.HashData(current).AsSpan().SequenceEqual(SHA256.HashData(previous)))return Interval;
        }else{
            Directory.CreateDirectory(directory);
            CheckDirectory();
        }
        current.Position=0;
        var target=Name(now);var temp=target+".tmp";
        try{
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                current.CopyTo(output);output.Flush(true);
            }
            File.Move(temp,target);
            hasBaseline=true;
        }finally{if(File.Exists(temp))File.Delete(temp);}
        return Interval;
    }
}
