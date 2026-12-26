using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

// Owned by the room's existing UI poll. No independent timers or global input
// hooks. The overlay lives beside the zoomable Canvas, not inside the graph.
internal static class RoomChat
{
    private const int Limit = 100;
    private const int MaxText = 500;
    private static readonly ConditionalWeakTable<Window, Session> Active = new();
    private sealed class ChatInput : TextBox { }
    internal static bool IsChatInput(IInputElement? focus) => focus is ChatInput;

    internal static void Update(Window mainWindow, bool active, string status,
        IReadOnlyList<(long id,string sender,string text)> recent, Func<string,Task> send)
    {
        mainWindow.Dispatcher.VerifyAccess();
        if (!active)
        {
            if (Active.TryGetValue(mainWindow,out var old)) old.Close();
            return;
        }
        var session = Active.GetValue(mainWindow, w=>new Session(w));
        session.Update(status,recent,send);
    }

    // 7.3 Template_NodeGraphEditor: the viewport has a background, a translated
    // Canvas with NodesRoot and a bottom ToolBarRoot. Stop before entering any
    // individual node visuals. Detached document windows use the same template.
    private static Grid? FindViewport(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) return null;
        if (root is Grid { ClipToBounds:true } g && g.Children.OfType<Canvas>()
            .Any(c=>c.Children.OfType<ItemsControl>().Any(i=>i.Name=="NodesRoot" ||
                i.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path=="vmDisplayNodes")))
            return g;
        if (root is ItemsControl or Canvas) return null;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);++i)
            if (FindViewport(VisualTreeHelper.GetChild(root,i)) is {} view) return view;
        return null;
    }

    private sealed class Session
    {
        private readonly Window owner;
        private readonly Dictionary<Grid,Box> boxes=new();
        internal Func<string,Task>? Send;
        internal bool Folded;
        internal string Draft="";
        internal long? Seen;
        internal bool Sending;
        internal string? Error;
        internal Session(Window window)
        {
            owner=window;
            owner.Closed+=End;
        }
        private void End(object? sender,EventArgs e) => Close();
        internal void Close()
        {
            Send=null;
            owner.Closed-=End;
            foreach (var box in boxes.Values) box.Detach();
            boxes.Clear();
            Active.Remove(owner);
        }
        internal void Update(string status,IReadOnlyList<(long id,string sender,string text)> recent,Func<string,Task> send)
        {
            Send=send;
            var visible=Application.Current.Windows.Cast<Window>()
                .Where(w=>w.Dispatcher==owner.Dispatcher && w.IsVisible && w.WindowState!=WindowState.Minimized)
                .SelectMany(CanvasSelection.Roots).Select(FindViewport).OfType<Grid>().ToHashSet();
            foreach(var key in boxes.Keys.Where(k=>!visible.Contains(k)).ToArray())
            {
                boxes[key].Detach();
                boxes.Remove(key);
            }
            foreach(var key in visible)
            {
                if (!boxes.TryGetValue(key,out var box)) boxes[key]=box=new Box(this,key);
                box.Show(status,recent);
            }
        }
        internal void Sync()
        {
            foreach (var item in boxes.Values) item.Refresh();
        }
        internal async Task Submit()
        {
            string body=Draft.Trim();
            if (body.Length==0 || Sending || Send is not {} send) return;
            Sending=true;
            Error=null;
            Sync();
            try
            {
                await send(body);
                if (Send!=null) Draft="";
            }
            catch (Exception e) { Error="发送失败 · "+e.GetBaseException().Message; }
            finally { Sending=false; Sync(); }
        }
    }

    private static SolidColorBrush Paint(string color)
    {
        var brush=(SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    private sealed class Box
    {
        private static readonly Brush Background=Paint("#B61F2026"), Hover=Paint("#E723242A"),
            Muted=Paint("#FFC3C5CE"), Accent=Paint("#FFFFCF74"), Ink=Paint("#FF222228");
        private static readonly ControlTemplate ButtonShape=(ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
              <Border x:Name="Face" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Background="{TemplateBinding Background}" CornerRadius="5">
                <ContentPresenter VerticalAlignment="Center" HorizontalAlignment="Center" Margin="{TemplateBinding Padding}" />
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter Property="Opacity" Value="0.84"/></Trigger>
                <Trigger Property="IsPressed" Value="True"><Setter Property="Opacity" Value="0.65"/></Trigger>
                <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.45"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        private readonly Session room;
        private readonly Grid view;
        private readonly Canvas layer=new(){Name="RoomChatOverlay",DataContext=null,ClipToBounds=true};
        private readonly Border shell=new(){Background=Background,BorderBrush=Paint("#40FFFFFF"),BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(9),Padding=new Thickness(10,8,10,9),Cursor=Cursors.Arrow};
        private readonly TextBlock statusText=new(){Style=null,FontSize=12,Foreground=Muted,VerticalAlignment=VerticalAlignment.Center,
            TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(8,0,6,0)};
        private readonly Button fold=Button("收起协作聊天","﹀",false), submit=Button("发送消息 · Enter","发送",true);
        private readonly Button expand=Button("展开协作聊天","协作聊天   ︿",false);
        private readonly StackPanel messages=new();
        private readonly ScrollViewer scroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Margin=new Thickness(0,5,0,6),Focusable=false};
        private readonly ChatInput input=new(){Style=null,Name="RoomChatInput",Background=Brushes.Transparent,
            BorderThickness=new Thickness(),Foreground=Brushes.White,CaretBrush=Brushes.White,FontSize=13,
            MaxLength=MaxText,UndoLimit=20,VerticalContentAlignment=VerticalAlignment.Center,Padding=new Thickness(7,0,6,0),
            ToolTip=$"输入协作消息，Enter 发送，Esc 返回画布。最多 {MaxText} 字。"};
        private readonly TextBlock hint=new(){Style=null,Text="输入消息…",Foreground=Muted,FontSize=12,
            Margin=new Thickness(8,0,0,0),VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false};
        private readonly DockPanel chat=new(){LastChildFill=true};
        private string status="";
        private bool compact;
        private long? last;
        private int count;
        private int unread;

        private static Button Button(string label,string caption,bool primary)=>new()
        {
            Style=null,Template=ButtonShape,ToolTip=label,Content=caption,Focusable=false,Cursor=Cursors.Hand,
            Background=primary?Accent:Paint("#25FFFFFF"),Foreground=primary?Ink:Brushes.White,
            FontSize=primary?13:12,FontWeight=FontWeights.SemiBold,Padding=new Thickness(6,0,6,0),
            Width=primary?50:26,Height=primary?30:24
        };

        internal Box(Session session,Grid target)
        {
            room=session;
            view=target;
            var heading=new DockPanel();
            var title=new TextBlock { Style=null,Text="协作聊天",Foreground=Brushes.White,FontWeight=FontWeights.SemiBold,
                FontSize=14,VerticalAlignment=VerticalAlignment.Center };
            DockPanel.SetDock(fold,Dock.Right);
            heading.Children.Add(fold);
            heading.Children.Add(title);
            heading.Children.Add(statusText);
            DockPanel.SetDock(heading,Dock.Top);
            chat.Children.Add(heading);
            var compose=new DockPanel{Height=30};
            DockPanel.SetDock(submit,Dock.Right);
            compose.Children.Add(submit);
            var entry=new Grid();
            entry.Children.Add(input);
            entry.Children.Add(hint);
            compose.Children.Add(new Border { Child=entry,CornerRadius=new CornerRadius(5),
                Margin=new Thickness(0,0,6,0),Background=Paint("#38000000") });
            DockPanel.SetDock(compose,Dock.Bottom);
            chat.Children.Add(compose);
            scroll.Content=messages;
            chat.Children.Add(scroll);
            shell.Child=chat;
            layer.Children.Add(shell);
            Panel.SetZIndex(layer,int.MaxValue-2);
            Grid.SetColumnSpan(layer,Math.Max(1,view.ColumnDefinitions.Count));
            Grid.SetRowSpan(layer,Math.Max(1,view.RowDefinitions.Count));
            view.Children.Add(layer);
            view.SizeChanged+=Resize;

            // The viewport registers bubbling KeyDown/KeyUp and MouseWheel
            // commands. Stop them after TextBox and IME have seen the input.
            shell.KeyDown+=(_,e)=>e.Handled=true;
            shell.KeyUp+=(_,e)=>e.Handled=true;
            shell.MouseWheel+=(_,e)=>e.Handled=true;
            shell.MouseDown+=(_,e)=>e.Handled=true;
            shell.MouseUp+=(_,e)=>e.Handled=true;
            shell.MouseEnter+=(_,_)=>shell.Background=Hover;
            shell.MouseLeave+=(_,_)=>shell.Background=Background;
            fold.Click+=(_,_)=>{
                ReturnFocus();
                room.Folded=true;
                room.Sync();
            };
            expand.Click+=(_,_)=>{
                if(compact)return;
                room.Folded=false;
                room.Sync();
                scroll.ScrollToEnd();
            };
            submit.Click+=async (_,_)=>await room.Submit();
            input.PreviewKeyDown+=KeyPressed;
            input.TextChanged+=Typed;
            Refresh();
        }

        private async void KeyPressed(object sender,KeyEventArgs e)
        {
            if(e.Key==Key.Escape){e.Handled=true; ReturnFocus();}
            if(e.Key==Key.Enter){e.Handled=true;if(!e.IsRepeat)await room.Submit();}
        }
        private void Typed(object sender,TextChangedEventArgs e)
        {
            if(input.Text==room.Draft)return;
            room.Draft=input.Text;
            room.Error=null;
            room.Sync();
        }

        private void ReturnFocus()
        {
            if(!shell.IsKeyboardFocusWithin)return;
            if(view.Children.OfType<Border>().FirstOrDefault(b=>b.Name=="Bg") is not {} bg || !bg.Focus())
                Keyboard.ClearFocus();
        }
        internal void Detach()
        {
            view.SizeChanged-=Resize;
            ReturnFocus();
            // An IME or a pending text command may outlive the visual tree.
            // Never let it retain the graph VM, session or draft after exit.
            input.PreviewKeyDown-=KeyPressed;
            input.TextChanged-=Typed;
            if(input.Parent is Panel container)container.Children.Remove(input);
            input.IsUndoEnabled=false;
            input.Clear();
            view.Children.Remove(layer);
            messages.Children.Clear();
        }

        private static TextBlock Line(string? sender,string text)
        {
            var line=new TextBlock { Style=null,Foreground=sender==null?Muted:Brushes.White,FontSize=13,
                TextWrapping=TextWrapping.Wrap,Margin=new Thickness(1,2,5,2),LineHeight=19 };
            if (sender!=null)line.Inlines.Add(new Run(sender+"  "){Foreground=Accent,FontWeight=FontWeights.SemiBold});
            line.Inlines.Add(new Run(text));
            return line;
        }
        internal void Show(string description,IReadOnlyList<(long id,string sender,string text)> recent)
        {
            status=description;
            int start=Math.Max(0,recent.Count-Limit);
            long? newest=recent.Count==0?null:recent[^1].id;
            bool changed=count!=recent.Count-start || newest!=last;
            if(changed || messages.Children.Count==0)
            {
                bool follow=scroll.VerticalOffset>=scroll.ScrollableHeight-1 || last==null;
                messages.Children.Clear();
                if(newest==null) messages.Children.Add(Line(null,"已加入协作，可以和成员聊天。"));
                for(int i=start;i<recent.Count;i++)
                    messages.Children.Add(Line(recent[i].sender,recent[i].text));
                last=newest;
                count=recent.Count-start;
                if(follow)scroll.ScrollToEnd();
            }
            if(!room.Folded && !compact) room.Seen=newest;
            unread=0;
            if(room.Seen!=newest)
                for(int i=start;i<recent.Count;i++)
                    if(!room.Seen.HasValue || recent[i].id>room.Seen.Value)unread++;
            Refresh();
        }
        private void Resize(object sender,SizeChangedEventArgs e)=>Refresh();
        internal void Refresh()
        {
            if(input.Text!=room.Draft)input.Text=room.Draft;
            hint.Visibility=input.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            input.IsReadOnly=room.Sending;
            submit.IsEnabled=!room.Sending && !string.IsNullOrWhiteSpace(room.Draft);
            submit.Content=room.Sending?"…":"发送";
            shell.Visibility=view.ActualWidth>=132 && view.ActualHeight>=110 ? Visibility.Visible:Visibility.Collapsed;
            double margin=view.ActualWidth<420?8:16;
            double width=Math.Min(326,view.ActualWidth-2*margin);
            var toolbar=view.Children.OfType<FrameworkElement>().FirstOrDefault(c=>c.Name=="ToolBarRoot" && c.IsVisible);
            double bottom=margin;
            if(toolbar!=null && (view.ActualWidth-toolbar.ActualWidth)/2<width+margin+8)
                bottom=Math.Max(margin,toolbar.ActualHeight+toolbar.Margin.Bottom+10);
            compact=view.ActualHeight-bottom-margin<116 || width<188;
            bool folded=room.Folded || compact;
            if (folded)
            {
                shell.Width=Math.Max(0,Math.Min(width,unread>0?170:139));
                shell.Height=42;
                if(!ReferenceEquals(shell.Child,expand))shell.Child=expand;
                expand.Content=unread>0?$"协作聊天  ({unread})   ︿":"协作聊天   ︿";
                expand.Width=double.NaN;
                expand.Foreground=unread>0?Accent:Brushes.White;
                expand.ToolTip=compact?"放大画布区域以使用协作聊天":"展开协作聊天";
            }
            else
            {
                shell.Width=Math.Max(0,width);
                shell.Height=Math.Min(193,view.ActualHeight-bottom-margin);
                if(!ReferenceEquals(shell.Child,chat))shell.Child=chat;
            }
            Canvas.SetLeft(shell,margin);
            Canvas.SetBottom(shell,bottom);
            statusText.Text=room.Error??status;
            statusText.Foreground=room.Error==null?Muted:Accent;
            statusText.ToolTip=statusText.Text;
        }
    }
}
