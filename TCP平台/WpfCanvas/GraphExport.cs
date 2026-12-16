using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

internal static class GraphExport
{
    private const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    private sealed record Original(Action Action);
    private static readonly ConditionalWeakTable<object,Original> Originals=new();
    private static object? clicked;
    private static bool mouseContext;
    private static WeakReference<object>? rowOwner;
    private static (object Export,object Save)? graphEntries;
    private static WeakReference<object>? menuTarget;
    private static object? Property(object? vm,string property)=>vm?.GetType().GetProperty(property,Any)?.GetValue(vm);
    internal static object? CanvasOf(object vm)
    {
        var type=vm.GetType().Assembly.GetType(EditorProfile.Get("canvas"));
        return type==null?null:vm.GetType().GetMethod(EditorProfile.Get("ancestor"),Any)?.MakeGenericMethod(type).Invoke(vm,null);
    }
    internal static void Install()
    {
        GraphLayout.Install();
        EventManager.RegisterClassHandler(typeof(FrameworkElement),FrameworkElement.LoadedEvent,new RoutedEventHandler((s,_)=>{
            var model=((FrameworkElement)s).DataContext;
            if(model?.GetType().FullName==EditorProfile.Get("canvas") && Property(model,"vmToolBar") is {} controls)Bind(controls,model);
            else if(model?.GetType().FullName==EditorProfile.Get("graphToolbar"))Bind(model);
        }),true);
        EventManager.RegisterClassHandler(typeof(Window),Mouse.PreviewMouseDownEvent,new MouseButtonEventHandler((_,e)=>{
            mouseContext=e.ChangedButton==MouseButton.Right;
            clicked=mouseContext?RowGraph(e.OriginalSource as DependencyObject):null;
        }),true);
        EventManager.RegisterClassHandler(typeof(ContextMenu),ContextMenu.OpenedEvent,new RoutedEventHandler((s,_)=>{
            var menu=(ContextMenu)s;
            var graph=mouseContext?clicked:RowGraph(menu.PlacementTarget??Keyboard.FocusedElement as DependencyObject);
            clicked=null;mouseContext=false;
            if(graph!=null)InstallMenu(menu,graph);
        }),true);
        foreach(var toolbar in Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<FrameworkElement>)
            .Select(e=>e.DataContext).Where(o=>o?.GetType().FullName==EditorProfile.Get("graphToolbar")).Distinct())Bind(toolbar!);
    }
    private static void Bind(object toolbar,object? owner=null)
    {
        var button=Property(toolbar,"vmBtnSaveAs");
        if(button==null || Originals.TryGetValue(button,out _))return;
        var t=button.GetType();
        var get=t.GetMethod(EditorProfile.Get("buttonAction"),Any);
        var set=t.GetMethod(EditorProfile.Get("setButtonAction"),Any);
        if(get?.Invoke(button,null) is not Action original || set==null)return;
        var canvas=owner??CanvasOf(toolbar);if(canvas==null)return;
        Originals.Add(button,new(original));
        GraphLayout.OnToolbarCreated(toolbar);
        set.Invoke(button,[new Action(()=>Run(async ()=>{
            var graph=EditorProfile.Graph(canvas)??throw new InvalidOperationException("当前标签没有节点图");
            await Choose(graph,canvas);
        }))]);
        EditorEvents.Log("export","ToolbarBound",original.Method.Name);
    }
    private static object? RowGraph(DependencyObject? target)
    {
        while(target!=null){
            if(target is FrameworkElement {DataContext:{} model}){
                for(Type? t=model.GetType();t!=null;t=t.BaseType){
                    if(t.FullName!=EditorProfile.Get("graphListRow"))continue;
                    var g=t.GetField(EditorProfile.Get("rowGraphField"),Any)?.GetValue(model);
                    if(g?.GetType().FullName==EditorProfile.Get("graphModel") || g?.GetType().FullName==EditorProfile.Get("compoundModel")){rowOwner=new(model);return g;}
                    return null;
                }
            }
            target=target is Visual?VisualTreeHelper.GetParent(target):LogicalTreeHelper.GetParent(target);
        }
        return null;
    }
    internal static void InstallMenu(ContextMenu menu,object graph)
    {
        var source=menu.ItemsSource;
        var originals=(source??menu.Items).Cast<object>().ToList();
        // Use the editor's item template and its normal text style for both entries.
        menuTarget=new(graph);
        object Target()=>menuTarget is {} target && target.TryGetTarget(out var selected)?selected:throw new InvalidOperationException("所选资源已关闭");
        var (export,save)=graphEntries??=(
            NewMenuEntry(graph,"导出为其他文件",()=>Choose(Target(),null)),
            NewMenuEntry(graph,"另存为其他节点图",()=>Duplicate(Target())));
        void Refresh(){
            if(source!=null)originals=source.Cast<object>().ToList();
            var items=new List<object>();bool replaced=false;
            foreach(var obj in originals){
                var label=Property(obj,"text") as string??(obj as MenuItem)?.Header?.ToString()??"";
                if(!OnlineSession.Enabled && label.Contains("导出",StringComparison.Ordinal)){if(!replaced)items.Add(export);replaced=true;}
                else items.Add(obj);
            }
            if(!replaced)items.Add(export);
            if(!OnlineSession.Enabled || graph.GetType().FullName==EditorProfile.Get("graphModel"))items.Add(save);
            if(source==null){menu.Items.Clear();foreach(var item in items)menu.Items.Add(item);}
            else menu.SetCurrentValue(ItemsControl.ItemsSourceProperty,items);
            EditorEvents.Log("export","ContextMenu","graph / 导出为其他文件 / 另存为其他节点图");
        }
        var notify=source as INotifyCollectionChanged;
        NotifyCollectionChangedEventHandler changed=(_,_)=>menu.Dispatcher.BeginInvoke(new Action(()=>{if(menu.IsOpen)Refresh();}));
        RoutedEventHandler? closed=null;
        closed=(_,_)=>{
            menu.Closed-=closed;if(notify!=null)notify.CollectionChanged-=changed;
            if(source==null){menu.Items.Clear();foreach(var obj in originals)menu.Items.Add(obj);}
            else{menu.SetCurrentValue(ItemsControl.ItemsSourceProperty,source);menu.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();}
        };
        if(notify!=null)notify.CollectionChanged+=changed;
        menu.Closed+=closed;Refresh();
    }
    private static object NewMenuEntry(object graph,string label,Func<Task> action)
    {
        var t=graph.GetType().Assembly.GetType(EditorProfile.Get("menuModel"),true)!;
        var root=Activator.CreateInstance(t,new object?[]{null})!;
        var add=t.GetMethod(EditorProfile.Get("appendMenu"),Any)!;
        var arg=System.Linq.Expressions.Expression.Parameter(add.GetParameters()[1].ParameterType.GenericTypeArguments[0]);
        Action click=()=>Run(action);
        var callback=System.Linq.Expressions.Expression.Lambda(add.GetParameters()[1].ParameterType,
            System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(click)),arg).Compile();
        return add.Invoke(root,[label,callback,false,null,true,false])!;
    }
    private static async Task Duplicate(object graph)
    {
        if(graph.GetType().FullName!=EditorProfile.Get("graphModel"))throw new InvalidOperationException("原生另存为只支持普通节点图");
        if(OnlineSession.Enabled){
            // The original callback creates the document via the running game's own editor service.
            var canvas=await Open(graph);
            var toolbar=Property(canvas,"vmToolBar")??throw new InvalidOperationException("未找到原生工具栏");
            Bind(toolbar,canvas);
            if(Property(toolbar,"vmBtnSaveAs") is not {} button || !Originals.TryGetValue(button,out var original))
                throw new InvalidOperationException("当前画布未提供原生另存为命令");
            original.Action();
            return;
        }
        var bytes=Serialize(graph,null);
        var args=Environment.GetCommandLineArgs();var pid=args[Array.IndexOf(args,"-sourcepid")+1];
        async Task<string> Request(string operation,params string[] more){
            var start=Helper();start.RedirectStandardInput=true;start.RedirectStandardOutput=true;
            foreach(var a in new[]{operation,Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL")!,pid}.Concat(more))start.ArgumentList.Add(a);
            using var process=Process.Start(start)!;var err=process.StandardError.ReadToEndAsync();var output=process.StandardOutput.ReadToEndAsync();
            await process.StandardInput.BaseStream.WriteAsync(bytes);process.StandardInput.Close();await process.WaitForExitAsync();
            if(process.ExitCode!=0)throw new IOException(await err);return await output;
        }
        var revision=(await Request("copy-revision")).Trim();
        var asm=graph.GetType().Assembly;
        Delegate Native(string binding){
            var parts=EditorProfile.Get(binding).Split('/');
            return (Delegate)asm.GetType(parts[0],true)!.GetField(parts[1],BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        }
        object? Call(string binding,params object?[] values)=>Native(binding).DynamicInvoke(values);
        var tab=Call("saveAsTab",Call("saveAsFamily",graph))??throw new InvalidOperationException("无法定位节点图页签");
        var category=Call("saveAsCategory",tab)!;
        object? owner=null;
        if(rowOwner!=null)rowOwner.TryGetTarget(out owner);
        owner??=Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<FrameworkElement>)
            .Select(e=>e.DataContext).FirstOrDefault(m=>m?.GetType().GetMethod(EditorProfile.Get("runtimeId"),Any)!=null);
        if(owner==null)throw new InvalidOperationException("没有可用的编辑器窗口");
        var rid=owner.GetType().GetMethod(EditorProfile.Get("runtimeId"),Any)!.Invoke(owner,null);
        var factory=Native("saveAsDialog");
        object? form=null;
        bool Confirm(object _){
            if(form==null)return false;
            var text=(string?)form.GetType().GetMethod(EditorProfile.Get("dialogText"),Any)!.Invoke(form,[0]);
            var index=form.GetType().GetMethod(EditorProfile.Get("dialogTab"),Any)!.Invoke(form,[1]);
            var root=Call("nativeCategoryRoot",category);
            var child=Call("nativeTabAt",root,index);
            var folder=child==null?null:Call("nativeTabFolder",child);
            if(folder!=null){
                var id=Property(Call("nativeFolderId",folder),"Value")!.ToString()!;
                Run(async ()=>{
                    var newId=(await Request("duplicate",revision,id,string.IsNullOrEmpty(text)?Name(graph):text)).Trim();
                    try{NoteStyles.CopyGraph(graph,newId);}
                    catch(Exception ex){throw new IOException($"副本 {newId} 已建立，复制离线注释样式失败。",ex);}
                });
            }
            return false;
        }
        var signature=factory.GetType().GetMethod("Invoke")!.GetParameters()[4].ParameterType;
        Delegate Callback(Func<object,bool> fn){
            var arg=System.Linq.Expressions.Expression.Parameter(signature.GenericTypeArguments[0]);
            return System.Linq.Expressions.Expression.Lambda(signature,System.Linq.Expressions.Expression.Invoke(
                System.Linq.Expressions.Expression.Constant(fn),System.Linq.Expressions.Expression.Convert(arg,typeof(object))),arg).Compile();
        }
        string Tr(string k)=>(string)Call("translate",k)!;
        form=factory.DynamicInvoke(rid,"",Tr("UI_BEYOND_ASSIST_EDITOR_BLUEPRINT_SAVE_AS_TITLE"),null,Callback(Confirm),Callback(_=>false))
            ??throw new InvalidOperationException("原生节点图另存为窗口未能打开");
        form.GetType().GetMethod(EditorProfile.Get("dialogAddText"),Any)!.Invoke(form,[Tr("UI_BEYOND_ASSIST_EDITOR_BLUEPRINT_SAVE_AS_NEW_NAME"),Name(graph),30]);
        form.GetType().GetMethod(EditorProfile.Get("dialogAddTab"),Any)!.Invoke(form,[Tr("UI_BEYOND_ASSIST_EDITOR_BLUEPRINT_SAVE_AS_NEW_TAB"),category]);
    }
    private static async void Run(Func<Task> job)
    {
        try{await job();}catch(Exception ex){var message=ex.GetBaseException().Message;EditorEvents.Log("export","Error",message);MessageBox.Show(message,"节点图导出");}
    }
    private static string Name(object graph)=>Property(Property(graph,"name"),"Value")?.ToString()??"节点图";
    private static ProcessStartInfo Helper()
    {
        var root=Environment.GetEnvironmentVariable("BEYOND_OFFLINE_ROOT")??Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.FullName;
        var python=Environment.GetEnvironmentVariable("BEYOND_OFFLINE_PYTHON");
        var start=new ProcessStartInfo(string.IsNullOrWhiteSpace(python)?Path.Combine(root,"运行环境","Python","python.exe"):python){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardError=true,StandardErrorEncoding=System.Text.Encoding.UTF8};
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        foreach(var arg in new[]{"-I","-B","-X","utf8",Path.Combine(root,"TCP平台","MCP","graph_export.py")})start.ArgumentList.Add(arg);
        return start;
    }
    internal static async Task<object> Open(object graph)
    {
        var t=graph.GetType().Assembly.GetType(EditorProfile.Get("windowManager"),true)!;
        var manager=t.GetMethod(EditorProfile.Get("windowInstance"),BindingFlags.Public|BindingFlags.Static)!.Invoke(null,null);
        var method=graph.GetType().FullName==EditorProfile.Get("compoundModel")?"openCompound":"openGraph";
        var tab=t.GetMethod(EditorProfile.Get(method),Any)!.Invoke(manager,[graph,Name(graph),true,null]);
        // A compound tab edits a clone. Match the source definition retained by the
        // native tab instead of treating that working clone as a different document.
        object? tabCanvas=null;
        if(method=="openCompound" && tab!=null)
        {
            var content=tab.GetType().GetMethod(EditorProfile.Get("tabContent"),Any)!.Invoke(tab,null);
            if(content!=null && ReferenceEquals(content.GetType().GetMethod(EditorProfile.Get("sourceCompound"),Any)?.Invoke(content,null),graph))
                tabCanvas=Property(content,"vmGraph");
        }
        return await FindCanvas(c=>ReferenceEquals(c,tabCanvas) || ReferenceEquals(EditorProfile.Graph(c),graph) ||
            ReferenceEquals(c.GetType().GetField(EditorProfile.Get("compoundGraphField"),Any)?.GetValue(c),graph));
    }
    private static async Task<object> FindCanvas(Func<object,bool> matches)
    {
        for(int i=0;i<50;i++){
            await Application.Current.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
            var canvas=Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<FrameworkElement>)
                .Where(e=>e.IsVisible).Select(e=>e.DataContext).FirstOrDefault(o=>o?.GetType().FullName==EditorProfile.Get("canvas")&&matches(o));
            if(canvas!=null)return canvas;await Task.Delay(30);
        }
        throw new InvalidOperationException("未找到所选节点图的画布");
    }
    private static async Task Choose(object graph,object? canvas)
    {
        string name=string.Concat(Name(graph).Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));
        var dialog=new SaveFileDialog{FileName=name,Filter="完整画布 (*.png)|*.png|节点图数据 (*.json)|*.json"+
            (OnlineSession.Enabled && OnlineSession.LevelPath==null ? "" : "|原生资产 (*.gia)|*.gia"),
            AddExtension=true,OverwritePrompt=true};
        if(dialog.ShowDialog()!=true)return;
        if(Path.GetExtension(dialog.FileName).Equals(".png",StringComparison.OrdinalIgnoreCase))canvas??=await Open(graph);
        await Write(graph,canvas,dialog.FileName);
    }
    internal static byte[] Serialize(object graph,object? definition)
    {
        var codec=graph.GetType().Assembly.GetType(EditorProfile.Get("graphCodec"),true)!;
        var record=codec.GetMethod(EditorProfile.Get("serializeGraph"),BindingFlags.NonPublic|BindingFlags.Static)!
            .Invoke(null,[graph,definition,false])??throw new InvalidDataException("原生图数据不可用");
        var rt=record.GetType();byte[] bytes=new byte[(int)rt.GetMethod("CalculateSize")!.Invoke(record,null)!];
        var write=rt.GetMethod("WriteTo")!;write.Invoke(record,[Activator.CreateInstance(write.GetParameters()[0].ParameterType,[bytes])]);
        return bytes;
    }
    internal static Task Write(object graph,object? canvas,string destination) => WriteFile(graph,canvas,destination,true);
    internal static async Task WriteFile(object graph,object? canvas,string destination,bool overwrite)
    {
        var path=Path.GetFullPath(destination);string ext=Path.GetExtension(path).ToLowerInvariant();
        if(ext is not (".json" or ".gia" or ".png") || path.EndsWith(".gil.comments.json",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择独立的 PNG、JSON 或 GIA 文件");
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            if(ext==".png"){
                using var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write);
                await GraphPicture.Write(output,canvas??throw new InvalidDataException("画布未打开"));
            }else{
                bool compound=graph.GetType().FullName==EditorProfile.Get("compoundModel");
                if(compound)canvas??=await Open(graph);
                var implementation=compound?canvas!.GetType().GetField(EditorProfile.Get("graphField"),Any)!.GetValue(canvas):graph;
                var definition=compound?graph:canvas?.GetType().GetField(EditorProfile.Get("compoundGraphField"),Any)?.GetValue(canvas);
                var bytes=Serialize(implementation!,definition);
                var start=Helper();start.RedirectStandardInput=true;
                var source=OnlineSession.LevelPath;
                if(ext==".gia" && source==null)throw new InvalidOperationException("当前没有匹配的本地关卡。请使用游戏原生导出。");
                foreach(var arg in new[]{ext[1..],source??"-",temp,Path.GetFileName(path)})start.ArgumentList.Add(arg);
                using var proc=Process.Start(start)!;var error=proc.StandardError.ReadToEndAsync();
                await proc.StandardInput.BaseStream.WriteAsync(bytes);proc.StandardInput.Close();await proc.WaitForExitAsync();
                if(proc.ExitCode!=0)throw new InvalidDataException(await error);
            }
            File.Move(temp,path,overwrite);EditorEvents.Log("export","Completed",path);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
