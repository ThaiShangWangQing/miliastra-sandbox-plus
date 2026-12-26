using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

internal static partial class CommentEditor
{
    private static string TextModel => EditorProfile.Get("textModel");
    internal static string FreeComment => EditorProfile.Get("freeComment");
    internal static string NodeComment => EditorProfile.Get("nodeComment");
    // Newer profile keys fall back to the tested version so an older deployed profile
    // next to the DLL cannot break comments after a partial update.
    internal static string Profile(string key,string fallback)
    {
        try{return EditorProfile.Get(key);}catch(Exception){return fallback;}
    }
    private static readonly DataTemplate Template=new(){VisualTree=new FrameworkElementFactory(typeof(CommentView))};
    internal static void Install()
    {
        EventManager.RegisterClassHandler(typeof(FrameworkElement),FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnLoaded),true);
        foreach(Window window in Application.Current.Windows) Visit(window);
    }
    private static void Visit(DependencyObject visual)
    {
        if(visual is FrameworkElement e) Attach(e);
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(visual);i++) Visit(VisualTreeHelper.GetChild(visual,i));
    }
    private static void OnLoaded(object sender,RoutedEventArgs e) { if(sender is FrameworkElement f) Attach(f); }
    private static void Attach(FrameworkElement e)
    {
        if(e is not ContentPresenter presenter || presenter.Content?.GetType().FullName!=TextModel ||
            presenter.ContentTemplate==Template || presenter.TemplatedParent is not ContentControl host ||
            (host.DataContext?.GetType().FullName!=FreeComment && host.DataContext?.GetType().FullName!=NodeComment)) return;
        host.SetCurrentValue(ContentControl.ContentTemplateProperty,Template);
        EditorEvents.Log("comment","Template",host.DataContext.GetType().Name);
    }
}

public sealed class CommentView : Border
{
    private static readonly DependencyProperty BodyProperty=DependencyProperty.Register("Body",typeof(string),
        typeof(CommentView),new PropertyMetadata("",(o,_)=>((CommentView)o).Render()));
    private static readonly DependencyProperty EditingProperty=DependencyProperty.Register("Editing",typeof(bool),
        typeof(CommentView),new PropertyMetadata(false,(o,e)=>{if((bool)e.NewValue)((CommentView)o).ScheduleEdit();}));
    // The frame is stored per comment and applied to that comment's own container.
    // Nothing here writes the model's static default size, so resizing one note never
    // changes the size of another note.

    // Paragraphs are separate TextBlocks so each one can carry its own alignment.
    private readonly StackPanel displayPanel=new(){HorizontalAlignment=HorizontalAlignment.Stretch,
        VerticalAlignment=VerticalAlignment.Top};
    private readonly Grid surface=new();
    private double frameWidth=double.NaN,frameHeight=double.NaN;
    private bool queued,editing,applying;
    private bool moving;
    private object? owner;
    private ContentControl? host;
    private FrameworkElement? itemRoot;
    private readonly List<FrameworkElement> frameChain=[];
    private Border? card;
    private bool resizing;
    private int resizeEdges;
    private Point resizeStart;
    private double resizeWidth,resizeHeight,resizeScale=1;
    private EventHandler? hostLayout;
    private string? anchor;
    private List<NoteRun>? current;
    private string lastPlain="";
    private double defaultSize=16;
    private double contentWidth=420;
    private string Plain=>NoteRun.Normalize((string?)GetValue(BodyProperty)??"");
    public CommentView()
    {
        Background=Brushes.Transparent;
        MinHeight=22;
        displayPanel.Margin=new Thickness(10,8,18,30);
        displayPanel.HorizontalAlignment=HorizontalAlignment.Stretch;
        displayPanel.VerticalAlignment=VerticalAlignment.Top;
        surface.Children.Add(displayPanel);
        Child=surface;
        Loaded+=(_,_)=>Initialize();
        Unloaded+=(_,_)=>Detach();

        DataContextChanged+=(_,_)=>{if(IsLoaded)Dispatcher.BeginInvoke(new Action(()=>{if(IsLoaded)Initialize();}));};
        MouseLeftButtonDown+=(_,e)=>{
            NoteImage.ClearSelection();
            if(e.ClickCount==2){e.Handled=true;ScheduleEdit();}
        };
        var menu=new ContextMenu();
        var edit=new MenuItem{Header="编辑富文本注释…"};
        edit.Click+=(_,_)=>ScheduleEdit();
        menu.Items.Add(edit);
        ContextMenu=menu;
    }
    // Resizing follows the native white card: the pointer near any edge or corner of that
    // card changes to the matching cursor and dragging resizes the card and its contents.
    private static int EdgesAt(FrameworkElement element,Point point)
    {
        const double band=6;
        int edges=0;
        if(point.X<=band) edges|=1;
        if(point.X>=element.ActualWidth-band) edges|=2;
        if(point.Y<=band) edges|=4;
        if(point.Y>=element.ActualHeight-band) edges|=8;
        return edges;
    }
    private static Cursor CursorFor(int edges)=>edges switch
    {
        1 or 2=>Cursors.SizeWE,
        4 or 8=>Cursors.SizeNS,
        1|4 or 2|8=>Cursors.SizeNWSE,
        1|8 or 2|4=>Cursors.SizeNESW,
        _=>Cursors.Arrow
    };
    private void HookCard(Border border)
    {
        if(ReferenceEquals(card,border))return;
        UnhookCard();
        card=border;
        card.MouseMove+=CardMouseMove;
        card.MouseLeave+=CardMouseLeave;
        card.PreviewMouseLeftButtonDown+=CardMouseDown;
        card.PreviewMouseLeftButtonUp+=CardMouseUp;
    }
    private void UnhookCard()
    {
        if(card==null)return;
        card.MouseMove-=CardMouseMove;
        card.MouseLeave-=CardMouseLeave;
        card.PreviewMouseLeftButtonDown-=CardMouseDown;
        card.PreviewMouseLeftButtonUp-=CardMouseUp;
        card=null;
    }
    private void CardMouseLeave(object sender,MouseEventArgs e)
    {
        if(!resizing && card!=null)card.Cursor=null;
    }
    private IInputElement InputRoot=>(IInputElement?)Window.GetWindow(card)??card!;
    private Visual VisualRoot=>(Visual?)Window.GetWindow(card)??card!;
    private static bool InsideHandle(object? source)
    {
        var current=source as DependencyObject;
        while(current!=null)
        {
            if(current is Thumb)return true;
            current=current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }
    private void CardMouseMove(object sender,MouseEventArgs e)
    {
        if(card==null || InsideHandle(e.OriginalSource))return;
        if(resizing)
        {
            var now=e.GetPosition(InputRoot);
            double dx=(now.X-resizeStart.X)/resizeScale,dy=(now.Y-resizeStart.Y)/resizeScale;
            double width=resizeWidth,height=resizeHeight;
            if((resizeEdges&2)!=0)width=resizeWidth+dx;
            if((resizeEdges&1)!=0)width=resizeWidth-dx;
            if((resizeEdges&8)!=0)height=resizeHeight+dy;
            if((resizeEdges&4)!=0)height=resizeHeight-dy;
            width=Math.Max(120,width);height=Math.Max(60,height);
            ApplyFrame(width,height,false);
            e.Handled=true;
            return;
        }
        int edges=EdgesAt(card,e.GetPosition(card));
        card.Cursor=edges==0?null:CursorFor(edges);
    }
    private void CardMouseDown(object sender,MouseButtonEventArgs e)
    {
        if(card==null || InsideHandle(e.OriginalSource))return;
        int edges=EdgesAt(card,e.GetPosition(card));
        if(edges==0)return;
        if(double.IsNaN(frameWidth)||frameWidth<=0)CaptureFrame();
        resizeEdges=edges;
        resizeStart=e.GetPosition(InputRoot);
        resizeWidth=frameWidth;resizeHeight=frameHeight;
        var transform=card.TransformToAncestor(VisualRoot);
        var origin=transform.Transform(new Point(0,0));
        var unit=transform.Transform(new Point(1,0));
        resizeScale=Math.Max(0.05,Math.Abs(unit.X-origin.X));
        resizing=true;
        card.CaptureMouse();
        e.Handled=true;
    }
    private void CardMouseUp(object sender,MouseButtonEventArgs e)
    {
        if(!resizing)return;
        resizing=false;
        card?.ReleaseMouseCapture();
        double beforeWidth=resizeWidth,beforeHeight=resizeHeight;
        if(!double.IsNaN(frameWidth))
        {
            ApplyFrame(frameWidth,frameHeight,true);
            if(owner!=null && anchor!=null)
                CommentHistory.Commit(owner,anchor,this,beforeWidth,beforeHeight,frameWidth,frameHeight);
            // Reflow paragraphs at the new width so alignment and long words fit.
            Render();
        }
        e.Handled=true;
    }
    private void CaptureFrame()
    {
        frameWidth=itemRoot?.ActualWidth>0?itemRoot.ActualWidth:host?.ActualWidth>0?host.ActualWidth:Math.Max(100,displayPanel.ActualWidth+10);
        frameHeight=itemRoot?.ActualHeight>0?itemRoot.ActualHeight:host?.ActualHeight>0?host.ActualHeight:Math.Max(60,displayPanel.ActualHeight+10);
    }
    private void ApplyFrame(double width,double height,bool persist)
    {
        width=Math.Max(120,width);
        // Let the text wrap to the real content width instead of a guessed one, and keep
        // the card tall enough for the wrapped content so nothing is cut off.
        var margin=displayPanel.Margin;
        contentWidth=Math.Max(80,width-60-margin.Left-margin.Right);
        displayPanel.Width=contentWidth;
        displayPanel.Measure(new Size(contentWidth,double.PositiveInfinity));
        height=Math.Max(Math.Max(60,height),displayPanel.DesiredSize.Height+margin.Top+margin.Bottom);
        frameWidth=width;frameHeight=height;
        // The note view stretches inside the native card; the card itself carries the
        // frame size, so the inner text can never be wider than its padded area.
        SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
        SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        ClearValue(FrameworkElement.WidthProperty);
        ClearValue(FrameworkElement.HeightProperty);
        SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Stretch);
        SetCurrentValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Stretch);
        if(host!=null)
        {
            AllowOverflow(host);
            // The host sits inside the card's padded DockPanel. Let it stretch to the
            // padded area instead of forcing the outer frame width, which overflowed and
            // clipped the text at the DockPanel's old 300px MaxWidth.
            host.SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
            host.SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
            host.ClearValue(FrameworkElement.WidthProperty);
            host.ClearValue(FrameworkElement.HeightProperty);
            host.SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Stretch);
            host.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Stretch);
        }
        AllowItemFrame(width,height);
        // Some graph canvas layouts only re-measure on pan/zoom. Ask for a pass so the new
        // frame is visible immediately after the note is opened.
        Dispatcher.BeginInvoke(DispatcherPriority.Render,new Action(()=>{
            if(itemRoot==null)return;
            itemRoot.InvalidateMeasure();itemRoot.InvalidateArrange();
            InvalidateMeasure();InvalidateArrange();
            itemRoot.UpdateLayout();
        }));
        if(persist && anchor!=null)
            try{NoteStyles.SaveFrame(anchor,width,height);}
            catch(Exception ex){EditorEvents.Log("comment","FrameSaveFailed",ex.Message);}
    }
    // The editor re-applies the shared model bounds to the item container during layout.
    // Re-assert this note's own frame afterwards so comments never share a size.
    private void EnforceHostFrame()
    {
        if(applying || double.IsNaN(frameWidth) || double.IsNaN(frameHeight))return;
        var check=itemRoot??host;
        if(check==null)return;
        if(Math.Abs(check.Width-frameWidth)<0.5 && Math.Abs(check.Height-frameHeight)<0.5)return;
        ApplyFrame(frameWidth,frameHeight,false);
    }
    private static void AllowOverflow(DependencyObject start)
    {
        // The native item is clipped to the shared 100x200 bounds. Overflow stays visible
        // and hit-testable once this note and its wrappers stop clipping.
        DependencyObject? current=start;
        for(int i=0;i<3 && current!=null;i++,current=VisualTreeHelper.GetParent(current))
            if(current is FrameworkElement element) element.SetCurrentValue(FrameworkElement.ClipToBoundsProperty,false);
    }
    // Collects the native wrappers between the text host and the item canvas. The white
    // comment chrome lives there, so those elements have to follow the note's frame too.
    private void BuildFrameChain()
    {
        frameChain.Clear();
        itemRoot=host;
        if(host==null)return;
        for(DependencyObject? d=VisualTreeHelper.GetParent(host);d!=null;d=VisualTreeHelper.GetParent(d))
        {
            if(d is Canvas or ItemsPresenter) break;
            if(d is FrameworkElement element)
            {
                frameChain.Add(element);
                itemRoot=element;
            }
        }
        frameChain.Insert(0,host);
        var white=frameChain.OfType<Border>().LastOrDefault();
        if(white!=null)HookCard(white);
        AllowOverflow(itemRoot??host);
    }
    // Only the outer item and the white card are resized. The inner DockPanel keeps the
    // native bottom row with the edit/delete buttons, so those icons stay visible.
    private IEnumerable<FrameworkElement> FrameTargets()
    {
        if(itemRoot!=null) yield return itemRoot;
        if(card!=null && !ReferenceEquals(card,itemRoot)) yield return card;
        if(itemRoot==null && card==null && host!=null) yield return host;
    }
    private void AllowItemFrame(double width,double height)
    {
        if(frameChain.Count==0)BuildFrameChain();
        applying=true;
        try
        {
            // Every wrapper between the text host and the canvas may carry the native
            // 300x... limit. Clear all of them so the inner card area matches the frame.
            foreach(var element in frameChain)
            {
                element.SetCurrentValue(FrameworkElement.MaxWidthProperty,double.PositiveInfinity);
                element.SetCurrentValue(FrameworkElement.MaxHeightProperty,double.PositiveInfinity);
            }
            foreach(var element in FrameTargets())
            {
                element.SetCurrentValue(FrameworkElement.MaxWidthProperty,double.PositiveInfinity);
                element.SetCurrentValue(FrameworkElement.MaxHeightProperty,double.PositiveInfinity);
                element.SetCurrentValue(FrameworkElement.MinWidthProperty,width);
                element.SetCurrentValue(FrameworkElement.MinHeightProperty,height);
                element.SetCurrentValue(FrameworkElement.WidthProperty,width);
                element.SetCurrentValue(FrameworkElement.HeightProperty,height);
            }
        }
        finally { applying=false; }
    }
    private void OnImageResized(NoteRun before,NoteRun after)
    {
        if(current==null||anchor==null)return;
        int index=current.IndexOf(before);
        if(index<0)return;
        var beforeRuns=current.ToList();
        current[index]=after;
        var afterRuns=current.ToList();
        try{NoteStyles.Save(anchor,current);}catch(Exception ex){EditorEvents.Log("comment","ImageSaveFailed",ex.Message);}
        if(owner!=null)
            CommentHistory.Commit(owner,anchor,this,0,0,0,0,"调整图片尺寸",null,beforeRuns,afterRuns);
        // Growing the media past the card width also grows the note, instead of clamping
        // it back to a minimum during the next layout pass.
        if(after.ImageWidth is >0 && after.ImageWidth.Value+12>contentWidth)
        {
            ApplyFrame(Math.Max(frameWidth,after.ImageWidth.Value+88),frameHeight,true);
            Render();
        }
    }
    private void Initialize()
    {
        Detach();
        for(DependencyObject? d=VisualTreeHelper.GetParent(this);d!=null;d=VisualTreeHelper.GetParent(d))
        {
            if(d is not FrameworkElement f)continue;
            var data=f.DataContext;
            if(data?.GetType().FullName==CommentEditor.FreeComment || data?.GetType().FullName==CommentEditor.NodeComment)
            {
                owner??=data;
                if(f is ContentControl control)host=control;
            }
            else if(owner!=null && f is ContentControl container)
            {
                // The item wrapper can bind a different DataContext than the comment model.
                host??=container;
            }
            if(host!=null)break;
        }
        BuildFrameChain();
        if(owner==null)return;
        // A ContentControl's template root reports the owning ContentControl here even when
        // the item wrapper uses a different DataContext than the comment model.
        host??=TemplatedParent as ContentControl;
        if(host!=null && hostLayout==null)
        {
            hostLayout=(_,_)=>EnforceHostFrame();
            host.LayoutUpdated+=hostLayout;
            BuildFrameChain();
        }
        SetBinding(BodyProperty,new Binding("text"){Mode=BindingMode.OneWay});
        SetBinding(EditingProperty,new Binding("isEditing"){Mode=BindingMode.OneWay});
        anchor=Anchor();
        if(owner is INotifyPropertyChanged observable)
            PropertyChangedEventManager.AddHandler(observable,OnMoved,string.Empty);
        NoteImage.Resized+=OnImageResized;
        Render();
    }
    private void Detach()
    {
        MoveStyle();
        UnhookCard();
        resizing=false;
        NoteImage.Resized-=OnImageResized;
        if(owner is INotifyPropertyChanged observable)
            PropertyChangedEventManager.RemoveHandler(observable,OnMoved,string.Empty);
        if(host!=null)
        {
            if(hostLayout!=null) host.LayoutUpdated-=hostLayout;
            hostLayout=null;
            host.SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
            host.SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
            host.ClearValue(FrameworkElement.WidthProperty);
            host.ClearValue(FrameworkElement.HeightProperty);
        }
        foreach(var element in frameChain)
        {
            element.ClearValue(FrameworkElement.WidthProperty);
            element.ClearValue(FrameworkElement.HeightProperty);
            element.SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
            element.SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        }
        frameChain.Clear();itemRoot=null;
        frameWidth=frameHeight=double.NaN;
        ClearValue(FrameworkElement.WidthProperty);
        ClearValue(FrameworkElement.HeightProperty);
        SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
        SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        owner=null;anchor=null;host=null;
        BindingOperations.ClearBinding(this,BodyProperty);
        BindingOperations.ClearBinding(this,EditingProperty);
        displayPanel.Children.Clear();
        current=null;lastPlain="";
    }
    private static object? ParentModel(object model,string name)
    {
        var assembly=model.GetType().Assembly;
        var type=assembly.GetType(name);
        var method=model.GetType().GetMethod(EditorProfile.Get("ancestor"),BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
        return type==null || method==null?null:method.MakeGenericMethod(type).Invoke(model,null);
    }
    private string? Anchor()
    {
        if(owner==null)return null;
        var canvas=ParentModel(owner,EditorProfile.Get("canvas"));
        var graph=CommentGraph(canvas);
        if(graph==null)return null;
        if(owner.GetType().FullName==CommentEditor.FreeComment)
            return CommentKey(graph, null, (double)EditorCommands.Property(owner, "xPos"), (double)EditorCommands.Property(owner,"yPos"));
        var node=ParentModel(owner,EditorProfile.Get("node"));
        return node==null?null:CommentKey(graph, (uint)node.GetType().GetProperty("id")!.GetValue(node)!);
    }
    internal static object? CommentGraph(object? canvas)
    {
        // A compound editor allocates a fresh 21004 draft key for each tab. Anchor its
        // rich text to the 21002 implementation so reopening in a different order is safe.
        if(canvas != null && canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"),EditorCommands.Instance)?.GetValue(canvas)!=null)
        {
            var tab=ParentModel(canvas,EditorProfile.Get("compoundTab"));
            var source=tab==null ? null : EditorCommands.Call(tab,EditorProfile.Get("sourceCompound"));
            if(source!=null && EditorCommands.Call(source,EditorProfile.Get("compoundImplementation")) is {} impl)
                return impl;
        }
        return EditorProfile.Graph(canvas);
    }
    internal static string CommentKey(object graph, uint? nodeId, double x = 0, double y = 0)
    {
        var prefix=graph.GetType().GetProperty("resourceItemTextType")?.GetValue(graph)+"/"+
            graph.GetType().GetProperty("resourceItemTextGuid")?.GetValue(graph);
        if (nodeId != null) return prefix+"/node/"+nodeId;
        return $"{prefix}/free/{BitConverter.SingleToInt32Bits((float)x):X8}/{BitConverter.SingleToInt32Bits((float)y):X8}";
    }

    internal void RefreshComment()
    {
        GetBindingExpression(BodyProperty)?.UpdateTarget();
        Render();
    }
    private void OnMoved(object? sender,PropertyChangedEventArgs args)
    {
        if(args.PropertyName is not ("xPos" or "yPos") || current==null || anchor==null || moving)return;
        moving=true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(MoveStyle));
    }
    private void MoveStyle()
    {
        if(!moving)return;
        moving=false;
        if(anchor==null || current==null)return;
        var next=Anchor();
        if(next==null || next==anchor)return;
        var old=anchor;
        try { NoteStyles.Move(old,next,current); } catch(Exception ex){EditorEvents.Log("comment","StyleMoveFailed",ex.Message);}
        // The frame is stored under its own key, so moving a comment must move it too.
        try { NoteStyles.MoveFrame(old,next); } catch(Exception ex){EditorEvents.Log("comment","FrameMoveFailed",ex.Message);}
        anchor=next;
    }
    private void Render()
    {
        var previous=current;
        var previousPlain=lastPlain;
        var loaded=anchor==null?null:NoteStyles.Read(anchor,Plain);
        // A native undo changes the text without going through our dialog. Keep the runs
        // that were visible for the old text so returning to that text restores formatting.
        if(anchor!=null && previous!=null && previousPlain.Length>0 && previousPlain!=Plain)
            try{NoteStyles.SaveVersion(anchor,previousPlain,previous);}catch(Exception ex){EditorEvents.Log("comment","VersionSaveFailed",ex.Message);}
        lastPlain=Plain;
        current=loaded??[new NoteRun(Plain)];
        defaultSize=current.Select(r=>r.Size).FirstOrDefault(s=>s is>=1)??16;
        var saved=anchor==null?null:NoteStyles.ReadFrame(anchor);
        if(saved is {} preset)contentWidth=Math.Max(80,preset.Width-88);
        BuildParagraphs(current);
        double pictureWidth=0;
        foreach(var inline in AllInlines())
            if(inline is InlineUIContainer {Tag:NoteRun run})
                pictureWidth=Math.Max(pictureWidth,run.ImageWidth??0);
        if(saved is {} frame)
        {
            // A saved frame wins unless the picture no longer fits. Growing only this note
            // keeps the image visible without forcing every note to share one size.
            double chrome=displayPanel.Margin.Left+displayPanel.Margin.Right;
            double width=Math.Max(frame.Width,pictureWidth>0?Math.Min(pictureWidth,600)+chrome:0);
            ApplyFrame(width,frame.Height,false);
            return;
        }
        if(pictureWidth>0)
        {
            // Without an explicit frame, size the note to the picture on first display.
            double chrome=displayPanel.Margin.Left+displayPanel.Margin.Right;
            double autoWidth=Math.Min(pictureWidth,600)+chrome;
            ApplyFrame(autoWidth,60,false);
            return;
        }
        foreach(var element in frameChain)
        {
            element.ClearValue(FrameworkElement.WidthProperty);
            element.ClearValue(FrameworkElement.HeightProperty);
            element.SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
            element.SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        }
        frameWidth=frameHeight=double.NaN;
        ClearValue(FrameworkElement.WidthProperty);
        ClearValue(FrameworkElement.HeightProperty);
        SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
        SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        if(host==null)return;
        host.SetCurrentValue(FrameworkElement.MinWidthProperty,0d);
        host.SetCurrentValue(FrameworkElement.MinHeightProperty,0d);
        host.ClearValue(FrameworkElement.WidthProperty);
        host.ClearValue(FrameworkElement.HeightProperty);
    }
    private IEnumerable<Inline> AllInlines()
    {
        foreach(TextBlock block in displayPanel.Children)
            foreach(var inline in block.Inlines) yield return inline;
    }
    // Inline images live inside a TextBlock; hit-testing the paragraph directly is more
    // reliable than relying on the image child to receive the mouse event.
    private static void BlockMouseMove(object sender,MouseEventArgs e)
    {
        if(sender is not TextBlock block)return;
        if(NoteImage.HitTest(block,e.GetPosition(block)) is {} frame)frame.SelectFromOutside();
    }
    private static void BlockMouseDown(object sender,MouseButtonEventArgs e)
    {
        if(sender is not TextBlock block)return;
        if(NoteImage.HitTest(block,e.GetPosition(block)) is {} frame)
        {
            frame.SelectFromOutside();
            e.Handled=true;
        }
    }
    private static TextAlignment ParseAlign(string? value)=>
        Enum.TryParse<TextAlignment>(value,true,out var alignment)?alignment:TextAlignment.Left;
    // WPF Wrap breaks at spaces but not inside one long word. Numbers, URLs and code are
    // split into display-only lines that fit the current card width.
    private IEnumerable<string> Chunks(string text,double fontSize)
    {
        if(text.Length<=4 || text.Any(char.IsWhiteSpace)){yield return text;yield break;}
        double limit=Math.Max(20,contentWidth);
        var line=new System.Text.StringBuilder();
        double used=0;
        foreach(char c in text)
        {
            double width=(c>0x2E7F?1.0:0.58)*Math.Max(6,fontSize);
            if(used+width>limit && line.Length>0){yield return line.ToString();line.Clear();used=0;}
            line.Append(c);used+=width;
        }
        if(line.Length>0)yield return line.ToString();
    }
    // Stored runs are a flat stream; alignment markers and newlines split them into the
    // paragraph TextBlocks shown on the card.
    private void BuildParagraphs(List<NoteRun> runs)
    {
        displayPanel.Children.Clear();
        var group=new List<NoteRun>();
        var alignment=TextAlignment.Left;
        void Flush()
        {
            var block=new TextBlock{TextWrapping=TextWrapping.Wrap,TextTrimming=TextTrimming.None,
                TextAlignment=alignment,Foreground=Brushes.Black,Width=contentWidth,
                HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,
                Margin=new Thickness(0)};
            foreach(var run in group)block.Inlines.Add(run.Inline(block));
            if(block.Inlines.Count==0)block.Inlines.Add(new Run("\u200B"));
            block.MouseMove+=BlockMouseMove;
            block.MouseLeftButtonDown+=BlockMouseDown;
            displayPanel.Children.Add(block);
            group.Clear();
            alignment=TextAlignment.Left;
        }
        foreach(var run in runs)
        {
            if(run.Align!=null && run.Text.Length==0 && run.Href==null && run.ImageData==null)
            {
                alignment=ParseAlign(run.Align);
                continue;
            }
            if(run.ImageData!=null || run.VideoPath!=null){group.Add(run);continue;}
            var parts=NoteRun.Normalize(run.Text).Split('\n');
            for(int i=0;i<parts.Length;i++)
            {
                if(i>0)Flush();
                if(parts[i].Length>0)
                {
                    var chunks=Chunks(parts[i],run.Size??defaultSize).ToList();
                    for(int c=0;c<chunks.Count;c++)
                    {
                        if(c>0)Flush();
                        group.Add(run with {Text=chunks[c],Align=null});
                    }
                }
            }
        }
        Flush();
    }
    private void ScheduleEdit()
    {
        if(queued || editing)return;
        queued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
            queued=false;
            if(!IsLoaded || editing || DataContext==null)return;
            editing=true;
            var vm=DataContext;
            try
            {
                var before=current??[new NoteRun(Plain)];
                var dialog=new NoteDialog(before,defaultSize){Owner=Window.GetWindow(this)};
                if(dialog.ShowDialog()!=true)return;
                var edits=dialog.PendingEdits(before);
                if(edits.Count==0)return;
                var runs=edits[^1].After;
                var text=NoteRun.NativeText(runs);
                var key=Anchor()??throw new InvalidOperationException("无法确定当前注释所属的图");
                // Each toolbar operation is replayed as its own native history step. The
                // sidecar is written first so the redraw triggered by a text change sees the
                // matching rich runs instead of falling back to plain text.
                foreach(var edit in edits)
                {
                    NoteStyles.Save(key,edit.After);
                    var beforeText=NoteRun.NativeText(edit.Before);
                    var afterText=NoteRun.NativeText(edit.After);
                    CommentHistory.Commit(vm,key,this,0,0,0,0,edit.Name,
                        afterText==beforeText?null:afterText,edit.Before,edit.After);
                }
                NoteStyles.Save(key,runs);
                if(NoteRun.Normalize(vm.GetType().GetProperty("text")!.GetValue(vm)?.ToString()??"")!=text)
                    throw new InvalidOperationException("编辑器没有接受注释正文");
                anchor=key;
                GetBindingExpression(BodyProperty)?.UpdateTarget();
                Render();
                EditorEvents.Log("comment","Saved",$"steps={edits.Count}; lines={text.Count(c=>c=='\n')+1},runs={runs.Count}");
            }
            catch(Exception ex){EditorEvents.Log("comment","Error",ex.GetBaseException().Message);MessageBox.Show(ex.GetBaseException().Message,"注释编辑");}
            finally { vm.GetType().GetProperty("isEditing")?.SetValue(vm,false);editing=false; }
        }));
    }
    internal string? CurrentAnchor=>anchor;
    internal void ApplyRestoredFrame(double width,double height)=>ApplyFrame(width,height,true);
    internal void ApplyRestoredRuns(List<NoteRun> runs)
    {
        current=runs;
        try{if(anchor!=null)NoteStyles.Save(anchor,runs);}catch(Exception ex){EditorEvents.Log("comment","RestoreSaveFailed",ex.GetBaseException().Message);}
        Render();
    }
}

// The native editor owns text transactions. Only sidecar-only changes need a
// named transaction from the extension. Match both to the native step on undo.
internal static class CommentHistory
{
    private static readonly BindingFlags Any=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    private sealed record Entry(string Anchor,WeakReference<CommentView> View,
        double BeforeWidth,double BeforeHeight,double AfterWidth,double AfterHeight,
        List<NoteRun>? BeforeRuns,List<NoteRun>? AfterRuns);
    private sealed class State
    {
        public WeakReference<Action>? Installed;
        // A native list node leaves the chain when trimmed or when its redo
        // branch is replaced. Its side data must then be collectible too.
        public readonly ConditionalWeakTable<object,Entry> Entries=new();
        public readonly ConditionalWeakTable<object,IChange> RemoteEntries=new();
        public required FieldInfo Cursor;
        public int Last;
        public bool Inside;
    }
    // Weak keys: closing a graph must be able to release its native history and our sidecar
    // entries. A strong dictionary here would keep every closed graph alive.
    private static readonly ConditionalWeakTable<object,State> States=new();

    internal interface IChange { void Restore(bool undo); }
    internal sealed record CommentChange(string Key, List<NoteRun>? Before, List<NoteRun>? After,
        (double Width, double Height)? BeforeSize, (double Width, double Height)? AfterSize) : IChange
    {
        public void Restore(bool undo)
        {
            NoteStyles.SetComment(Key, undo ? Before : After, undo ? BeforeSize : AfterSize);
            foreach (var view in Application.Current.Windows.Cast<Window>().SelectMany(GraphPicture.Children<CommentView>)
                .Where(v => v.IsLoaded && v.CurrentAnchor == Key).ToArray())
                view.RefreshComment();
        }
    }

    internal static void CommitRemote(object history, string name, IChange change, Action edit)
    {
        var state = StateFor(history);
        if (state.Inside) throw new InvalidOperationException("正在处理注释历史记录");
        var before = Index(history);
        state.Inside = true;
        try
        {
            var scope = history.GetType().Assembly.GetType(EditorProfile.Get("historyScope"), true)!;
            var begin = scope.GetMethod(EditorProfile.Get("beginNamedHistory"))!;
            try
            {
                change.Restore(false);
                using (var transaction = (IDisposable)begin.Invoke(null, [history, name])!) edit();
                var index = Index(history);
                if (index != before + 1) throw new InvalidOperationException("编辑器没有记录变更");
                var step = state.Cursor.GetValue(history) ?? throw new InvalidOperationException("找不到历史记录");
                state.RemoteEntries.AddOrUpdate(step,change);
                state.Last = index;
            }
            catch
            {
                if (Index(history) == before + 1) EditorCommands.Call(history, "Undo");
                change.Restore(true);
                throw;
            }
        }
        finally { state.Inside = false; }
    }

    internal static void Commit(object owner,string anchor,CommentView view,
        double beforeWidth,double beforeHeight,double afterWidth,double afterHeight,
        string name="调整注释尺寸",string? newText=null,
        List<NoteRun>? beforeRuns=null,List<NoteRun>? afterRuns=null)
    {
        try
        {
            var canvas=CanvasOf(owner);
            var history=canvas?.GetType().GetMethod(EditorProfile.Get("historyGetter"),Any)?.Invoke(canvas,null);
            if(history==null)return;
            var state=StateFor(history);
            if(state.Inside)throw new InvalidOperationException("正在处理注释历史记录");
            // Count includes the redo branch. Replacing it can reduce Count even
            // though exactly one new step was recorded.
            int before=Index(history);
            state.Inside=true;
            try
            {
                if(newText!=null)
                {
                    // finishText opens and disposes its own snapshot. Wrapping it
                    // in beginNamedHistory creates a nested, orphaned snapshot.
                    owner.GetType().GetProperty("text")!.SetValue(owner,newText);
                    EditorCommands.Call(owner,EditorProfile.Get("finishText"));
                }
                else
                {
                    // Recording the property already adds a native undo operation.
                    // Leave text (including links) and canvas coordinates untouched.
                    var textModel=owner.GetType().GetProperty("vmText")?.GetValue(owner)??owner;
                    var record=EditorCommands.Call(textModel,EditorProfile.Get("commentRecord"))
                        ??throw new InvalidOperationException("当前注释的内容模型尚未初始化");
                    var wrapper=EditorCommands.Call(record,EditorProfile.Get("commentText"));
                    var scope=history.GetType().Assembly.GetType(EditorProfile.Get("historyScope"),true)!;
                    var begin=scope.GetMethod(EditorProfile.Get("beginNamedHistory"))!;
                    using var transaction=(IDisposable)begin.Invoke(null,[history,name])!;
                    EditorCommands.Call(history,EditorProfile.Get("recordProperty"),record,wrapper);
                }
            }
            finally { state.Inside=false; }
            int index=Index(history);
            if(index!=before+1)throw new InvalidOperationException("编辑器没有记录单独的注释变更");
            var step=state.Cursor.GetValue(history)??throw new InvalidOperationException("找不到历史记录");
            if(newText!=null)RenameLast(history,name);
            state.Entries.AddOrUpdate(step,new Entry(anchor,new WeakReference<CommentView>(view),
                beforeWidth,beforeHeight,afterWidth,afterHeight,beforeRuns,afterRuns));
            state.Last=index;
            EditorEvents.Log("comment","HistoryCommit",$"{name}: slot={index}; index={index}; steps={Count(history)}; before={before}");
        }
        catch(Exception ex){EditorEvents.Log("comment","HistoryCommitFailed",ex.GetBaseException().Message);}
    }

    // The history step is created with the native default title; replace it with the
    // user-facing operation name so the undo list reflects what was actually done.
    private static void RenameLast(object history,string name)
    {
        try
        {
            var list=history.GetType().GetField(EditorProfile.Get("historyEntries"),Any)?.GetValue(history);
            var node=list?.GetType().GetProperty("Last")?.GetValue(list);
            var value=node?.GetType().GetProperty("Value")?.GetValue(node);
            if(value==null)return;
            var wrapper=value.GetType().GetProperty("name")?.GetValue(value);
            var text=wrapper?.GetType().GetProperty("Value");
            if(text?.CanWrite==true)text.SetValue(wrapper,name);
        }
        catch(Exception ex){EditorEvents.Log("comment","RenameStepFailed",ex.GetBaseException().Message);}
    }

    private static object? CanvasOf(object model)
    {
        var type=model.GetType().Assembly.GetType(EditorProfile.Get("canvas"));
        var method=model.GetType().GetMethod(EditorProfile.Get("ancestor"),Any);
        return type==null || method==null?null:method.MakeGenericMethod(type).Invoke(model,null);
    }
    private static readonly object Gate=new();
    private static State StateFor(object history)
    {
        lock (Gate)
        {
            var field=history.GetType().GetField(EditorProfile.Get("historyCallback"),Any)
                ?? history.GetType().GetFields(Any).Single(f=>f.FieldType==typeof(Action) && !f.IsStatic);
            var previous=field.GetValue(history) as Action;
            if (States.TryGetValue(history,out var found) &&
                found.Installed?.TryGetTarget(out var callback)==true &&
                previous?.GetInvocationList().Contains(callback)==true)return found;
            // In 7.3 the index is a change counter, not a position after
            // the first eviction. The sole LinkedListNode field is the cursor.
            var cursor=history.GetType().GetFields(Any).Single(f=>!f.IsStatic &&
                f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition()==typeof(LinkedListNode<>));
            var state=new State{Last=Index(history),Cursor=cursor};
            // Native recycling nulls the callback. Retain the previous handlers
            // only for the lifetime of the active delegate, not the pooled history.
            Action handler=()=>{
                previous?.Invoke();
                if(state.Inside)return;
                state.Inside=true;
                try
                {
                    int now=Index(history);
                    int last=state.Last;
                    state.Last=now;
                    if(now!=last) ApplyRange(history,state,last,now);
                }
                catch(Exception ex){EditorEvents.Log("comment","HistoryApplyFailed",ex.GetBaseException().Message);}
                finally { state.Inside=false; }
            };
            field.SetValue(history,handler);
            state.Installed=new WeakReference<Action>(handler);
            States.AddOrUpdate(history,state);
            return state;
        }
    }
    private static void ApplyRange(object history,State state,int last,int now)
    {
        static object? Link(object node,string key)=>node.GetType().GetProperty(key,Any)?.GetValue(node);
        object? cursor=state.Cursor.GetValue(history);
        bool undo=now<last;
        if(undo)
        {
            // Undo already moved the native cursor one node to the left.
            var list=history.GetType().GetField(EditorProfile.Get("historyEntries"),Any)?.GetValue(history);
            cursor=cursor!=null ? Link(cursor,"Next") : list==null ? null : Link(list,"First");
        }
        int count=Math.Min(Count(history),Math.Abs(now-last));
        if(cursor==null || count==0)return;
        if(count==1){Apply(state,cursor,undo?last:now,undo);return;}
        var steps=new Stack<object>(count);
        for(int i=0;i<count && cursor!=null;i++)
        {
            steps.Push(cursor);
            cursor=Link(cursor,undo?"Next":"Previous");
        }
        while(steps.TryPop(out var step))
        {
            Apply(state,step,undo?last:last+1,undo);
            last+=undo?-1:1;
        }
    }
    private static void Apply(State state,object step,int index,bool undo)
    {
        if(state.RemoteEntries.TryGetValue(step,out var change))
        {
            change.Restore(undo);
            return;
        }
        if(!state.Entries.TryGetValue(step,out var entry))return;
        if(entry.BeforeRuns!=null && entry.AfterRuns!=null)
        {
            var runs=undo?entry.BeforeRuns:entry.AfterRuns;
            if(entry.View.TryGetTarget(out var target) && target.IsLoaded)
            {
                target.ApplyRestoredRuns(runs);
                EditorEvents.Log("comment","HistoryApply",$"index={index}; undo={undo}; runs={runs.Count}");
            }
            else NoteStyles.Save(entry.Anchor,runs);
            return;
        }
        double width=undo?entry.BeforeWidth:entry.AfterWidth;
        double height=undo?entry.BeforeHeight:entry.AfterHeight;
        if(entry.View.TryGetTarget(out var view) && view.IsLoaded)
        {
            view.ApplyRestoredFrame(width,height);
            EditorEvents.Log("comment","HistoryApply",$"index={index}; undo={undo}; size={width:0}x{height:0}");
            return;
        }
        NoteStyles.SaveFrame(entry.Anchor,width,height);
        EditorEvents.Log("comment","HistoryApplyFile",$"index={index}; undo={undo}; size={width:0}x{height:0}");
    }
    private static int Index(object history)=>
        Convert.ToInt32(history.GetType().GetMethod(EditorProfile.Get("historyIndex"),Any)?.Invoke(history,null)??0);
    private static int Count(object history)=>
        Convert.ToInt32(history.GetType().GetMethod(EditorProfile.Get("historyCount"),Any)?.Invoke(history,null)??0);
    private static string? Title(object history,int index)
    {
        var method=history.GetType().GetMethod(EditorProfile.Get("historyTitle"),Any);
        return method==null?null:method.Invoke(history,[index]) as string;
    }
}
