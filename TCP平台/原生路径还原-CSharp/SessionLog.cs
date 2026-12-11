using System.Text;

internal static class SessionLog
{
    private sealed class Tee(TextWriter console,TextWriter log):TextWriter
    {
        public override Encoding Encoding=>console.Encoding;
        public override void Write(char value){log.Write(value);console.Write(value);}
        public override void WriteLine(string? value){log.WriteLine(value);console.WriteLine(value);}
        public override void Flush(){log.Flush();console.Flush();}
    }
    internal static void Start()
    {
        var dir=Environment.GetEnvironmentVariable("BEYOND_SESSION_LOGS");
        if(string.IsNullOrEmpty(dir))return;
        Directory.CreateDirectory(dir);
        var stem=Path.Combine(dir,$"NativeSession-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        TextWriter Output(TextWriter console,string suffix)=>TextWriter.Synchronized(new Tee(console,
            new StreamWriter(new FileStream(stem+suffix,FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite)){AutoFlush=true}));
        Console.SetOut(Output(Console.Out,".out.log"));
        Console.SetError(Output(Console.Error,".err.log"));
    }
}
