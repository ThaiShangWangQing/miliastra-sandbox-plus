using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using static RoomVisual;

// Preserve confirmed choices across room polls, but only for the exact same
// conflict image. A new value at either end requires a fresh decision.
internal sealed class RoomConflicts : Grid
{
    internal sealed record Conflict(string id,string peer,string key,string path,string label,
        string basis,string local,string remote);

    private sealed record Row(Conflict Item,string? Decision)
    {
        public string Summary=>Item.label;
        public string Location=>Item.key+" · "+Item.peer;
        public string Badge=>Decision switch {"local"=>"已选本机","remote"=>"已选对方",_=>"未确认"};
        public Brush Tint=>Decision==null?Muted:Gold;
        public string Tooltip=>Item.path+"\n"+Item.peer+" · "+Item.key;
    }
    private readonly Dictionary<string,string> decisions=new(StringComparer.Ordinal);
    private Conflict[] current=[];
    private bool building;
    private readonly ListBox list=ListSurface("待处理冲突");
    private readonly TextBlock progress=Label("",14,true);
    private readonly StackPanel detail=new(){Margin=new(12,0,0,0)};
    private readonly Button apply,clear,next;
    private static readonly DataTemplate TemplateRow=(DataTemplate)XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <StackPanel Margin="10,7" ToolTip="{Binding Tooltip}">
            <TextBlock Style="{x:Null}" FontSize="15" FontFamily="Microsoft YaHei UI" FontWeight="SemiBold" LineHeight="24" LineStackingStrategy="BlockLineHeight" Text="{Binding Summary}" Foreground="White" TextTrimming="CharacterEllipsis"/>
            <TextBlock Style="{x:Null}" Margin="0,1" FontSize="13" FontFamily="Microsoft YaHei UI" LineHeight="21" LineStackingStrategy="BlockLineHeight" Foreground="#C0C1C9" Text="{Binding Location}" TextTrimming="CharacterEllipsis"/>
            <TextBlock Style="{x:Null}" FontSize="13" FontFamily="Microsoft YaHei UI" LineHeight="21" LineStackingStrategy="BlockLineHeight" Text="{Binding Badge}" Foreground="{Binding Tint}"/>
          </StackPanel>
        </DataTemplate>
        """);

    internal RoomConflicts(Action close,Action<object[]> submit)
    {
        RowDefinitions.Add(new(){Height=GridLength.Auto});
        RowDefinitions.Add(new());
        RowDefinitions.Add(new(){Height=GridLength.Auto});
        var above=new DockPanel{Margin=new(0,0,0,9)};
        next=Btn("下一条未确认",Next);DockPanel.SetDock(next,Dock.Right);above.Children.Add(next);
        above.Children.Add(progress);Children.Add(above);
        var stage=new Grid();
        stage.ColumnDefinitions.Add(new(){Width=new(191)});stage.ColumnDefinitions.Add(new());
        list.Name="RoomConflictList";list.ItemTemplate=TemplateRow;
        list.SelectionChanged+=(_,_)=>{if(!building)Describe();};
        stage.Children.Add(list);
        var viewport=new ScrollViewer{Content=detail,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        SetColumn(viewport,1);stage.Children.Add(viewport);SetRow(stage,1);Children.Add(stage);
        var bottom=new Grid{Margin=new(0,12,0,0)};
        bottom.ColumnDefinitions.Add(new(){Width=new(122)});
        bottom.ColumnDefinitions.Add(new(){Width=new(165)});
        bottom.ColumnDefinitions.Add(new());
        bottom.Children.Add(Btn("返回房间",close));
        clear=Btn("撤回本项选择",()=>Decide(null));
        SetColumn(clear,1);bottom.Children.Add(clear);
        apply=Btn("提交已确认项",()=>submit(current.Where(c=>decisions.ContainsKey(c.id))
            .Select(c=>(object)new { c.id,choice=decisions[c.id] }).ToArray()),true);
        apply.Name="ApplyConflictChoices";
        SetColumn(apply,2);bottom.Children.Add(apply);
        SetRow(bottom,2);Children.Add(bottom);
    }
    internal int Pending=>current.Length;
    internal void Update(Conflict[] rows)
    {
        if(rows.SequenceEqual(current))return;
        var prior=current.ToDictionary(c=>c.id,StringComparer.Ordinal);
        var revised=rows.ToDictionary(c=>c.id,StringComparer.Ordinal);
        foreach(string id in decisions.Keys.ToArray())
            if(prior.GetValueOrDefault(id)!=revised.GetValueOrDefault(id))decisions.Remove(id);
        current=rows;
        Rebuild();
    }
    private void Rebuild()
    {
        var old=list.SelectedItem as Row;
        int index=old==null?-1:Array.FindIndex(current,c=>c.id==old.Item.id);
        building=true;
        list.ItemsSource=current.Select(c=>new Row(c,decisions.GetValueOrDefault(c.id))).ToList();
        if(current.Length>0)
        {
            list.SelectedIndex=Math.Max(0,index);
            list.ScrollIntoView(list.SelectedItem);
        }
        building=false;
        Describe();
    }
    private void Next()
    {
        for(int i=1;i<=current.Length;i++)
        {
            int slot=(list.SelectedIndex+i)%current.Length;
            if(!decisions.ContainsKey(current[slot].id))
            {
                list.SelectedIndex=slot;
                list.ScrollIntoView(list.SelectedItem);return;
            }
        }
    }
    private void Decide(string? decision)
    {
        if(list.SelectedItem is not Row row)return;
        if(decision==null)decisions.Remove(row.Item.id);
        else decisions[row.Item.id]=decision;
        Rebuild();
    }
    private void Describe()
    {
        progress.Text=$"已确认 {decisions.Count} / {current.Length} 项";
        apply.IsEnabled=decisions.Count!=0;
        apply.Content=$"提交已确认项 ({decisions.Count})";
        next.IsEnabled=current.Length>decisions.Count;
        detail.Children.Clear();
        clear.IsEnabled=false;
        if(list.SelectedItem is not Row row)return;
        var item=row.Item;
        clear.IsEnabled=row.Decision!=null;
        var title=Label(item.label,18);title.FontWeight=FontWeights.SemiBold;
        detail.Children.Add(title);
        detail.Children.Add(Label(item.key+"   "+item.path,13,true));
        detail.Children.Add(Label("参与者　"+item.peer,13,true));
        var original=Label("共同版本　"+item.basis,13,true);
        original.Margin=new(10,8,10,8);
        detail.Children.Add(new Border{Background=Surface,Child=original,CornerRadius=new(5),Margin=new(1,6,1,8)});
        foreach(var (choice,name,value) in new[]{("local","保留本机",item.local),("remote","采用对方",item.remote)})
        {
            bool selected=choice==row.Decision;
            var button=Btn("",()=>Decide(choice));
            Picked(button,selected);
            button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            button.Name=choice=="local"?"KeepLocal":"TakePeer";
            button.Margin=new(1,3,1,5);
            var content=new StackPanel();
            var heading=Label(name+(selected?"   ✓ 已选择":""),14);
            heading.FontWeight=FontWeights.SemiBold;
            heading.Foreground=selected?Gold:Brushes.White;
            content.Children.Add(heading);
            var body=Label(value,14);body.Margin=new(2,0,2,6);
            content.Children.Add(body);
            button.Content=content;
            System.Windows.Automation.AutomationProperties.SetName(button,name+" "+value);
            detail.Children.Add(button);
        }
    }
}
