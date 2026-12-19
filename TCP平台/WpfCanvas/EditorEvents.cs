using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;

internal static class EditorEvents
{
    private static readonly Channel<string> Lines=Channel.CreateUnbounded<string>(new(){SingleReader=true});
    private static readonly HashSet<RoutedEvent> Registered=[];
    private sealed class LastEvent { public RoutedEvent? Event; }
    private static readonly ConditionalWeakTable<RoutedEventArgs,LastEvent> Seen=new();
    internal static void Log(string category,string name,string? source=null)
        => Lines.Writer.TryWrite(JsonSerializer.Serialize(new {utc=DateTime.UtcNow,category,name,source}));

    internal static async Task Start()
    {
        while(Application.Current==null) await Task.Delay(100);
        var app=Application.Current;
        if (OnlineSession.Enabled) {
            // The bootstrap has handed off to the WPF worker. Its helpers should not inherit our router.
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS",Environment.GetEnvironmentVariable("BEYOND_PLUS_PREVIOUS_HOOKS"));
            Log("application","Online",EditorProfile.Get("testedVersion"));
        }
        if (OnlineSession.Enabled || !string.IsNullOrEmpty(OnlineSession.OfflineFile))
            await app.Dispatcher.InvokeAsync(ContentValidation.Install);
        var directory=Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LOGS");
        if(string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        string stem=Path.Combine(directory,$"WPF-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        var writer=Task.Run(async ()=>{
            using var file=new StreamWriter(new FileStream(stem+".events.jsonl",FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite));
            while(await Lines.Reader.WaitToReadAsync())
            {
                while(Lines.Reader.TryRead(out var line)) await file.WriteLineAsync(line);
                await file.FlushAsync();
            }
        });
        void Finish()
        {
            Lines.Writer.TryComplete();
            try { writer.Wait(2000); } catch(AggregateException) { }
        }
        // This also covers a managed exit before the launcher has a TCP worker to monitor.
        var elapsed=Stopwatch.StartNew();
        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>{
            Log("application","ProcessExit",$"pid={Environment.ProcessId} managedExit={Environment.ExitCode} elapsedMs={elapsed.ElapsedMilliseconds}");
            Finish();
        };
        AppDomain.CurrentDomain.UnhandledException+=(_,e)=>Log("exception","UnhandledException",e.ExceptionObject.ToString());
        var watchers=WatchProject();
        await app.Dispatcher.InvokeAsync(()=>{
            app.DispatcherUnhandledException+=(_,e)=>Log("exception","DispatcherUnhandledException",e.Exception.ToString());
            app.Exit+=(_,e)=>Log("application","Exit",$"applicationExit={e.ApplicationExitCode}");
            RegisterEvents();
            var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromSeconds(2)};
            timer.Tick+=(_,_)=>RegisterEvents();
            timer.Start();
            CommentEditor.Install();
            LoadMonitorLayout.Install();
            GraphExport.Install();
            Log("application","Ready",app.GetType().Assembly.FullName);
        });
        // Retain the editor's standard diagnostic output alongside the routed-event stream.
        var native=Path.Combine(AppContext.BaseDirectory,"Log","log.txt");
        DateTime previous=DateTime.MinValue;
        while(!app.Dispatcher.HasShutdownStarted)
        {
            try {
                var stamp=File.GetLastWriteTimeUtc(native);
                if(File.Exists(native) && stamp!=previous)
                {
                    using var src=new FileStream(native,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var dst=new FileStream(stem+".editor.log",FileMode.Create,FileAccess.Write,FileShare.ReadWrite);
                    await src.CopyToAsync(dst);
                    previous=stamp;
                }
            } catch(IOException) { }
            await Task.Delay(1000);
        }
        foreach(var watcher in watchers)watcher.Dispose();
    }

    private static List<FileSystemWatcher> WatchProject()
    {
        var watchers=new List<FileSystemWatcher>();
        var path=Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL");
        if(path==null || Path.GetDirectoryName(path) is not string directory)return watchers;
        var level=new DirectoryInfo(directory);
        var folders=new List<(string Folder,string Filter,bool Recursive)>{(directory,Path.GetFileName(path)+"*",false),
            (Path.Combine(directory,"external_lua_file"),"*",true),(Path.Combine(directory,"default_import_file"),"*",true)};
        if(level.Parent?.Name=="Beyond_Local_Save_Level" && level.Parent.Parent is {} account)
        {
            folders.Add((Path.Combine(account.FullName,"Beyond_Debug_Log"),"*.gia",false));
            folders.Add((Path.Combine(account.FullName,"Beyond_Performance_Report"),"*.gia",false));
            if(account.Parent!=null)folders.Add((Path.Combine(account.Parent.FullName,"Beyond_Local_Export"),"*.gia",false));
        }
        foreach(var (folder,filter,recursive) in folders.Where(x=>Directory.Exists(x.Folder)))
        {
            try{
                var watcher=new FileSystemWatcher(folder,filter){IncludeSubdirectories=recursive,
                    NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size};
                FileSystemEventHandler log=(_,e)=>Log("file",e.ChangeType.ToString(),e.FullPath);
                watcher.Created+=log;watcher.Deleted+=log;watcher.Changed+=log;
                watcher.Renamed+=(_,e)=>Log("file","Renamed",e.OldFullPath+" → "+e.FullPath);
                watcher.Error+=(_,e)=>Log("file","WatcherError",e.GetException().Message);
                watcher.EnableRaisingEvents=true;watchers.Add(watcher);
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Log("file","WatchFailed",ex.Message);}
        }
        return watchers;
    }
    private static void RegisterEvents()
    {
        foreach(var ev in EventManager.GetRoutedEvents())
        {
            if(!Registered.Add(ev)) continue;
            var handler=Delegate.CreateDelegate(ev.HandlerType,typeof(EditorEvents).GetMethod(nameof(OnEvent))!,false);
            if(handler==null) { Log("diagnostics","UnsupportedEventSignature",ev.ToString()); continue; }
            EventManager.RegisterClassHandler(typeof(UIElement),ev,handler,true);
            EventManager.RegisterClassHandler(typeof(ContentElement),ev,handler,true);
            EventManager.RegisterClassHandler(typeof(UIElement3D),ev,handler,true);
        }
    }
    public static void OnEvent(object sender,RoutedEventArgs args)
    {
        var last=Seen.GetOrCreateValue(args);
        if(last.Event==args.RoutedEvent)return;
        last.Event=args.RoutedEvent;
        var source=args.OriginalSource;
        Log("routed",args.RoutedEvent.ToString(),source is FrameworkElement f?
            $"{f.GetType().Name}/{f.Name}/{f.DataContext?.GetType().Name}":source?.GetType().Name);
    }
}
