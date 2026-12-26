using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using static EditorCommands;
using static GraphValidationManifest;

// Anchor serialized before/after graph bodies to one WPF history step.
internal static class OnlineCanvasEdits
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    internal static void RequireEditable()
    {
        if (Call(OnlineQueries.Loaded("graphCodec"), EditorProfile.Get("onlineCanEdit"), false) is not true)
            throw new InvalidOperationException("当前 WPF 还未进入可编辑状态，请等待关卡加载完成或退出试玩。");
        var window=ContentValidation.MainWindow();
        if (!window.IsEnabled || ComponentDispatcher.IsThreadModal || Mouse.Captured!=null ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox ||
            Application.Current.Windows.OfType<NoteDialog>().Any(w=>w.IsVisible))
            throw CollaborationNotice.Conflict("编辑器正在输入、拖动或处理弹窗，请完成后再操作。");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static object Decode(object graph, byte[] bytes)
    {
        var codec=graph.GetType().Assembly.GetType(EditorProfile.Get("graphCodec"),true)!;
        var decode=codec.GetMethod(EditorProfile.Get("decodeGraph"),Static)!;
        var wireType=decode.GetParameters()[0].ParameterType;
        var merge=wireType.GetMethods(Instance).Single(m=>m.Name=="MergeFrom" &&
            m.GetParameters() is [{ParameterType:var t}] && t!=wireType && t.GetConstructor([typeof(byte[])])!=null);
        var wire=Activator.CreateInstance(wireType,nonPublic:true)!;
        merge.Invoke(wire,[Activator.CreateInstance(merge.GetParameters()[0].ParameterType,[bytes])]);
        return decode.Invoke(null,[wire]) ?? throw new InvalidDataException("原生图解码失败。");
    }

    private static void CheckGraph(byte[] bytes,uint family,uint id)
    {
        var fields=Fields(bytes).ToArray();
        var header=Fields(fields.Single(f=>f.Tag==1 && f.Type==2).Data).ToArray();
        ulong Part(int tag)=>header.Single(f=>f.Tag==tag && f.Type==0).Number;
        if(Part(2)!=family || Part(3)!=21001 || Part(5)!=id)throw new InvalidDataException("图标识不匹配");
    }

    private static uint[] Nodes(byte[] bytes) => Fields(bytes).Where(f=>f.Tag==3)
        .Select(n=>checked((uint)Fields(n.Data).Single(f=>f.Tag==1).Number)).Order().ToArray();

    private static void Copy(object graph,object next)
    {
        var method=graph.GetType().GetMethod("CopyValue",Instance)!;
        var options=Activator.CreateInstance(method.GetParameters()[1].ParameterType);
        if (method.Invoke(graph,[next,options]) is not true)
            throw new InvalidDataException("原生模型未接受编辑");
    }

    private sealed record Edit(object Canvas,object Graph,HistorySnapshot Before,HistorySnapshot After,string[] Selected) : CommentHistory.IChange
    {
        public void Restore(bool undo)
        {
            if(!ReferenceEquals(EditorProfile.Graph(Canvas),Graph))
                throw new InvalidOperationException("目标页签已重建");
            var body=(undo?Before:After).Read();
            var next=Decode(Graph,body);
            try
            {
                Copy(Graph,next);
                if(!body.AsSpan().SequenceEqual(GraphExport.Serialize(Graph,null)))
                    throw new InvalidDataException("应用后原生图正文未通过回读。");
                if(!Collection(Canvas,"vmNodes").Select(n=>(uint)Property(n,"id")).Order().SequenceEqual(Nodes(body)))
                    throw new InvalidDataException("画布节点列表与模型不一致。");
            }
            finally { Call(next,"Recycle"); }
            try { CanvasSelection.RestoreSelection(Canvas,Selected); }
            catch(Exception ex) { EditorEvents.Log("online","RestoreSelection",ex.GetBaseException().Message); }
        }
    }

    internal static void ApplyPeer(object canvas,object graph,byte[] before,byte[] after)
    {
        var history=History(canvas);
        CommentHistory.CommitRemote(history,"同步协作节点图",
            new Edit(canvas,graph,new(before),new(after),CanvasSelection.Selected(canvas)),
            ()=>Call(history,EditorProfile.Get("recordProperty"),graph,Property(graph,"name")));
    }

    internal static async Task<object> Apply(JsonElement args,CancellationToken token)
    {
        RequireEditable();
        var target=LiveGraph.Current(args);
        var canvas=target.Canvas;
        if(target.Document.Compound || target.Document.Working.Kind!="21001")
            throw new ArgumentException("当前操作只适用于普通图。");
        uint family=Id(target.Document.Family),id=Id(target.Document.Id);
        var graph=EditorProfile.Graph(canvas)!;
        var before=GraphExport.Serialize(graph,null);
        var original=Hash(before);
        if(Text(args,"expectedCanvasSha256")!=original)
            throw CollaborationNotice.Conflict("画布已变化，请回读最新节点再提交。");
        byte[] requested=args.GetProperty("nativeGraphBase64").GetBytesFromBase64();
        CheckGraph(requested,family,id);
        var model=Decode(graph,requested);
        try
        {
            var expected=GraphExport.Serialize(model,null);
            CheckGraph(expected,family,id);
            var ids=Nodes(expected);
            if(ids.Distinct().Count()!=ids.Length || !ids.SequenceEqual(Nodes(requested)))
                throw new InvalidDataException("解码后节点集合发生变化，未应用。");
            var history=History(canvas);
            int index=Index(history);
            bool change=!before.AsSpan().SequenceEqual(expected);
            bool preview=args.GetProperty("preview").GetBoolean();
            bool save=args.GetProperty("save").GetBoolean();
            token.ThrowIfCancellationRequested();
            if(!preview && change)
            {
                var selection=CanvasSelection.Selected(canvas);
                CommentHistory.CommitRemote(history,"MCP 编辑节点图",new Edit(canvas,graph,new(before),new(expected),selection),
                    ()=>Call(history,EditorProfile.Get("recordProperty"),graph,Property(graph,"name")));
            }
            var response=new {family=target.Document.Family,id=target.Document.Id,canvas=target.Token,
                preview,changed=!preview && change,wouldChange=change,nodeCount=ids.Length,
                historyBefore=index,historyAfter=Index(history),previousSha256=original,
                sha256=preview?original:Hash(expected),projectedSha256=Hash(expected),saveRequested=false,saved=false};
            return save && !preview ? await Save(response,canvas,graph,family,id,false,token) : response;
        }
        finally { Call(model,"Recycle"); }
    }
}
