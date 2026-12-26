using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static EditorCommands;

// One controller per top-level editor. Only a local pipe is used by the UI.
// No network endpoint is opened on startup.
internal sealed class RoomUi
{
    private static readonly ConditionalWeakTable<Window,RoomUi> Controllers=new();
    internal static RoomUi? Connected => Controllers.Select(c=>c.Value)
        .FirstOrDefault(ui=>ui.role is "guest" or "host");

    internal void Accepted(object canvas,byte[] graph)
    {
        var stamp=states.GetOrCreateValue(canvas);
        stamp.Digest=Convert.ToHexString(SHA256.HashData(graph));
        stamp.History=Index(History(canvas));
        stamp.Unconfirmed=false;
        stamp.Checked=Environment.TickCount64;
    }
    private readonly Window owner;
    private readonly int pid;
    private readonly DispatcherTimer poll;
    private readonly SemaphoreSlim requests=new(1,1);
    private readonly CancellationTokenSource closing=new();
    private RoomDialog? dialog;
    private bool busy,manual,finishing,closingOwner;
    private bool receiverSealed;
    private string conflictStamp="";
    private string role="",status="",pending="";
    private HashSet<string>? selected;
    private ConditionalWeakTable<object,Stamp> states=new();
    private sealed class Stamp
    {
        internal int History;
        internal long Checked;
        internal string Digest="";
        internal bool Unconfirmed;
    }
    private RoomUi(Window window,int pid)
    {
        this.pid=pid;
        owner=window;
        poll=new DispatcherTimer(TimeSpan.FromMilliseconds(360),DispatcherPriority.Background,
            async (_,_)=>await Tick(),owner.Dispatcher);
        // The room dialog stays interactive; a sealed canvas cannot accept
        // another drag while its last acknowledged version is being closed.
        owner.PreviewMouseDown+=(_,e)=>{
            if(finishing || receiverSealed && !GraphPicture.Children<Menu>(owner).Any(m=>m.IsMouseOver))
                e.Handled=true;
        };
        owner.PreviewKeyDown+=(_,e)=>{if(finishing || receiverSealed)e.Handled=true;};
        owner.Closing+=(_,e)=>{
            if(role is not ("host" or "guest") || closingOwner)return;
            e.Cancel=true;
            if(!finishing&&!manual)
                owner.Dispatcher.BeginInvoke(new Action(async ()=>{
                    if(finishing||manual||closingOwner)return;
                    try
                    {
                        await Command(new {command="stop"},30);
                        closingOwner=true;
                        try {owner.Close();} finally {closingOwner=false;}
                    }
                    catch(Exception ex)
                    {
                        Open();
                        MessageBox.Show(dialog??owner,ex.GetBaseException().Message,"退出前请核对协作状态");
                    }
                }));
        };
        owner.Closed+=(_,_)=>{poll.Stop();closing.Cancel();Controllers.Remove(owner);RoomChat.Update(owner,false,"",[],SendChat);};
    }

    internal static void Bind(Window window,object model,System.Reflection.MethodInfo append)
    {
        if(OnlineSession.Enabled || !int.TryParse(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_HOST_PID"),out int pid))return;
        var ui=Controllers.GetValue(window,w=>new RoomUi(w,pid));
        append.Invoke(model,["多人协作",(Action)ui.Open,false]);
        ui.poll.Start(); // one local status request also detects a guest handoff
    }

    private void Open()
    {
        if(dialog!=null){dialog.Activate();return;}
        dialog=new RoomDialog(this,owner);
        dialog.Closed+=(_,_)=>dialog=null;
        dialog.Show();
    }

    internal async Task<JsonElement> Request(object request,int seconds=10)
    {
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        var ct=cts.Token;
        await requests.WaitAsync(ct);
        try
        {
            await using var pipe=new NamedPipeClientStream(".","Miliastra.Room."+pid,PipeDirection.InOut,PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            byte[] body=JsonSerializer.SerializeToUtf8Bytes(request),length=new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length,body.Length);
            await pipe.WriteAsync(length,ct);
            await pipe.WriteAsync(body,ct);
            await pipe.FlushAsync(ct);
            await pipe.ReadExactlyAsync(length,ct);
            int n=BinaryPrimitives.ReadInt32LittleEndian(length);
            if(n is <1 or >16777216)throw new InvalidDataException("协作状态数据无效");
            byte[] bytes=new byte[n];await pipe.ReadExactlyAsync(bytes,ct);
            using var reply=JsonDocument.Parse(bytes);
            if(!reply.RootElement.GetProperty("ok").GetBoolean())
                throw new InvalidOperationException(reply.RootElement.GetProperty("error").GetString());
            return reply.RootElement.GetProperty("data").Clone();
        }
        finally {requests.Release();}
    }

    private async Task SendChat(string message)
    {
        Update(await Request(new {command="chat",text=message}));
    }
    private async Task Tick()
    {
        if(busy||manual||closing.IsCancellationRequested)return;
        busy=true;
        try
        {
            var data=await Request(new {command="state"},4);
            if(!manual && !closing.IsCancellationRequested)
            {
                Update(data);
                if(role is "host" or "guest")
                {
                    if(data.GetProperty("remoteClosing").GetBoolean() && !data.GetProperty("drained").GetBoolean())
                    {
                        try
                        {
                            receiverSealed=true;
                            await Drain();
                            await Request(new{command="drained"});
                        }
                        catch
                        {
                            receiverSealed=false;
                            pending="正在结束协作，请先完成输入、保存画布";
                            throw;
                        }
                    }
                    else Flush();
                }
            }
        }
        catch(Exception ex)
        {
            if(!closing.IsCancellationRequested && role!="")
                EditorEvents.Log("room","Status",ex.GetBaseException().Message);
        }
        finally {busy=false;}
    }

    private void Update(JsonElement data)
    {
        string before=role;
        role=Text(data,"role")??"";
        bool connected=role is "host" or "guest";
        if(!connected || !data.GetProperty("remoteClosing").GetBoolean())receiverSealed=false;
        if(before!=role){states=new();pending="";}
        if(before!=role)
            selected=data.GetProperty("limited").GetBoolean()
                ?data.GetProperty("selected").EnumerateArray().Select(e=>e.GetString()!).ToHashSet():null;
        status=role=="host"?"房主":role=="guest"?"已加入":"连接中断";
        status+=" · "+(selected==null?"完全协作":"有限协作")+" · "+data.GetProperty("members").GetInt32()+" 人";
        if(!string.IsNullOrEmpty(Text(data,"status")))status=Text(data,"status")!;
        if(pending.Length!=0)status=pending;
        var lines=data.GetProperty("recent").EnumerateArray().Select(row=>
            (row.GetProperty("id").GetInt64(),Text(row,"sender")!,Text(row,"text")!)).ToArray();
        RoomChat.Update(owner,connected,status,lines,SendChat);
        dialog?.RefreshStatus(status);
        dialog?.UpdateState(data);
        var stamp=string.Join(";",data.GetProperty("conflicts").EnumerateArray().Select(i=>Text(i,"id")));
        if(stamp!=conflictStamp && stamp.Length!=0 && dialog==null)Open();
        conflictStamp=stamp;
        if(connected)poll.Start();else poll.Stop();
    }

    // A change is submitted through exactly the native graph save command.
    // Skip artificial work during a drag/IME edit and re-evaluate when it ends.
    private void Flush(bool final=false)
    {
        if(Mouse.Captured!=null || Mouse.LeftButton==MouseButtonState.Pressed ||
            Keyboard.FocusedElement is TextBoxBase edit && !RoomChat.IsChatInput(edit) ||
            Application.Current.Windows.OfType<NoteDialog>().Any(w=>w.IsVisible))
        {
            if(final)throw new InvalidOperationException("请先结束文字输入、注释编辑或拖动操作，再同步退出。");
            return;
        }
        pending="";
        foreach(var canvas in LiveRefresh.OpenCanvases().Distinct(ReferenceEqualityComparer.Instance))
        {
            if(EditorProfile.Graph(canvas) is not {} graph)continue;
            try
            {
                var id=LiveGraph.Identity(canvas);
                if(id.Compound || id.Working.Kind!="21001" || selected!=null && !selected.Contains("g/"+id.Family+"/"+id.Id))continue;
                var item=states.GetOrCreateValue(canvas);
                int index=Index(History(canvas));
                long now=Environment.TickCount64;
                if(!final && item.Checked!=0 && item.History==index && now-item.Checked<1800)continue;
                var digest=Convert.ToHexString(SHA256.HashData(GraphExport.Serialize(graph,null)));
                if((item.Digest!=digest && (item.Digest!="" || index>0)) || final && item.Unconfirmed)
                {
                    item.Unconfirmed=true;
                    Call(canvas,EditorProfile.Get("saveGraph"));
                }
                item.Digest=digest;item.History=index;item.Checked=now;
            }
            catch(Exception ex)
            {
                pending="同步待重试，请检查画布";
                EditorEvents.Log("room","SaveGraph",ex.GetBaseException().Message);
                if(final)throw;
            }
        }
    }

    private async Task Drain()
    {
        // A native save request is not a receipt. Compare the actual graph in
        // the local GIL before telling the host the last frame can be sealed.
        Flush(true);
        var path=OnlineSession.OfflineFile??throw new IOException("没有本机关卡路径");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        await Task.Delay(180,deadline.Token);
        while(true)
        {
            bool ready=true;
            foreach(var canvas in LiveRefresh.OpenCanvases().Distinct(ReferenceEqualityComparer.Instance))
            {
                if(!states.TryGetValue(canvas,out var stamp) || !stamp.Unconfirmed ||
                    EditorProfile.Graph(canvas) is not {} graph)continue;
                var id=LiveGraph.Identity(canvas);
                var bytes=GraphExport.Serialize(graph,null);
                if(Convert.ToHexString(SHA256.HashData(bytes))!=stamp.Digest)
                {
                    Flush(true);ready=false;break;
                }
                try
                {
                    var revision=await Task.Run(()=>GraphValidationManifest.VerifySave(path,
                        Id(id.Family),Id(id.Id),bytes,deadline.Token),deadline.Token);
                    if(revision!=null && stamp.Digest==Convert.ToHexString(SHA256.HashData(bytes)))
                    { stamp.Unconfirmed=false;continue; }
                }
                catch(IOException){}
                ready=false;
            }
            if(ready)return;
            if(deadline.IsCancellationRequested)throw new IOException("未核实最后一次画布保存，请先在 WPF 中保存再试。");
            await Task.Delay(120,deadline.Token);
        }
    }

    internal async Task<JsonElement> Command(object req,int seconds=12)
    {
        manual=true;
        try
        {
            if(JsonSerializer.SerializeToElement(req).GetProperty("command").GetString()=="stop" && role is "host" or "guest")
            {
                finishing=true;
                while(busy)await Task.Delay(30,closing.Token);
                await Drain();
            }
            var data=await Request(req,seconds);
            if(data.TryGetProperty("role",out _))Update(data);
            return data;
        }
        finally {manual=false;finishing=false;}
    }

    internal static string Root=>Environment.GetEnvironmentVariable("BEYOND_OFFLINE_ROOT")
        ??throw new InvalidOperationException("未定位离线沙箱目录");
    internal void SwitchCopy(JsonElement ticket)
    {
        var psi=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell","v1.0","powershell.exe"))
        {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Root,WindowStyle=ProcessWindowStyle.Hidden};
        foreach(var part in new[]{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","RemoteSigned",
            "-File",Path.Combine(Root,"start.ps1"),"-LevelFile",Text(ticket,"file")!,
            "-AfterEditorPid",Environment.ProcessId.ToString()})psi.ArgumentList.Add(part);
        psi.Environment.Remove("DOTNET_STARTUP_HOOKS");
        foreach(string key in psi.Environment.Keys.Where(k=>k.StartsWith("BEYOND_OFFLINE_")).ToArray())psi.Environment.Remove(key);
        psi.Environment["BEYOND_ROOM_RESUME"]=Text(ticket,"resume");
        using var process=Process.Start(psi)??throw new InvalidOperationException("无法启动协作副本");
        owner.Dispatcher.BeginInvoke(new Action(()=>owner.Close()),DispatcherPriority.Background);
    }
}

internal sealed class RoomDialog : Window
{
    private static TextBlock Note(string content,double size=14,bool muted=false)=>RoomVisual.Label(content,size,muted);
    private static Button Button(string text,Action? onClick=null,bool accent=false)=>RoomVisual.Btn(text,onClick,accent);
    private readonly RoomUi ui;
    private readonly TextBlock title=Note("多人协作",21);
    private readonly TextBlock hint=Note("",13);
    private readonly Grid page=new();
    private readonly Grid shell=new();
    private readonly Button back=Button("返回");
    private readonly RoomConflicts conflicts;
    private RoomPicker? picker;
    private readonly StackPanel dashboard=new();
    private readonly TextBlock roomStatus=Note("",18),sync=Note("",14,true),statistics=Note("",13,true);
    private readonly TextBlock mappings=Note("",13,true);
    private readonly Expander remapList=new(){Foreground=Brushes.White,Margin=new(0,8,0,2)};
    private readonly Button review=Button("处理冲突",null,true),retry=Button("重试连接");
    private readonly Button stop=Button("结束协作",null,true),force=Button("强制退出…");
    private readonly TextBlock waiting=Note("正在读取协作状态…",15,true);
    private readonly TextBox nick=RoomVisual.Input("编辑者"+Random.Shared.Next(100,1000));
    private readonly TextBox port=RoomVisual.Input("0",5);
    private readonly ComboBox ip=RoomVisual.AddressSelector();
    private readonly TextBox invitation=RoomVisual.Input("",320);
    private readonly Button full=Button("完全协作"),limited=Button("有限协作");
    private readonly Button hostTab=Button("发起协作"),joinTab=Button("加入房间");
    private JsonElement catalog,last;
    private string[] chosen=[],confirmed=[];
    private string view="",role="",lastIds="";
    private Action? returnTo;
    private bool working,ready,hasCatalog,partial=true,accepted;
    private Button? paste,open;
    private string[] labels=[];
    private string currentStatus="";
    internal RoomDialog(RoomUi ui,Window owner)
    {
        this.ui=ui;Owner=owner;Title="多人协作";ShowInTaskbar=true;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
        Width=Math.Min(704,SystemParameters.WorkArea.Width-18);
        Height=Math.Min(752,SystemParameters.WorkArea.Height-24);
        Background=RoomVisual.PanelFace;Foreground=Brushes.White;FontFamily=RoomVisual.UiFont;FontSize=14;
        UseLayoutRounding=true;SnapsToDevicePixels=true;
        TextOptions.SetTextFormattingMode(this,TextFormattingMode.Display);
        shell.Margin=new(22,15,22,17);
        Content=new Border{BorderBrush=RoomVisual.Paint("#5B5D68"),BorderThickness=new(1),Child=shell};
        shell.RowDefinitions.Add(new(){Height=GridLength.Auto});shell.RowDefinitions.Add(new());
        shell.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var bar=new DockPanel{Margin=new(0,0,0,11)};
        var close=Button("×",Close);close.Width=37;close.FontSize=20;close.Padding=new(0);
        close.ToolTip="关闭面板，不退出房间";
        DockPanel.SetDock(close,Dock.Right);bar.Children.Add(close);
        back.Click+=(_,_)=>returnTo?.Invoke();back.Margin=new(2,0,13,0);back.Visibility=Visibility.Collapsed;
        DockPanel.SetDock(back,Dock.Left);bar.Children.Add(back);
        title.FontWeight=FontWeights.SemiBold;
        title.MouseLeftButtonDown+=(_,e)=>{if(e.ButtonState==MouseButtonState.Pressed)DragMove();};
        bar.Children.Add(title);shell.Children.Add(bar);
        Grid.SetRow(page,1);shell.Children.Add(page);
        hint.Margin=new(2,8,2,0);hint.Foreground=RoomVisual.Gold;hint.MaxHeight=76;
        Grid.SetRow(hint,2);shell.Children.Add(hint);
        page.Children.Add(waiting);
        conflicts=new RoomConflicts(Room,choices=>_ = Run(async()=>{
            UpdateState(await ui.Command(new{command="resolve",choices},30));
        }));
        review.Click+=(_,_)=>Review();
        retry.Click+=async(_,_)=>await Run(async()=>UpdateState(await ui.Command(new{command="retry"},30)));
        stop.Click+=async(_,_)=>await Leave(false);
        force.Click+=(_,_)=>ConfirmForce();
        hostTab.Click+=(_,_)=>Host();
        joinTab.Click+=(_,_)=>Join();
        limited.Click+=(_,_)=>{partial=true;Host();};
        full.Click+=(_,_)=>{partial=false;Host();};
        Loaded+=async(_,_)=>await Run(Load);
        PreviewKeyDown+=(_,e)=>{
            if(e.Key!=Key.Escape||working)return;
            e.Handled=true;
            if(returnTo!=null)returnTo();else Close();
        };
        Closing+=(_,e)=>{if(working)e.Cancel=true;};
    }

    private async Task Run(Func<Task> operation)
    {
        if(working)return;
        working=true;
        string previous=hint.Text;
        page.IsEnabled=false;back.IsEnabled=false;
        Notice("正在处理…");
        try
        {
            await operation();
            if(hint.Text=="正在处理…")Notice(previous);
        }
        catch(Exception ex)
        {
            Notice(ex is OperationCanceledException?"等待协作服务超时，请先核对房间状态。":ex.GetBaseException().Message);
        }
        finally {working=false;page.IsEnabled=true;back.IsEnabled=true;}
    }
    private void Notice(string text)
    {
        hint.Text=text;hint.ToolTip=text;
        hint.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }
    private static Grid Equal(params FrameworkElement[] controls)
    {
        var g=new Grid();
        foreach(var c in controls)
        {
            g.ColumnDefinitions.Add(new());Grid.SetColumn(c,g.Children.Count);g.Children.Add(c);
        }
        return g;
    }
    private static Border Card(UIElement child,bool caution=false)
    {
        return new Border {Child=child,Background=caution?RoomVisual.Paint("#413529"):RoomVisual.Card,
            BorderBrush=caution?RoomVisual.Paint("#826342"):RoomVisual.Paint("#464851"),
            BorderThickness=new(1),CornerRadius=new(6),Padding=new(14,10,14,10),Margin=new(2,5,2,6)};
    }
    private static ScrollViewer Scroll(UIElement child)=>new(){Content=child,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private static void DockTop(DockPanel d,FrameworkElement item,double gap=6)
    {
        item.Margin=new Thickness(0,0,0,gap);DockPanel.SetDock(item,Dock.Top);d.Children.Add(item);
    }
    private static void Bottom(DockPanel d,FrameworkElement item)
    {
        item.Margin=new Thickness(0,10,0,0);DockPanel.SetDock(item,Dock.Bottom);d.Children.Add(item);
    }
    private DockPanel Screen(string next,string caption,string message,Action? previous=null)
    {
        view=next;returnTo=previous;title.Text=caption;
        back.Visibility=previous==null?Visibility.Collapsed:Visibility.Visible;
        // Forms share input controls (nickname, address, port). Unparent the
        // old visual tree explicitly, including any controls in scroll views.
        foreach(var control in new FrameworkElement[]{hostTab,joinTab,full,limited,ip,nick,port,invitation,review,retry,stop,force})
            if(control.Parent is Panel parent)parent.Children.Remove(control);
        if(open!=null)open.IsDefault=false;
        if(picker?.Parent is Panel holder)holder.Children.Remove(picker);
        page.Children.Clear();Notice(message);
        var d=new DockPanel();page.Children.Add(d);
        return d;
    }
    private async Task Load()
    {
        var state=await ui.Command(new{command="state"});
        ready=true;
        if(Text(state,"role").Length>0){UpdateState(state);return;}
        var addresses=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(x=>x.Address)
            .Where(a=>a.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Select(a=>a.ToString()).Distinct().Append("127.0.0.1").ToArray();
        ip.ItemsSource=addresses;ip.SelectedIndex=0;
        await Reload();
    }
    private static string Text(JsonElement data,string key)=>data.ValueKind==JsonValueKind.Object &&
        data.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?value.ToString():"";
    private static JsonElement[] Rows(JsonElement data,string key)=>data.TryGetProperty(key,out var array)&&
        array.ValueKind==JsonValueKind.Array?array.EnumerateArray().ToArray():[];
    private async Task Reload()
    {
        if(picker!=null&&!accepted)chosen=picker.DirectKeys;
        picker=null;
        hasCatalog=false;accepted=false;
        try{catalog=await ui.Request(new{command="catalog"},35);}
        catch{Host();throw;}
        hasCatalog=true;
        var keys=Rows(catalog,"graphs").Select(item=>Text(item,"key")).ToHashSet(StringComparer.Ordinal);
        chosen=chosen.Where(keys.Contains).ToArray();
        confirmed=[];
        Host();
    }
    private DockPanel Form(bool join)
    {
        var d=Screen(join?"join":"host","多人协作",join?"请只使用可信成员发送的邀请。":"开启时会备份已保存的存档。仅向可信成员提供邀请。");
        DockTop(d,Equal(hostTab,joinTab),8);
        RoomVisual.Picked(hostTab,!join);RoomVisual.Picked(joinTab,join);
        var inputs=new Grid();
        void InputColumn(string caption,FrameworkElement control,GridLength width)
        {
            var fields=new StackPanel();
            fields.Children.Add(Note(caption,13,true));
            fields.Children.Add(control);Grid.SetColumn(fields,inputs.Children.Count);
            inputs.ColumnDefinitions.Add(new(){Width=width});inputs.Children.Add(fields);
        }
        InputColumn("我的昵称",nick,new(1,GridUnitType.Star));
        if(!join)
        {
            InputColumn("本机 IPv4 地址",ip,new(1,GridUnitType.Star));
            InputColumn("端口 · 0 为自动",port,new(132));
        }
        DockTop(d,inputs,6);return d;
    }
    private void Join()
    {
        var d=Form(true);
        open=Button("接收并打开协作副本",()=>_ = Run(async()=>{
            var ticket=invitation.Text.Trim();
            if(!ticket.StartsWith("MSP2:",StringComparison.Ordinal))throw new ArgumentException("请使用新版房主提供的完整邀请。");
            var reply=await ui.Command(new{command="prepare",name=nick.Text.Trim(),invitation=ticket,
                folder=Path.Combine(RoomUi.Root,"协作副本")},65);
            ui.SwitchCopy(reply);working=false;Close();
        }),true);
        open.IsDefault=true;Bottom(d,open);
        var form=new StackPanel();
        form.Children.Add(Note("房间邀请"));
        invitation.Height=78;invitation.TextWrapping=TextWrapping.Wrap;invitation.Name="RoomInvitation";
        form.Children.Add(invitation);
        paste=Button("粘贴房间邀请",()=>{
            try
            {
                string value=Clipboard.GetText().Trim();
                if(value.Length>320 || !value.StartsWith("MSP2:",StringComparison.Ordinal))
                    throw new InvalidOperationException("剪贴板中没有可用的新版房间邀请");
                invitation.Text=value;
            }
            catch(Exception ex){Notice(ex.GetBaseException().Message);}
        });
        form.Children.Add(paste);
        form.Children.Add(Note("双方需要相同版本，并能通过局域网或专用网络直接连接。",14,true));
        form.Children.Add(Card(Note("请先保存本机编辑。接收后会关闭当前窗口并自动打开协作副本。副本保存在项目的「协作副本」目录，原关卡不会被下载文件替换。")));
        d.Children.Add(Scroll(form));
    }
    private void Host()
    {
        var d=Form(false);
        DockTop(d,Equal(full,limited),8);
        RoomVisual.Picked(full,!partial);RoomVisual.Picked(limited,partial);
        if(!partial)
        {
            var fullNotice=Note("完全协作会将整份关卡存档（GIL）发送给每位协作成员。请确认参与者均可信后再开启，或改用有限协作。",16);
            fullNotice.Foreground=RoomVisual.Gold;fullNotice.FontWeight=FontWeights.SemiBold;
            Bottom(d,Button("继续，核对完整存档",ConfirmFull,true));
            var info=new StackPanel();info.Children.Add(Card(fullNotice,true));
            info.Children.Add(Note("将发送的存档",13,true));
            info.Children.Add(Note(OnlineSession.OfflineFile??""));
            info.Children.Add(Note("存档可能包含账号信息、所有图、脚本正文及其他关卡数据。结束房间无法收回已经下载的副本。",14,true));
            info.Children.Add(Button("改用有限协作",()=>{partial=true;Host();}));
            d.Children.Add(Scroll(info));return;
        }
        if(!hasCatalog)
        {
            Bottom(d,Button("刷新资源目录",()=>_ = Run(Reload)));
            d.Children.Add(Note("读取当前存档后再选择共享资源。"));return;
        }
        var line=new DockPanel();
        var refresh=Button("刷新目录",()=>_ = Run(Reload));
        DockPanel.SetDock(refresh,Dock.Right);line.Children.Add(refresh);
        line.Children.Add(Note("展开类别选择资源。所需依赖自动计入共享范围。",13,true));
        DockTop(d,line,5);
        if(!accepted)
        {
            // Returning from full-share confirmation, the Join tab, or the
            // selection summary keeps the same controls and pending choices.
            picker??=new RoomPicker(catalog,chosen,(direct,closure)=>{
                chosen=direct;confirmed=closure;accepted=true;Host();
            },()=>{if(confirmed.Length>0){picker=null;accepted=true;Host();}else Close();});
            d.Children.Add(picker);
        }
        else
        {
            var edit=Button("修改选择",()=>{accepted=false;Host();});
            var send=Button($"开启有限协作 · {confirmed.Length} 项",()=>_ = Run(Start),true);
            Bottom(d,Equal(edit,send));
            var content=new StackPanel();
            var count=Note($"直接选择 {chosen.Length} 项    自动包含 {confirmed.Length-chosen.Length} 项",16);
            count.Foreground=RoomVisual.Gold;content.Children.Add(count);
            var keys=chosen.ToHashSet(StringComparer.Ordinal);
            var allowed=confirmed.ToHashSet(StringComparer.Ordinal);
            var rows=Rows(catalog,"graphs").Where(r=>allowed.Contains(Text(r,"key"))).ToArray();
            foreach(var auto in new[]{true,false})
            {
                var set=rows.Where(r=>keys.Contains(Text(r,"key"))!=auto).ToArray();
                if(set.Length==0)continue;
                content.Children.Add(Note(auto?"自动包含的依赖":"直接选择的资源",14,true));
                foreach(var group in set.GroupBy(r=>Text(r,"group")))
                {
                    var names=group.Select(r=>Text(r,"name")+" ("+Text(r,"id")+")");
                    content.Children.Add(Card(Note(group.Key+"  ·  "+string.Join("、",names))));
                }
            }
            var warnings=rows.Select(r=>Text(r,"warning")).Where(v=>v.Length!=0).Distinct().ToArray();
            if(warnings.Length>0)content.Children.Add(Card(Note(string.Join("\n",warnings)),true));
            d.Children.Add(Scroll(content));
            Notice("以上资源和必要目录会发送给协作成员。请核对自动包含的依赖。");
        }
    }
    private void ConfirmFull()
    {
        var d=Screen("full","确认共享完整存档","请只向可信成员发送邀请。",Host);
        Bottom(d,Equal(Button("返回有限协作",()=>{partial=true;Host();}),Button("我已确认，开启完全协作",()=>_ = Run(Start),true)));
        var panel=new StackPanel();var label=Note("即将向协作成员发送完整 GIL 文件",18);
        label.Foreground=RoomVisual.Gold;panel.Children.Add(label);
        panel.Children.Add(Card(Note(OnlineSession.OfflineFile??"")));
        panel.Children.Add(Note("成员将收到所有存档内容。即使结束协作，对方仍保留下载的文件。请确认所有成员均可信，否则返回有限协作，仅分享需要的资源。",15));
        d.Children.Add(Scroll(panel));
    }
    private async Task Start()
    {
        if(!int.TryParse(port.Text,out var n)||n is <0 or >65535)throw new ArgumentException("端口应为 0 到 65535");
        if(ip.SelectedItem is not string address)throw new ArgumentException("请先选择本机 IPv4 地址");
        if(partial&&(!accepted||chosen.Length==0))throw new ArgumentException("请先确认共享范围");
        var result=await ui.Command(new {command="host",name=nick.Text.Trim(),address,port=n,
            mode=partial?"limited":"full",selected=partial?chosen:null,confirmed=partial?confirmed:null,
            expectedRevision=partial?Text(catalog,"revision"):null},60);
        UpdateState(result);
    }
    internal void RefreshStatus(string text)
    {
        currentStatus=text;
        if(view=="room")roomStatus.Text=text;
    }
    internal void UpdateState(JsonElement data)
    {
        if(!ready || data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("role",out _))return;
        string kind=Text(data,"role");
        if(kind=="")return;
        bool entering=role.Length==0;
        role=kind;last=data;
        string phase=Text(data,"phase");
        var rows=Rows(data,"conflicts").Select(r=>new RoomConflicts.Conflict(
            Text(r,"id"),Text(r,"peer"),Text(r,"key"),Text(r,"path"),Text(r,"label"),
            Text(r,"basis"),Text(r,"local"),Text(r,"remote"))).ToArray();
        string ids=string.Join("|",rows.Select(c=>c.id));
        bool changed=lastIds!=ids;
        lastIds=ids;
        conflicts.Update(rows);
        if(entering)Room();
        if(view=="conflict" && rows.Length==0)Room();
        else if(changed && rows.Length>0 && view=="room")Review();
        review.Content=$"逐项处理冲突  ·  {rows.Length} 项";
        review.Visibility=rows.Length>0?Visibility.Visible:Visibility.Collapsed;
        stop.Content=phase=="closed"?"关闭房间面板":role=="host"?"同步并结束协作":"同步并退出协作";
        bool rejoin=role=="disconnected" && phase=="paused";
        retry.Visibility=!rejoin && phase is "reconnecting" or "paused" ? Visibility.Visible:Visibility.Collapsed;
        retry.ToolTip=phase=="reconnecting"?"立即重试，无需等待下一次自动重连":"结束输入、保存冲突页签后重试";
        force.Visibility=phase=="closed"?Visibility.Collapsed:Visibility.Visible;
        var remaps=Rows(data,"remaps");
        string[] lines=remaps.Select(v=>Text(v,"key")+" · "+Text(v,"peer")+"    节点 "+Text(v,"from")+" → "+Text(v,"to")).ToArray();
        if(!labels.SequenceEqual(lines))
        {
            labels=lines;mappings.Text=string.Join("\n",lines);
            remapList.Header=$"节点编号自动调整（{lines.Length}）";
        }
        remapList.Visibility=lines.Length==0?Visibility.Collapsed:Visibility.Visible;
        string caption=phase switch
        {
            "syncing"=>"正常同步","conflict"=>"有冲突待确认","reconnecting"=>"正在尝试重新连接",
            "closing"=>"正在同步最后的改动","paused"=>"同步已暂停","closed"=>"协作已结束",_=>""
        };
        string extra=Text(data,"status");
        if(rejoin)extra="请先保留本机副本，退出协作后使用新邀请重新加入。";
        sync.Text=caption+(extra.Length>0 && extra!=caption?"    "+extra:"");
        sync.Foreground=phase is "paused" or "conflict" or "reconnecting"?RoomVisual.Gold:RoomVisual.Muted;
        var parts=new List<string>();
        if(long.TryParse(Text(data,"reconnects"),out long count))parts.Add($"已重连 {count} 次");
        if(int.TryParse(Text(data,"awaiting"),out int waitingCount) && waitingCount>0)
            parts.Add($"等待重连 {waitingCount} 人");
        if(long.TryParse(Text(data,"receivedChanges"),out long updates))parts.Add($"已接收 {updates} 项变更");
        statistics.Text=string.Join("     ",parts);
        statistics.Visibility=parts.Count>0?Visibility.Visible:Visibility.Collapsed;

    }
    private void Room()
    {
        var d=Screen("room","多人协作",role=="host"?"结束后邀请失效。成员已接收的副本仍保留。":"退出后副本保留在本机，编辑不再同步。");
        picker=null;catalog=default;
        Bottom(d,Equal(force,stop));
        dashboard.Children.Clear();
        // ContentControl holds logical children until Content is explicitly removed.
        if(dashboard.Parent is ScrollViewer scroll)scroll.Content=null;
        roomStatus.Foreground=RoomVisual.Gold;
        roomStatus.Text=currentStatus.Length>0?currentStatus:
            (role=="host"?"房主":"成员")+" · "+(Text(last,"limited")=="True"?"有限协作":"完全协作")+
            " · "+Text(last,"members")+" 人";
        dashboard.Children.Add(roomStatus);dashboard.Children.Add(sync);dashboard.Children.Add(statistics);
        dashboard.Children.Add(review);dashboard.Children.Add(retry);
        string token=Text(last,"invitation");
        if(role=="host" && token.Length>0)
        {
            dashboard.Children.Add(Note("房间邀请 · 包含连接凭证",13,true));
            var masked=RoomVisual.Input(string.Join(":",token.Split(':').Take(3))+"  ·  凭证已隐藏",320);
            masked.IsReadOnly=true;dashboard.Children.Add(masked);
            dashboard.Children.Add(Button("复制房间邀请",()=>{
                try{Clipboard.SetText(token);Notice("已复制，请通过可信渠道私下发送邀请。");}
                catch(Exception ex){Notice(ex.GetBaseException().Message);}
            }));
        }
        dashboard.Children.Add(Note("当前副本",13,true));dashboard.Children.Add(Note(OnlineSession.OfflineFile??""));
        remapList.Content=mappings;dashboard.Children.Add(remapList);
        dashboard.Children.Add(Note("请先完成输入和拖动。正常结束会等待最后一轮同步。若有未处理冲突，请先逐项核对。",14,true));
        d.Children.Add(Scroll(dashboard));
    }
    private void Review()
    {
        if(conflicts.Pending==0)return;
        var d=Screen("conflict","逐项确认冲突","先选择本机或对方的值，再提交。可只提交部分选择，其余项目继续保留。",Room);
        if(conflicts.Parent is Panel old)old.Children.Remove(conflicts);
        d.Children.Add(conflicts);
    }
    private async Task Leave(bool immediate)
    {
        await Run(async()=>{
            var result=await ui.Command(new{command=immediate?"forceStop":"stop"},30);
            if(Text(result,"role").Length>0 && Text(result,"phase")!="closed")
            {
                UpdateState(result);
                Notice("协作尚未结束，请检查同步状态并重试。");
                return;
            }
            working=false;Close();
        });
    }
    private void ConfirmForce()
    {
        var d=Screen("force","确认强制退出","如果连接正常，建议先返回房间并完成同步。",Room);
        var caution=Note("强制退出不会等待剩余的编辑和聊天消息。",17);
        caution.Foreground=RoomVisual.Danger;
        var text=new StackPanel();
        text.Children.Add(caution);
        text.Children.Add(Note("已经写入本地的文件仍会保留。尚未同步的内容可能只存在于其中一方，请先保存本机草稿。",15));
        d.Children.Add(Scroll(text));
        Bottom(d,Equal(Button("返回房间",Room),Button("保留本机文件并强制退出",()=>_ = Leave(true),true)));
    }
}
