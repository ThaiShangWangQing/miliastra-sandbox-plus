// Windows: dotnet run --project 测试/WpfComments -- "<已部署编辑器目录>\BeyondEditor.dll"
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using static EditorProfile;

internal static class WpfComments
{
    private static void Check(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException(detail);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if(args.Length!=1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("请指定本地部署的 BeyondEditor.dll");
            return 2;
        }
        var editor=Path.GetFullPath(args[0]);
        var level=Path.Combine(Path.GetTempPath(),$"WpfComments-{Guid.NewGuid():N}.gil");
        Environment.SetEnvironmentVariable("BEYOND_PLUS_MODE","offline");
        Environment.SetEnvironmentVariable("BEYOND_OFFLINE_LEVEL",level);
        _=new Application();
        try
        {
            HitTests();
            DialogEdits();
            NativeHistory(Assembly.LoadFrom(editor));
            Console.WriteLine($"PASS {Get("testedVersion")} WPF comments");
            return 0;
        }
        finally { File.Delete(level+".comments.json"); }
    }

    private static void HitTests()
    {
        // Detached text has no hit results. Attach a real, invisible WPF presentation source.
        using var hwnd=new HwndSource(new HwndSourceParameters
            {Width=540,Height=150,WindowStyle=unchecked((int)0x80000000)});
        var block=new TextBlock{FontSize=24};
        var run=new Run("注释");
        var link=new Run("链接");
        block.Inlines.Add(run);
        block.Inlines.Add(new Hyperlink(link));
        var frame=new NoteImage.ImageFrame(new Border{Background=Brushes.Blue,Width=72,Height=48},72,48);
        var inline=new InlineUIContainer(frame);
        frame.SetValue(NoteImage.OwnerProperty,inline);
        block.Inlines.Add(inline);
        hwnd.RootVisual=block;
        block.Measure(new Size(360,100));block.Arrange(new Rect(0,0,360,100));block.UpdateLayout();
        foreach(var text in new[]{run,link})
        {
            var start=text.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            var point=new Point(start.Left+4,start.Top+start.Height/2);
            Check(block.InputHitTest(point) is Run,"Expected an actual Run hit");
            Check(NoteImage.HitTest(block,point)==null,"Text hit selected media");
        }
        var center=frame.TranslatePoint(new Point(20,20),block);
        Check(NoteImage.HitTest(block,center)==frame,"Embedded image lost selection");
        Check(NoteImage.HitTest(block,new Point(-1,-1))==null,"Outside hit selected media");
    }

    private static void DialogEdits()
    {
        foreach(string text in new[]{"","普通注释","第一行\n第二行"})
        {
            List<NoteRun> before=[new(text)];
            var dialog=new NoteDialog(before,16);
            dialog.Close();
            Check(dialog.PendingEdits(before).Count==0,"Default formatting produced an undo step");
        }
        List<NoteRun> original=[new("初始")];
        var changed=new NoteDialog(original,16);
        var box=(RichTextBox)typeof(NoteDialog).GetField("editor",EditorCommands.Instance)!.GetValue(changed)!;
        var paragraph=(Paragraph)box.Document.Blocks.FirstBlock!;
        paragraph.Inlines.Add(new Run("内容"){FontWeight=FontWeights.Bold});
        changed.Close();
        var pending=changed.PendingEdits(original);
        Check(pending.Count==1 && pending[0].Before.SequenceEqual(original) &&
            NoteRun.NativeText(pending[0].After)=="初始内容" && pending[0].After.Any(r=>r.Bold),"Rich edit lost on close");
    }

    private static void NativeHistory(Assembly assembly)
    {
        Type EditorType(string key)=>assembly.GetType(Get(key),true)!;
        var history=Activator.CreateInstance(EditorType("historyType"))!;
        // The canvas constructor requires the full application resource dictionaries.
        // Only the parent lookup and history field are needed in this fixture.
        var canvas=RuntimeHelpers.GetUninitializedObject(EditorType("canvas"));
        canvas.GetType().GetFields(EditorCommands.Instance).Single(f=>f.FieldType==history.GetType()).SetValue(canvas,history);
        var vm=Activator.CreateInstance(EditorType("textModel"),canvas)!;
        var type=EditorType("commentData");
        var create=type.GetMethod(Get("newGraphModel"),BindingFlags.Public|BindingFlags.Static|BindingFlags.FlattenHierarchy)!
            .MakeGenericMethod(type);
        var record=create.Invoke(null,[Activator.CreateInstance(create.GetParameters()[0].ParameterType)])!;
        var wrapper=EditorCommands.Call(record,Get("commentText"))!;
        wrapper.GetType().GetProperty("Value")!.SetValue(wrapper,"原文");
        vm.GetType().GetMethods().Single(m=>m.GetParameters() is [var arg] && arg.ParameterType==type).Invoke(vm,[record]);
        var view=new CommentView();
        const string key="test/comment";
        List<NoteRun> plain=[new("原文")], bold=[new("原文",Bold:true)], styled=[new("新正文",Italic:true)],
            branch=[new("分支",Color:"#123456")];
        void Expect(int index,int count,List<NoteRun> expected)
        {
            Check(EditorCommands.Index(history)==index,$"Wrong history cursor {EditorCommands.Index(history)} vs {index}");
            Check((int)EditorCommands.Call(history,Get("historyCount"))! ==count,"Wrong history length");
            string text=NoteRun.NativeText(expected);
            Check((string)EditorCommands.Property(vm,"text")==text && (string)EditorCommands.Property(wrapper,"Value")==text,
                "Native text model did not round trip");
            Check((NoteStyles.Read(key,text)??[new NoteRun(text)]).SequenceEqual(expected),"Stale style after undo/redo");
        }
        void Commit(string name,List<NoteRun> before,List<NoteRun> after,int index)
        {
            var text=NoteRun.NativeText(after);
            NoteStyles.Save(key,after);
            CommentHistory.Commit(vm,key,view,0,0,0,0,name,text==NoteRun.NativeText(before)?null:text,before,after);
            Expect(index,index,after);
            Check((string?)EditorCommands.Call(history,Get("historyTitle"),index-1)==name,"Wrong operation label");
        }
        void Undo()=>EditorCommands.Call(history,"Undo");
        void Redo()=>EditorCommands.Call(history,"Redo");
        Expect(0,0,plain);
        Commit("加粗",plain,bold,1);
        Commit("取消加粗",bold,plain,2);
        Undo();Expect(1,2,bold);
        Commit("编辑",bold,styled,2);
        Undo();Expect(1,2,bold);
        Undo();Expect(0,2,plain);
        Redo();Expect(1,2,bold);
        Redo();Expect(2,2,styled);
        Undo();Undo();
        Commit("新分支",plain,branch,1);
        Undo();Expect(0,1,plain);
        Redo();Expect(1,1,branch);
        Undo();
        Commit("格式分支",plain,bold,1);
        Undo();Expect(0,1,plain);
        var change=new CommentHistory.CommentChange(key,plain,bold,null,(360,120));
        CommentHistory.CommitRemote(history,"远程格式",change,
            ()=>EditorCommands.Call(history,Get("recordProperty"),record,wrapper));
        Expect(1,1,bold);
        Check(NoteStyles.ReadFrame(key)==(360,120),"Remote resize missing");
        Undo();Expect(0,1,plain);
        Check(NoteStyles.ReadFrame(key)==null,"Remote resize leaked after undo");
        Redo();Expect(1,1,bold);
        Undo();Expect(0,1,plain);
        Commit("撤销后编辑",plain,bold,1);
        Undo();Expect(0,1,plain);
        // A normal editor action can reuse the same index after undo. It must
        // never resurrect the discarded sidecar entry from that branch.
        var begin=EditorType("historyScope").GetMethod(Get("beginNamedHistory"))!;
        using((IDisposable)begin.Invoke(null,[history,"无关注释的操作"])!){}
        Expect(1,1,plain);
    }
}
