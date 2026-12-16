using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class GraphLayout
{
    private sealed class Watched { public bool Pending; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement,Watched> Groups=new();
    private const BindingFlags Any=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static object P(object o,string k)=>o.GetType().GetProperty(k,Any)!.GetValue(o)!;
    private sealed class Node(uint id,object model,Rect original,Rect box)
    {
        public readonly uint Id=id;
        public readonly object Model=model;
        public readonly Rect Original=original, Box=box;
        public readonly List<(Node Other,double Offset,bool Forward,int Weight)> Links=[];
        public readonly List<double> PortHeights=[];
        public readonly List<(double Own,double Peer)> PortXs=[];
        public int VisibleLinks=int.MaxValue;
        public int Layer;
        public double X,Y;
    }
    internal static void Install()
    {
        AttachExisting();
        EventManager.RegisterClassHandler(typeof(ItemsControl),FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender,_)=>Watch((ItemsControl)sender)),true);
    }
    internal static void AttachExisting()
    {
        foreach(var e in PresentationSource.CurrentSources.Cast<PresentationSource>().Where(s=>s.Dispatcher.CheckAccess() && s.RootVisual!=null)
            .SelectMany(s=>GraphPicture.Children<ItemsControl>(s.RootVisual)).Where(e=>e.Name=="GrpSave").ToArray())Watch(e);
    }
    internal static async void OnToolbarCreated(object toolbar)
    {
        for(int attempt=0;attempt<16;attempt++){
            await Task.Delay(150);
            var group=PresentationSource.CurrentSources.Cast<PresentationSource>().Where(s=>s.Dispatcher.CheckAccess() && s.RootVisual!=null)
                .SelectMany(s=>GraphPicture.Children<ItemsControl>(s.RootVisual))
                .FirstOrDefault(e=>e.Name=="GrpSave" && e.IsVisible && ReferenceEquals(e.DataContext,toolbar));
            if(group==null)continue;
            Watch(group);Attach(group);return;
        }
    }
    private static void Watch(FrameworkElement group)
    {
        if(group.Name!="GrpSave" || Groups.TryGetValue(group,out _))return;
        var state=Groups.GetOrCreateValue(group);
        void Refresh(object? _,EventArgs args){
            if(state.Pending || !group.IsVisible || VisualTreeHelper.GetParent(group) is not StackPanel panel ||
                panel.Children.OfType<Button>().Any(b=>b.Name=="OfflineArrangeGraph"))return;
            state.Pending=true;
            group.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{state.Pending=false;Attach(group);}));
        }
        group.LayoutUpdated+=Refresh;Refresh(null,EventArgs.Empty);
    }
    private static void Attach(FrameworkElement group){
            if(group.Name!="GrpSave" || group.DataContext is not {} toolbar ||
                toolbar.GetType().FullName!=EditorProfile.Get("graphToolbar") ||
                VisualTreeHelper.GetParent(group) is not StackPanel panel ||
                panel.Children.OfType<Button>().Any(b=>b.Name=="OfflineArrangeGraph"))return;
            var glyph=new System.Windows.Media.Imaging.BitmapImage(new Uri($"pack://application:,,,/{typeof(GraphLayout).Assembly.GetName().Name};component/Icons/Arrange.png"));
            // The supplied bitmap has a transparent margin. Size its painted area
            // using the same 24-DIP glyph box as the native GrpSave Path.
            var ink=new System.Windows.Media.Imaging.CroppedBitmap(glyph,new Int32Rect(4,3,28,27));
            var icon=new Border{Width=24,Height=24,Background=new SolidColorBrush(Color.FromRgb(200,200,205)),
                OpacityMask=new ImageBrush(ink){Stretch=Stretch.Uniform}};
            var button=new Button{Name="OfflineArrangeGraph",Content=icon,ToolTip="整理节点图",Width=48,Height=48,
                Padding=new Thickness(8),Background=Brushes.Transparent,BorderThickness=new Thickness(0)};
            System.Windows.Automation.AutomationProperties.SetName(button,"整理节点图");
            var chrome=new FrameworkElementFactory(typeof(Border));
            chrome.SetValue(Border.CornerRadiusProperty,new CornerRadius(5));
            chrome.SetValue(Border.BackgroundProperty,new TemplateBindingExtension(Control.BackgroundProperty));
            var content=new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            chrome.AppendChild(content);
            var template=new ControlTemplate(typeof(Button)){VisualTree=chrome};
            var hover=new Trigger{Property=UIElement.IsMouseOverProperty,Value=true};
            hover.Setters.Add(new Setter(Control.BackgroundProperty,new SolidColorBrush(Color.FromRgb(69,69,76))));
            template.Triggers.Add(hover);button.Template=template;
            var menu=new ContextMenu{PlacementTarget=button,Placement=System.Windows.Controls.Primitives.PlacementMode.Top};
            MenuItem Option(string label,bool range){
                var item=new MenuItem{Header=label};item.Click+=async (_,_)=>{
                    var canvas=GraphExport.CanvasOf(group.DataContext);if(canvas==null)return;
                    button.IsEnabled=false;
                    try{
                        if(range){var area=await ArrangeRange.Pick(canvas);if(area is Rect box)await Arrange(canvas,box);}
                        else await Arrange(canvas);
                    }catch(Exception ex){MessageBox.Show(ex.GetBaseException().Message,"整理节点图");}
                    finally{button.IsEnabled=true;}
                };return item;
            }
            menu.Items.Add(Option("整理全部节点",false));menu.Items.Add(Option("选择整理范围",true));
            button.ContextMenu=menu;button.Click+=(_,_)=>menu.IsOpen=true;panel.Children.Add(button);
        }
    internal static ItemsControl NodeControl(object canvas)=>Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<ItemsControl>)
        .First(c=>c.IsVisible && ReferenceEquals(c.DataContext,canvas) &&
            c.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path=="vmDisplayNodes");
    internal static async Task Arrange(object canvas,Rect? area=null,IReadOnlySet<uint>? selected=null)
    {
        var control=NodeControl(canvas);
        var all=((IEnumerable)P(canvas,"vmNodes")).Cast<object>().ToArray();
        if(all.Length==0)return;
        var source=control.ItemsSource;
        bool expanded=!all.SequenceEqual(control.Items.Cast<object>(),ReferenceEqualityComparer.Instance);
        try{
            if(expanded)control.SetCurrentValue(ItemsControl.ItemsSourceProperty,all);
            control.UpdateLayout();
            await control.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
            Dictionary<uint,Node> nodes=[];
            Visual? nodePanel=null;
            for(int i=0;i<all.Length;i++){
                var vm=all[i];uint id=(uint)P(vm,"id");
                var element=(FrameworkElement?)control.ItemContainerGenerator.ContainerFromIndex(i)??throw new InvalidOperationException("节点布局未就绪");
                nodePanel=(Visual)VisualTreeHelper.GetParent(element);
                var rect=(Rect)P(vm,"Bounds");var box=rect;
                var visual=VisualTreeHelper.GetDescendantBounds(element);
                if(!visual.IsEmpty)box=element.TransformToAncestor(nodePanel).TransformBounds(visual);
                if(box.IsEmpty || !double.IsFinite(box.Width+box.Height+box.X+box.Y) || box.Width<=0 || box.Height<=0)
                    throw new InvalidOperationException($"节点 {id} 的尺寸不可用");
                var model=vm.GetType().GetField(EditorProfile.Get("nodeModelField"),Any)!.GetValue(vm)!;
                nodes.Add(id,new Node(id,model,rect,box){Layer=Convert.ToInt32(P(vm,"ZIndex"))});
            }
            foreach(var edge in (IEnumerable)P(canvas,"vmConnections")){
                var left=nodes[(uint)P(P(P(edge,"startAnchor"),"container"),"id")];
                var right=nodes[(uint)P(P(P(edge,"endAnchor"),"container"),"id")];
                if(left==right)continue;
                var start=(Point)P(edge,"start");var end=(Point)P(edge,"end");
                double offset=Math.Clamp(start.Y-left.Box.Y,0,left.Box.Height)-Math.Clamp(end.Y-right.Box.Y,0,right.Box.Height);
                int weight=Convert.ToInt32(P(edge,"connType"))==1?4:1;
                left.Links.Add((right,offset,true,weight));right.Links.Add((left,-offset,false,weight));
                left.PortHeights.Add(Math.Clamp(start.Y-left.Box.Y,0,left.Box.Height));
                right.PortHeights.Add(Math.Clamp(end.Y-right.Box.Y,0,right.Box.Height));
                double sx=Math.Clamp(start.X-left.Box.X,0,left.Box.Width),tx=Math.Clamp(end.X-right.Box.X,0,right.Box.Width);
                left.PortXs.Add((sx,tx));right.PortXs.Add((tx,sx));
            }
            foreach(var n in nodes.Values)n.VisibleLinks=n.Links.Count;
            IncludePinReferences(nodes);
            var movable=nodes.Values.Where(n=>(selected==null || selected.Contains(n.Id)) &&
                (area==null || area.Value.Contains(n.Box))).ToHashSet();
            if(movable.Count==0)return;

            // Free comments keep their coordinates; translate the plan only when an annotation would cover a node.
            var obstacles=((IEnumerable)P(canvas,"vmFreeComments")).Cast<object>().Select(o=>(Rect)P(o,"Bounds")).ToList();
            foreach(var layer in Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<ItemsControl>)
                .Where(c=>c.IsVisible && ReferenceEquals(c.DataContext,canvas) && c.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path=="vmDisplayFreeComments")){
                for(int i=0;i<layer.Items.Count;i++)if(layer.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement item &&
                    VisualTreeHelper.GetParent(item) is Visual parent && VisualTreeHelper.GetDescendantBounds(item) is {IsEmpty:false} local)
                    obstacles.Add(item.TransformToAncestor(parent).TransformBounds(local));
            }
            obstacles.AddRange(nodes.Values.Where(n=>!movable.Contains(n)).Select(n=>n.Box));
            Plan(movable,obstacles);
            var history=canvas.GetType().GetMethod(EditorProfile.Get("historyGetter"),Any)!.Invoke(canvas,null)??throw new InvalidOperationException("当前画布不可编辑");
            var begin=canvas.GetType().Assembly.GetType(EditorProfile.Get("historyScope"),true)!.GetMethod(EditorProfile.Get("beginNamedHistory"))!;
            var record=history.GetType().GetMethod(EditorProfile.Get("recordProperty"),Any)!;
            var changes=new List<(object Property,PropertyInfo Setter,double Before,double After)>();
            foreach(var node in movable){
                foreach(var (name,after) in new[]{("xPos",node.Original.X+(node.X-node.Box.X)),("yPos",node.Original.Y+(node.Y-node.Box.Y))}){
                    var prop=P(node.Model,name);var setter=prop.GetType().GetProperty("Value")!;
                    var before=(double)setter.GetValue(prop)!;
                    if(before!=after)changes.Add((prop,setter,before,after));
                }
            }
            if(changes.Count!=0){
                using var transaction=(IDisposable)begin.Invoke(null,[history,"整理节点图"])!;
                try{
                    foreach(var node in movable)foreach(string name in new[]{"xPos","yPos"})record.Invoke(history,[node.Model,P(node.Model,name)]);
                    foreach(var change in changes)change.Setter.SetValue(change.Property,change.After);
                }catch{foreach(var change in changes)change.Setter.SetValue(change.Property,change.Before);throw;}
            }
            control.UpdateLayout();
            var bounds=Rect.Empty;foreach(var n in movable)bounds.Union(new Rect(n.X,n.Y,n.Box.Width,n.Box.Height));
            if(area==null && selected==null)Fit(canvas,control,nodePanel!,bounds);
            EditorEvents.Log("layout","Arranged",$"{movable.Count}/{nodes.Count} nodes; {changes.Count} coordinates");
        }finally{if(expanded){control.SetCurrentValue(ItemsControl.ItemsSourceProperty,source);control.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();}}
    }
    private static IEnumerable<Node> Spatial(IEnumerable<Node> nodes)=>nodes.OrderBy(n=>n.Original.X).ThenBy(n=>n.Original.Y).ThenBy(n=>n.Layer);
    // Reverse finishing order of a DFS preserves all edges between strongly connected
    // components. Inside a cycle the canvas geometry chooses the feedback edge.
    private static List<List<Node>> Blocks(IEnumerable<Node> subset,bool whiteOnly)
    {
        var members=subset.ToHashSet();var done=new HashSet<Node>();var finish=new List<Node>();
        IEnumerable<Node> Near(Node n,bool forward)=>n.Links.Where(l=>l.Forward==forward && (!whiteOnly||l.Weight>1) && members.Contains(l.Other)).Select(l=>l.Other);
        foreach(var seed in Spatial(members)){
            var stack=new Stack<(Node Node,bool Leave)>();stack.Push((seed,false));
            while(stack.TryPop(out var job)){
                if(job.Leave){finish.Add(job.Node);continue;}
                if(!done.Add(job.Node))continue;
                stack.Push((job.Node,true));foreach(var n in Spatial(Near(job.Node,true)).Reverse())stack.Push((n,false));
            }
        }
        done.Clear();var result=new List<List<Node>>();
        for(int i=finish.Count-1;i>=0;i--){
            if(!done.Add(finish[i]))continue;
            var block=new List<Node>{finish[i]};
            for(int j=0;j<block.Count;j++)foreach(var n in Near(block[j],false))if(done.Add(n))block.Add(n);
            result.Add(block);
        }
        return result;
    }
    private static IEnumerable<Node> OrderCycle(List<Node> block)
    {
        if(block.Count==1)return block;
        var members=block.ToHashSet();
        var successors=block.ToDictionary(n=>n,_=>new HashSet<Node>());
        // Within a white cycle, follow execution from an entry (or the leftmost
        // node if the cycle is closed). Only feedback edges may point backwards.
        var order=new Dictionary<Node,int>();
        foreach(var main in Blocks(block,true)){
            var sub=main.ToHashSet();var seen=new HashSet<Node>();var finish=new List<Node>();
            var entries=Spatial(main).OrderByDescending(n=>n.Links.Any(l=>l.Weight>1&&!l.Forward&&!sub.Contains(l.Other)));
            foreach(var first in entries){
                var stack=new Stack<(Node Node,bool Exit)>();stack.Push((first,false));
                while(stack.TryPop(out var job)){
                    if(job.Exit){finish.Add(job.Node);continue;}
                    if(!seen.Add(job.Node))continue;
                    stack.Push((job.Node,true));
                    foreach(var child in Spatial(job.Node.Links.Where(l=>l.Weight>1&&l.Forward&&sub.Contains(l.Other)).Select(l=>l.Other)).Reverse())
                        stack.Push((child,false));
                }
            }
            foreach(var n in finish.AsEnumerable().Reverse())order[n]=order.Count;
        }
        foreach(var n in block)foreach(var l in n.Links)
            if(l.Weight>1 && l.Forward && members.Contains(l.Other) && order[n]<order[l.Other])successors[n].Add(l.Other);
        bool Reaches(Node from,Node to){
            var seen=new HashSet<Node>();var stack=new Stack<Node>();stack.Push(from);
            while(stack.TryPop(out var n)){
                if(n==to)return true;
                if(seen.Add(n))foreach(var next in successors[n])stack.Push(next);
            }
            return false;
        }
        foreach(var (n,target) in (from n in Spatial(block) from l in n.Links
            where l.Forward && l.Weight==1 && members.Contains(l.Other)
            orderby l.Other.Original.X<n.Original.X,l.Other.Original.X,l.Other.Original.Y
            select (n,l.Other)))
            if(!Reaches(target,n))successors[n].Add(target);
        var degree=block.ToDictionary(n=>n,_=>0);
        foreach(var targets in successors.Values)foreach(var n in targets)degree[n]++;
        var ready=new PriorityQueue<Node,(double,double)>();
        foreach(var n in block)if(degree[n]==0)ready.Enqueue(n,(n.Original.X,n.Original.Y));
        List<Node> result=[];
        while(ready.TryDequeue(out var n,out _)){
            result.Add(n);foreach(var next in successors[n])if(--degree[next]==0)ready.Enqueue(next,(next.Original.X,next.Original.Y));
        }
        return result;
    }
    // Place data producers with their first downstream execution node. Distances are
    // measured in world units at the ports, without introducing graph-wide columns.
    private static void LayoutComponent(List<Node> order,double spread)
    {
        var index=order.Select((node,i)=>(node,i)).ToDictionary(p=>p.node,p=>p.i);
        var owner=new Dictionary<Node,Node>();
        var pockets=new Dictionary<Node,List<Node>>();
        foreach(var n in order.AsEnumerable().Reverse()){
            var next=n.Links.Where(l=>l.Forward && index.TryGetValue(l.Other,out int i) && i>index[n])
                .Select(l=>l.Other).ToArray();
            var sink=n.Links.Any(l=>l.Weight>1) || next.Length==0 ? n :
                next.Select(to=>owner[to]).MinBy(o=>index[o])!;
            owner[n]=sink;
            if(!pockets.TryGetValue(sink,out var pocket))pockets[sink]=pocket=[];
            pocket.Add(n);
            if(n!=sink){
                n.X=next.Where(to=>owner[to]==sink).Min(to=>to.X-Gutter(n.Box,to.Box,spread))-n.Box.Width;
                n.Y=n.Links.Where(l=>l.Forward && owner.GetValueOrDefault(l.Other)==sink && index[l.Other]>index[n])
                    .Select(l=>l.Other.Y-l.Offset).Order().First();
            }
        }

        var heads=order.Where(n=>owner[n]==n).ToArray();
        var origins=new Dictionary<Node,double>();
        var children=heads.ToDictionary(n=>n,_=>new List<Node>());
        var parents=new Dictionary<Node,(Node Head,double Offset)>();
        foreach(var head in heads){
            double origin=-pockets[head].Min(p=>p.X);
            Node? parent=null;int priority=-1;double offset=0;
            foreach(var n in pockets[head]){
                foreach(var link in n.Links.Where(l=>!l.Forward && index.TryGetValue(l.Other,out int i) && i<index[n])){
                    var from=link.Other;var previous=owner[from];
                    if(previous==head || !origins.ContainsKey(previous))continue;
                    double gap=Gutter(from.Box,n.Box,spread);
                    origin=Math.Max(origin,from.X+from.Box.Width+gap-n.X);
                    if(link.Weight>1){
                        // Keep room for a short calculation between two execution
                        // cards. Long independent input chains can run below them.
                        double reserve=pockets[head].Max(p=>{
                            bool beside=p.Y-link.Offset<from.Box.Height && p.Y+p.Box.Height-link.Offset>-gap;
                            double span=beside?-p.X:Math.Max(0,-p.X-from.Box.Width-gap);
                            return Math.Min(Math.Sqrt(from.Box.Width*head.Box.Width)*(1+2/Math.Sqrt(pockets[head].Count)),span);
                        });
                        origin=Math.Max(origin,from.X+from.Box.Width+gap+reserve);
                    }
                    if(link.Weight>priority || (link.Weight==priority && index[previous]>index[parent!])){
                        parent=previous;priority=link.Weight;offset=-link.Offset;
                    }
                }
            }
            origins[head]=origin;
            foreach(var n in pockets[head])n.X+=origin;
            if(parent!=null){children[parent].Add(head);parents[head]=(parent,offset);}
        }

        // A fork gets distinct horizontal tracks. A single successor continues at
        // the height of its incoming execution pin, including through long data chains.
        var lanes=new Dictionary<Node,int>();int nextLane=0;
        var stack=new Stack<(Node Head,int Lane)>();
        foreach(var root in heads.Where(h=>!parents.ContainsKey(h)).Reverse())stack.Push((root,-1));
        while(stack.TryPop(out var entry)){
            var (head,inherited)=entry;
            int lane=inherited<0?nextLane++:inherited;lanes[head]=lane;
            head.Y=inherited>=0 && parents.TryGetValue(head,out var parent)?parent.Head.Y+parent.Offset:0;
            var branches=children[head].OrderBy(n=>parents[n].Offset).ThenBy(n=>n.Layer).ThenBy(n=>n.Original.Y).ThenBy(n=>n.Original.X).ToArray();
            for(int i=branches.Length-1;i>=0;i--)stack.Push((branches[i],i==0?lane:-1));
        }
        var tracks=order.GroupBy(n=>lanes[owner[n]]).OrderBy(g=>g.Key);
        double top=0;
        foreach(var track in tracks){
            var members=track.ToList();var fixedBoxes=new List<Rect>();
            foreach(var n in members.Where(n=>n==owner[n])){
                n.Y+=VerticalShift([n],fixedBoxes,0);fixedBoxes.Add(BoxAt(n));
            }
            var pinned=new HashSet<Node>();
            foreach(var n in members.AsEnumerable().Reverse().Where(n=>n!=owner[n])){
                if(!pinned.Add(n))continue;
                var exits=n.Links.Where(l=>l.Forward && owner.GetValueOrDefault(l.Other)==owner[n] && index[l.Other]>index[n])
                    .Select(l=>l.Other.Y-l.Offset).Order().ToArray();
                n.Y=exits.Length==0?owner[n].Y:exits[exits.Length/2];
                // Move an unbranched calculation together: a collision at one
                // card should never turn an entire input chain into stairs.
                List<Node> chain=[n];var current=n;
                while(true){
                    var inputs=current.Links.Where(l=>!l.Forward && l.Other!=owner[n] && owner.GetValueOrDefault(l.Other)==owner[n]
                        && index[l.Other]<index[current]).ToArray();
                    if(inputs.Length!=1)break;
                    var input=inputs[0];
                    if(input.Other.Links.Count(l=>l.Forward && owner.GetValueOrDefault(l.Other)==owner[n] && index[l.Other]>index[input.Other])!=1 || !pinned.Add(input.Other))break;
                    input.Other.Y=current.Y+input.Offset;
                    current=input.Other;chain.Add(current);
                }
                double shift=VerticalShift(chain,fixedBoxes,0);
                foreach(var p in chain){p.Y+=shift;fixedBoxes.Add(BoxAt(p));}
            }
            double dy=top-members.Min(n=>n.Y);
            foreach(var n in members)n.Y+=dy;
            top=members.Max(n=>n.Y+n.Box.Height)+members.Max(n=>Gutter(n.Box,n.Box,spread))*1.5;
        }
        foreach(var fork in heads.Reverse().Where(n=>children[n].Count>1)){
            var stem=new HashSet<Node>(pockets[fork]);var n=fork;
            while(parents.TryGetValue(n,out var up) && children[up.Head].Count==1){n=up.Head;stem.UnionWith(pockets[n]);}
            var ys=children[fork].Select(c=>c.Y-parents[c].Offset).Order().ToArray();
            double desired=(ys[0]+ys[^1])/2-fork.Y;
            double dy=VerticalShift(stem,order.Where(p=>!stem.Contains(p)).Select(BoxAt).ToList(),desired);
            foreach(var p in stem)p.Y+=dy;
        }
        double left=order.Min(n=>n.X), ymin=order.Min(n=>n.Y);
        foreach(var n in order){n.X-=left;n.Y-=ymin;}
    }
    private static Rect BoxAt(Node n)=>new(n.X,n.Y,n.Box.Width,n.Box.Height);
    private static double VerticalShift(IEnumerable<Node> members,List<Rect> occupied,double desired)
    {
        var blocked=from n in members from r in occupied
                    let pad=Gutter(n.Box,r)
                    where r.Right+pad>n.X && n.X+n.Box.Width+pad>r.Left
                    let low=r.Top-n.Box.Height-pad-n.Y orderby low select (Low:low,High:r.Bottom+pad-n.Y);
        double lo=double.NegativeInfinity,hi=lo;
        foreach(var interval in blocked){
            if(interval.Low>=hi){
                if(desired>lo && desired<hi)break;
                if(interval.Low>=desired)return desired;
                lo=interval.Low;hi=interval.High;
            }else hi=Math.Max(hi,interval.High);
        }
        if(desired<=lo || desired>=hi)return desired;
        return desired-lo<hi-desired?lo:hi;
    }
    internal static async Task Center(object canvas, Rect bounds)
    {
        var control = NodeControl(canvas);
        control.UpdateLayout();
        await control.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var panel = GraphPicture.Children<Panel>(control).FirstOrDefault(p => p.IsItemsHost)
            ?? throw new InvalidOperationException("画布未完成布局");
        Fit(canvas, control, panel, bounds);
        control.UpdateLayout();
        await control.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
    }

    private static void Fit(object canvas,FrameworkElement control,Visual panel,Rect world)
    {
        FrameworkElement? viewport=null;
        for(DependencyObject? d=control;d is FrameworkElement f;d=VisualTreeHelper.GetParent(d))
            if(f.ClipToBounds && f.ActualWidth>100 && f.ActualHeight>100){viewport=f;break;}
        if(viewport==null)return;
        var trans=P(canvas,"renderTransComp");
        Rect Visible()=>panel.TransformToAncestor(viewport).TransformBounds(world);
        var r=Visible();var factor=Math.Min((viewport.ActualWidth-48)/r.Width,(viewport.ActualHeight-100)/r.Height);
        var scale=100*Math.Abs(((Transform)P(trans,"renderTrans")).Value.M11);
        double percent=Math.Min(100,scale*factor);
        var rangeField=trans.GetType().GetField(EditorProfile.Get("zoomRange"),Any)!;
        var previous=rangeField.GetValue(trans)!;
        var min=previous.GetType().GetField(EditorProfile.Get("zoomMinimum"),Any)!;
        try{
            if(percent<(double)min.GetValue(previous)!){
                var range=rangeField.GetValue(trans)!;min.SetValue(range,percent);rangeField.SetValue(trans,range);
            }
            trans.GetType().GetMethod(EditorProfile.Get("setZoom"))!.Invoke(trans,[percent]);
        }finally{rangeField.SetValue(trans,previous);}
        viewport.UpdateLayout();r=Visible();
        trans.GetType().GetMethod(EditorProfile.Get("panBy"))!.Invoke(trans,[(viewport.ActualWidth-r.Width)/2-r.Left,(viewport.ActualHeight-60-r.Height)/2-r.Top]);
    }
}
