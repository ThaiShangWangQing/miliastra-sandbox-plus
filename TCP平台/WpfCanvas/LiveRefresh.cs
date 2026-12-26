using System.Collections;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using static EditorCommands;
using static GraphValidationManifest;

// The caller runs the entire operation on the editor dispatcher. No saves, tab
// switches or message pumping between a version check and the corresponding edit.
internal static class LiveRefresh
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed record Tab(object Canvas, object Graph, string Family, string Id)
    {
        internal byte[] Read() => GraphExport.Serialize(Graph, null);
        internal object Report(byte[] bytes, string status,bool historyReset=false) => new {
            family=Family, id=Id, nativeGraphBase64=Convert.ToBase64String(bytes), sha256=Digest(bytes), status, historyReset
        };
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static IEnumerable<object> OpenCanvases()
    {
        // Inactive documents can be absent from the WPF visual tree. The native
        // tab manager retains their view models, including unsaved changes.
        var editor = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "BeyondEditor");
        var windows = editor.GetType(EditorProfile.Get("windowManager"), true)!
            .GetMethod(EditorProfile.Get("windowInstance"), Static)!.Invoke(null, null);
        if (windows != null && Call(windows, EditorProfile.Get("tabManager")) is {} manager)
        {
            var field = manager.GetType().GetField(EditorProfile.Get("openTabsField"), Instance)
                ?? throw new MissingFieldException(manager.GetType().Name, EditorProfile.Get("openTabsField"));
            if (field.GetValue(manager) is IDictionary tabs)
                foreach (object tab in tabs.Values)
                {
                    var content = Call(tab, EditorProfile.Get("tabContent"));
                    if (content?.GetType().FullName == EditorProfile.Get("compoundTab") &&
                        content.GetType().GetProperty("vmGraph", Instance)?.GetValue(content) is {} canvas)
                        yield return canvas;
                }
        }
        foreach (var canvas in Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Canvases))
            yield return canvas;
    }

    private static IEnumerable<Tab> OpenTabs()
    {
        foreach (var canvas in OpenCanvases().Distinct(ReferenceEqualityComparer.Instance))
        {
            if (canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"), Instance)!.GetValue(canvas) != null ||
                EditorProfile.Graph(canvas) is not {} graph) continue;
            var key = LiveGraph.Identity(canvas);
            if (!key.Compound && key.Working.Kind == "21001")
                yield return new Tab(canvas, graph, key.Family, key.Id);
        }
    }

    internal static object Capture(JsonElement args)
    {
        var filter=args.GetProperty("targets").EnumerateArray().Select(k=>k.GetString()).ToHashSet();
        var compounds=args.GetProperty("compoundTargets").EnumerateArray().Select(k=>k.GetString()).ToHashSet();
        if(compounds.Count>0)
            foreach(var canvas in OpenCanvases())
            {
                if (canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"), Instance)!.GetValue(canvas)==null) continue;
                var key=LiveGraph.Identity(canvas);
                if(compounds.Contains(key.Family+"/"+key.Id))
                    throw CollaborationNotice.Conflict($"复合节点 {key.Family}/{key.Id} 有独立编辑草稿。请先确认并关闭该图再修改定义。");
            }
        return new { graphs=OpenTabs().Where(t=>filter.Contains(t.Family+"/"+t.Id))
            .Select(t=>t.Report(t.Read(),"captured")).ToArray() };
    }

    private static void ValidateKey(Tab tab, byte[] bytes)
    {
        var key = Fields(Fields(bytes).Single(f => f.Tag == 1 && f.Type == 2).Data).ToArray();
        ulong Part(int tag) => key.Single(f => f.Tag == tag && f.Type == 0).Number;
        if (Part(2) != Id(tab.Family) || Part(3) != 21001 || Part(5) != Id(tab.Id))
            throw new InvalidDataException($"节点图 {tab.Family}/{tab.Id} 的资源键不匹配。");
    }

    internal static object Prepare(JsonElement args) => Process(args,true);
    internal static object Apply(JsonElement args) => Process(args,false);

    private static object Process(JsonElement args,bool prepare)
    {
        var tabs = OpenTabs().ToLookup(t => (t.Family, t.Id));
        var edits = new List<(Tab Tab, byte[] Before, byte[] After)>();
        var keys = new HashSet<(string,string)>();
        // Check the complete batch before mutating any of its targets.
        foreach (var item in args.GetProperty("graphs").EnumerateArray())
        {
            var family = Id(Text(item, "family")).ToString();
            var id = Id(Text(item, "id")).ToString();
            var targets = tabs[(family,id)].ToArray();
            if (!keys.Add((family,id)) || targets.Length != 1)
                throw CollaborationNotice.Conflict($"节点图 {family}/{id} 已关闭或存在多个目标，已停止刷新。");
            var tab = targets[0];
            if (Application.Current.Windows.OfType<NoteDialog>().Any(w=>w.IsVisible) ||
                Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Roots)
                    .Any(c=>ReferenceEquals(c.DataContext,tab.Canvas) &&
                        (c.IsMouseCaptureWithin || c.IsKeyboardFocusWithin &&
                            System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase edit &&
                            !RoomChat.IsChatInput(edit))))
                throw CollaborationNotice.Conflict($"节点图 {family}/{id} 正在输入或拖动，已停止刷新。请完成本次输入后重试。");
            var current = tab.Read();
            var requested = item.GetProperty("nativeGraphBase64").GetBytesFromBase64();
            ValidateKey(tab, requested);
            if (current.AsSpan().SequenceEqual(requested)) { edits.Add((tab,current,requested)); continue; }
            if (!string.Equals(Digest(current), Text(item,"expectedSha256"), StringComparison.OrdinalIgnoreCase))
                throw CollaborationNotice.Conflict($"节点图 {family}/{id} 又有人工改动，已保留当前画布，请核对存档后再保存。");
            edits.Add((tab,current,requested));
        }
        var graphs = new List<object>();
        foreach (var (tab, current, requested) in edits)
        {
            if (current.AsSpan().SequenceEqual(requested))
            {
                graphs.Add(tab.Report(current, "unchanged"));
                continue;
            }
            if (prepare)
            {
                var projected=Load(tab,current,requested,true,out _);
                graphs.Add(tab.Report(projected,"prepared"));
                continue;
            }
            bool reset=false;
            if (!CanvasMoves.TryPatch(tab.Canvas, current, requested))
                Load(tab, current, requested,false,out reset);
            var applied=tab.Read();
            RoomUi.Connected?.Accepted(tab.Canvas,applied);
            graphs.Add(tab.Report(applied, "applied",reset));
        }
        return new { graphs };
    }

    private static byte[] Load(Tab tab, byte[] current, byte[] requested,bool prepare,out bool reset)
    {
        reset=false;
        var model = tab.Graph;
        var canvas = tab.Canvas;
        var codec = model.GetType().Assembly.GetType(EditorProfile.Get("graphCodec"), true)!;
        var load = codec.GetMethod(EditorProfile.Get("loadGraph"), Static)!;
        var wireType = load.GetParameters()[0].ParameterType;
        var merge = wireType.GetMethods(Instance).Single(m => m.Name == "MergeFrom" &&
            m.GetParameters() is [{ ParameterType: var t }] && t != wireType && t.GetConstructor([typeof(byte[])]) != null);
        object Parse(byte[] bytes)
        {
            var wire = Activator.CreateInstance(wireType, nonPublic: true)!;
            merge.Invoke(wire, [Activator.CreateInstance(merge.GetParameters()[0].ParameterType, [bytes])]);
            return wire;
        }
        var wire = Parse(requested);
        // Ask the native decoder to validate the new body before disconnecting
        // any live objects. Compare the readback to the editor's normalized form.
        var probe = codec.GetMethod(EditorProfile.Get("decodeGraph"), Static)!.Invoke(null, [wire])
            ?? throw new InvalidDataException("原生编辑器无法加载节点图。");
        byte[] expected;
        try { expected = GraphExport.Serialize(probe, null); }
        finally { Call(probe, "Recycle"); }
        if (prepare || expected.AsSpan().SequenceEqual(current)) return expected;
        if (CanvasMoves.TryPatch(canvas, current, expected)) return expected;
        // Rebinding the entire document resets the user's viewport. Keep the
        // loaded model and use the same native copy and undo path as local edits.
        if(RoomUi.Connected!=null)
        {
            try
            {
                OnlineCanvasEdits.ApplyPeer(canvas,model,current,expected);
                return expected;
            }
            catch(Exception ex)
            {
                if(!current.AsSpan().SequenceEqual(tab.Read()))throw;
                EditorEvents.Log("room","RebindRequired",ex.GetBaseException().Message);
            }
        }
        var backup = Parse(current);
        var selection=CanvasSelection.Selected(canvas);
        var history = History(canvas);
        var detach = canvas.GetType().GetMethod(EditorProfile.Get("detachGraph"), Instance)!
            .MakeGenericMethod(model.GetType());
        var graphField = canvas.GetType().GetField(EditorProfile.Get("graphField"), Instance)!;
        // Mirror CN 7.3 cg3xfjQSW8k, Tnljo5SQOT8 and their completion callback.
        // Reuse the registered graph so other panels retain the same reference.
        void Replace(object body)
        {
            if (graphField.GetValue(canvas) is {} bound)
            {
                object?[] args = [bound];
                detach.Invoke(canvas, args);
                graphField.SetValue(canvas, args[0]);
            }
            Call(history, EditorProfile.Get("clearGraphHistory"));
            Call(canvas, EditorProfile.Get("clearCanvas"));
            Call(model, EditorProfile.Get("clearGraph"));
            load.Invoke(null, [body, model]);
            Call(canvas, EditorProfile.Get("bindCanvas"), model, null);
        }
        try
        {
            reset=true;
            Replace(wire);
            if (!expected.AsSpan().SequenceEqual(tab.Read()))
                throw new InvalidDataException("重载节点图后原生数据回读不一致。");
            try { CanvasSelection.RestoreSelection(canvas,selection); }
            catch(Exception ex) { EditorEvents.Log("collaboration","SelectionRestore",ex.GetBaseException().Message); }
            return expected;
        }
        catch (Exception ex)
        {
            try
            {
                Replace(backup);
                if (!current.AsSpan().SequenceEqual(tab.Read())) throw new InvalidDataException("恢复后回读不一致。");
            }
            catch (Exception recovery)
            {
                throw CollaborationNotice.Conflict($"节点图 {tab.Family}/{tab.Id} 刷新和恢复失败，请勿覆盖存档。{ex.GetBaseException().Message} {recovery.GetBaseException().Message}");
            }
            throw CollaborationNotice.Conflict($"节点图 {tab.Family}/{tab.Id} 刷新失败，已恢复原画布，请核对存档。{ex.GetBaseException().Message}");
        }
    }
}
