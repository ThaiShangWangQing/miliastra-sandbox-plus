using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using static EditorCommands;
using static GraphValidationManifest;

internal static class CanvasMoves
{
    private static bool Equivalent(IEnumerable<Field> a, IEnumerable<Field> b)
    {
        var left=a.OrderBy(f=>f.Tag).ToArray();
        var right=b.OrderBy(f=>f.Tag).ToArray();
        return left.Length==right.Length && left.Zip(right).All(p=>p.First.Tag==p.Second.Tag &&
            p.First.Type==p.Second.Type && p.First.Number==p.Second.Number &&
            p.First.Data.Span.SequenceEqual(p.Second.Data.Span));
    }

    // Fast path for a move. All other properties, including the native history,
    // selection, viewport, link objects and comment sidecars stay in this tab.
    internal static bool TryPatch(object canvas,byte[] current,byte[] requested)
    {
        var a=Fields(current).ToArray();
        var b=Fields(requested).ToArray();
        if(!Equivalent(a.Where(f=>f.Tag!=3),b.Where(f=>f.Tag!=3)))return false;
        static Dictionary<uint,Field[]> Nodes(Field[] fields)=>fields.Where(f=>f.Tag==3)
            .Select(f=>Fields(f.Data).ToArray()).ToDictionary(row=>(uint)row.FirstOrDefault(f=>f.Tag==1).Number);
        var before=Nodes(a);
        var after=Nodes(b);
        if(before.Count!=after.Count)return false;
        var changes=new List<(uint Id,double X,double Y)>();
        foreach(var (id,n) in after)
        {
            if(!before.TryGetValue(id,out var old))return false;
            if(Equivalent(n,old))continue;
            if(!Equivalent(n.Where(f=>f.Tag is not (5 or 6)),old.Where(f=>f.Tag is not (5 or 6))))return false;
            static double Pos(Field[] fields,int index)
            {
                var f=fields.SingleOrDefault(f=>f.Tag==index);
                return f.Tag==0?0:BinaryPrimitives.ReadSingleLittleEndian(f.Data.Span);
            }
            changes.Add((id,Pos(n,5),Pos(n,6)));
        }
        if(changes.Count==0)return false;
        Move(canvas,changes);
        return true;
    }

    internal static void Move(object canvas,IEnumerable<(uint Id,double X,double Y)> changes)
    {
        var nodes=Collection(canvas,"vmNodes").ToDictionary(n=>(uint)Property(n,"id"));
        var updates=new List<(object Node,object Property,double Before,double After)>();
        foreach(var (id,x,y) in changes)
        {
            if(!double.IsFinite(x)||!double.IsFinite(y))throw new ArgumentException("节点坐标无效");
            if(!nodes.TryGetValue(id,out var view))throw CollaborationNotice.Conflict($"节点 {id} 已不在画布上，未移动。");
            var model=view.GetType().GetField(EditorProfile.Get("nodeModelField"),Instance)!.GetValue(view)!;
            foreach(var (name,value) in new[]{("xPos",x),("yPos",y)})
            {
                var wrapper=Property(model,name);
                var old=(double)Property(wrapper,"Value");
                if(old!=value) updates.Add((model,wrapper,old,value));
            }
        }
        if(updates.Count==0)return;
        var history=History(canvas);
        var begin=canvas.GetType().Assembly.GetType(EditorProfile.Get("historyScope"),true)!
            .GetMethod(EditorProfile.Get("beginNamedHistory"))!;
        using(var change=(IDisposable)begin.Invoke(null,[history,"MCP 移动节点"])!)
        {
            try
            {
                foreach(var item in updates)
                {
                    Call(history,EditorProfile.Get("recordProperty"),item.Node,item.Property);
                    item.Property.GetType().GetProperty("Value")!.SetValue(item.Property,item.After);
                }
            }
            catch
            {
                foreach(var item in updates)item.Property.GetType().GetProperty("Value")!.SetValue(item.Property,item.Before);
                throw;
            }
        }
        foreach(var root in System.Windows.Application.Current.Windows.Cast<System.Windows.Window>()
            .SelectMany(CanvasSelection.Roots).Where(v=>ReferenceEquals(v.DataContext,canvas)))
            root.UpdateLayout();
    }
}
