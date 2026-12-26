using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using static RoomVisual;

// The project runs as a hook in the original editor. Explicit templates avoid
// inheriting the editor's model-bound button and list styles.
internal static class RoomVisual
{
    internal static Brush Paint(string color)
    {
        var brush=(SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }
    internal static readonly FontFamily UiFont=new("Microsoft YaHei UI");
    internal static readonly Brush Card=Paint("#323339"),Muted=Paint("#C2C3CB"),Gold=Paint("#FFCF78"),
        Surface=Paint("#202127"),Ink=Paint("#302819"),PanelFace=Paint("#2A2B32"),Danger=Paint("#FA9F88");
    private static readonly ControlTemplate ButtonFace=(ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Border x:Name="bg" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
            BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="5" Padding="{TemplateBinding Padding}">
            <ContentPresenter VerticalAlignment="Center" HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="bg" Property="Opacity" Value="0.86"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="bg" Property="Opacity" Value="0.70"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="bg" Property="Opacity" Value="0.42"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    private static readonly ControlTemplate ItemFace=(ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ListBoxItem">
          <Border x:Name="frame" Background="Transparent" BorderThickness="0" CornerRadius="5">
            <ContentPresenter VerticalAlignment="Center" HorizontalAlignment="Stretch"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="frame" Property="Background" Value="#34363E"/></Trigger>
            <Trigger Property="IsSelected" Value="True"><Setter TargetName="frame" Property="Background" Value="#504536"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    internal static TextBlock Label(string text,double size=14,bool dim=false)=>new(){Style=null,Text=text,FontFamily=UiFont,
        TextWrapping=TextWrapping.Wrap,FontSize=Math.Max(14,size),LineHeight=Math.Max(22,size+8),
        LineStackingStrategy=LineStackingStrategy.BlockLineHeight,Margin=new(2,3,2,3),Foreground=dim?Muted:Brushes.White,
        VerticalAlignment=VerticalAlignment.Center};
    internal static TextBox Input(string value,int max=24)=>new(){Style=null,Text=value,MaxLength=max,FontFamily=UiFont,
        Background=Surface,Foreground=Brushes.White,CaretBrush=Brushes.White,BorderBrush=Paint("#555763"),
        VerticalContentAlignment=VerticalAlignment.Center,FontSize=14,Padding=new(9,4,9,4),MinHeight=34,Margin=new(2,1,2,5)};
    internal static Button Btn(string content,Action? action=null,bool accent=false)
    {
        var b=new Button{Style=null,Template=ButtonFace,Content=content,MinHeight=38,FontSize=14,FontFamily=UiFont,
            HorizontalContentAlignment=HorizontalAlignment.Center,Padding=new(11,6,11,6),Cursor=Cursors.Hand,
            Foreground=accent?Ink:Brushes.White,Background=accent?Gold:Paint("#42434B"),BorderThickness=new(0),
            Margin=new(2,0,2,0)};
        if(action!=null)b.Click+=(_,_)=>action();
        return b;
    }
    internal static void Picked(Button b,bool selected)
    {
        b.BorderThickness=new Thickness(1);
        b.Foreground=selected?Gold:Brushes.White;
        b.BorderBrush=selected?Paint("#D3AE6B"):Paint("#494B55");
        b.Background=selected?Paint("#504435"):Card;
    }
    internal static ComboBox AddressSelector()
    {
        // Keep standard ComboBox behaviour (mouse capture, keyboard, popup)
        // while matching the dark WPF header and text fields.
        var picker=new ComboBox{Style=null,MinHeight=34,Margin=new(2,1,2,5),FontSize=14,FontFamily=UiFont,
            Foreground=Brushes.White,MaxDropDownHeight=220};
        picker.Template=(ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
              xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ComboBox">
              <Grid>
                <ToggleButton Style="{x:Null}" Focusable="False" ClickMode="Press"
                    IsChecked="{Binding IsDropDownOpen,Mode=TwoWay,RelativeSource={RelativeSource TemplatedParent}}">
                  <ToggleButton.Template><ControlTemplate TargetType="ToggleButton">
                    <Border x:Name="face" Background="#202127" BorderBrush="#555763" BorderThickness="1">
                      <Path Stroke="#CBCBD0" HorizontalAlignment="Right" VerticalAlignment="Center"
                        StrokeThickness="1.5" Margin="0,0,12,0" Data="M0,0 L5,5 10,0"/>
                    </Border>
                    <ControlTemplate.Triggers>
                      <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="face" Property="BorderBrush" Value="#D3AE6B"/></Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate></ToggleButton.Template>
                </ToggleButton>
                <TextBlock Style="{x:Null}" Margin="10,0,29,0" Foreground="White" VerticalAlignment="Center"
                    TextTrimming="CharacterEllipsis" Text="{Binding SelectedItem,RelativeSource={RelativeSource TemplatedParent}}"
                    IsHitTestVisible="False"/>
                <Popup Name="PART_Popup" Placement="Bottom" AllowsTransparency="True" Focusable="False"
                    IsOpen="{TemplateBinding IsDropDownOpen}">
                  <Border Background="#23252A" BorderBrush="#53555C" BorderThickness="1"
                    MinWidth="{Binding ActualWidth,RelativeSource={RelativeSource TemplatedParent}}"
                    MaxHeight="{TemplateBinding MaxDropDownHeight}">
                    <ScrollViewer HorizontalScrollBarVisibility="Disabled" VerticalScrollBarVisibility="Auto">
                      <ItemsPresenter/>
                    </ScrollViewer>
                  </Border>
                </Popup>
              </Grid>
            </ControlTemplate>
            """);
        picker.ItemContainerStyle=(Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ComboBoxItem">
              <Setter Property="Foreground" Value="White"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ComboBoxItem">
                    <Border x:Name="tile" Background="Transparent" Padding="9,7">
                      <ContentPresenter/>
                    </Border>
                    <ControlTemplate.Triggers>
                      <Trigger Property="IsSelected" Value="True"><Setter TargetName="tile" Property="Background" Value="#594933"/></Trigger>
                      <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="tile" Property="Background" Value="#42444E"/></Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """);
        return picker;
    }
    internal static ListBox ListSurface(string title)
    {
        var style=new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.TemplateProperty,ItemFace));
        var list=new ListBox{Style=null,Background=Surface,HorizontalContentAlignment=HorizontalAlignment.Stretch,
            BorderThickness=new(0),ItemContainerStyle=style,Padding=new(4),Foreground=Brushes.White};
        AutomationProperties.SetName(list,title);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        ScrollViewer.SetCanContentScroll(list,true);
        VirtualizingPanel.SetIsVirtualizing(list,true);
        VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(list,ScrollUnit.Pixel);
        return list;
    }
}

// No invitation is created while this panel is open. Keep the direct choices
// separate from the transitive closure so that a dependency can never be hidden.
internal sealed class RoomPicker : Grid
{
    private sealed record Resource(string Key,string Group,string Category,string Name,
        string Id,string Family,string[] Dependencies,string? Warning)
    {
        internal string Caption=>string.IsNullOrWhiteSpace(Name)?"未命名":Name;
        internal string Code=>string.IsNullOrEmpty(Family)||Family=="0" ? Id : Family+"/"+Id;
        internal string Search=>Group+" "+Category+" "+Caption+" "+Code+" "+Key;
    }
    private sealed class Row(Resource[] items,string name,int depth,string group,Resource? resource=null)
        : INotifyPropertyChanged
    {
        internal readonly Resource[] Resources=items;
        internal readonly Resource? Item=resource;
        internal readonly List<Row> Children=[];
        internal Resource[] Matches=items;
        internal bool Open;
        internal bool Expanded;
        public string Title {get;}=name;
        public int Depth {get;}=depth;
        public Thickness Inset=>new(10+Depth*21,0,8,0);
        public string Tip {get;set;}=name;
        public string? Summary {get;set;}
        public string? Badge {get;set;}
        public bool? Selected {get;set;}
        public Visibility Mark=>Item==null?Visibility.Visible:Visibility.Hidden;
        public Visibility Icon=>Depth==0?Visibility.Visible:Visibility.Collapsed;
        public Geometry Arrow=>Expanded?Down:Right;
        public Geometry Picture=>group switch
        {
            "服务器节点图"=>Graph,"客户端节点图"=>Client,"客户端脚本"=>Script,
            "信号"=>Signal,"复合节点"=>Compound,_=>Table
        };
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Changed()=>PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
    }

    private static readonly Geometry Right=Geometry.Parse("M1,0 L7,5 1,10 Z");
    private static readonly Geometry Down=Geometry.Parse("M0,2 L10,2 5,8 Z");
    private static readonly Geometry Graph=Geometry.Parse("M3,2 H10 V7 H3 Z M14,9 H21 V14 H14 Z M3,16 H10 V21 H3 Z M10,4 H17 V9 M14,11 H6 V16");
    private static readonly Geometry Client=Geometry.Parse("M3,1 H10 V6 H3 Z M10,4 H17 V8 M5,15 H1 V10 H6 M8,8 H22 V18 H8 Z M15,18 V21 M11,21 H19");
    private static readonly Geometry Script=Geometry.Parse("M4,1 H15 L20,6 V21 H4 Z M15,1 V6 H20 M10,10 L7,13 10,16 M14,10 L17,13 14,16");
    private static readonly Geometry Signal=Geometry.Parse("M10,11 A2,2 0 1 1 14,11 A2,2 0 1 1 10,11 M12,13 V21 M8,6 Q2,11 8,16 M16,6 Q22,11 16,16 M5,3 Q-3,11 5,19 M19,3 Q27,11 19,19");
    private static readonly Geometry Compound=Geometry.Parse("M12,1 L22,6 V17 L12,22 2,17 V6 Z M2,6 L12,12 22,6 M12,12 V22 M7,4 L17,9");
    private static readonly Geometry Table=Geometry.Parse("M2,3 H22 V21 H2 Z M2,9 H22 M2,15 H22 M9,9 V21");
    private static readonly DataTemplate RowTemplate=(DataTemplate)XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="row" CornerRadius="5" Background="Transparent">
            <Grid Margin="{Binding Inset}" MinHeight="54">
              <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition Width="36"/></Grid.ColumnDefinitions>
              <Button Style="{x:Null}" Cursor="Hand" ToolTip="{Binding Tip}" AutomationProperties.Name="{Binding Title}" FontFamily="Microsoft YaHei UI">
                <Button.Template><ControlTemplate TargetType="Button">
                  <Grid Background="Transparent">
                    <Grid.ColumnDefinitions>
                      <ColumnDefinition Width="17"/><ColumnDefinition Width="Auto"/>
                      <ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/>
                    </Grid.ColumnDefinitions>
                    <Path Data="{Binding Arrow}" Stretch="Uniform" Width="10" Height="10" HorizontalAlignment="Left"
                       Fill="#C4C5CB" Visibility="{Binding Mark}"/>
                    <Path Grid.Column="1" Data="{Binding Picture}" Stretch="Uniform" Stroke="#FFCC71" StrokeThickness="2.1"
                       StrokeLineJoin="Round" StrokeStartLineCap="Round" StrokeEndLineCap="Round"
                       Width="24" Height="24" Margin="1,0,10,0" Visibility="{Binding Icon}"/>
                    <StackPanel Grid.Column="2" VerticalAlignment="Center" Margin="0,5">
                      <TextBlock Style="{x:Null}" Text="{Binding Title}" Foreground="#EEEEF2" FontFamily="Microsoft YaHei UI" FontSize="15" FontWeight="SemiBold"
                        LineHeight="24" LineStackingStrategy="BlockLineHeight" TextTrimming="CharacterEllipsis"/>
                      <TextBlock Style="{x:Null}" Text="{Binding Summary}" Foreground="#C0C1C9" FontFamily="Microsoft YaHei UI" FontSize="13"
                        LineHeight="21" LineStackingStrategy="BlockLineHeight" TextTrimming="CharacterEllipsis"/>
                    </StackPanel>
                    <TextBlock Grid.Column="3" Style="{x:Null}" Text="{Binding Badge}" VerticalAlignment="Center"
                       Margin="8,0,4,0" Foreground="#EFCA84" FontSize="13" FontFamily="Microsoft YaHei UI"/>
                  </Grid>
                </ControlTemplate></Button.Template>
              </Button>
              <CheckBox Grid.Column="1" IsChecked="{Binding Selected,Mode=OneWay}" IsThreeState="True" Style="{x:Null}"
                   ToolTip="{Binding Tip}" Cursor="Hand" AutomationProperties.Name="{Binding Title}">
                <CheckBox.Template><ControlTemplate TargetType="CheckBox">
                  <Grid Background="Transparent">
                    <Border x:Name="frame" Background="#222329" BorderThickness="1.3" BorderBrush="#888B93"
                       Height="19" Width="19" CornerRadius="3">
                      <Path Name="tick" Visibility="Collapsed" Stroke="#302920" StrokeThickness="2" StrokeLineJoin="Round"
                          Height="10" Width="13" Stretch="Uniform" Data="M1,5 L5,9 12,1" />
                    </Border>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="frame" Property="BorderBrush" Value="#F7CD79"/></Trigger>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="frame" Property="Background" Value="#FFD277"/>
                      <Setter TargetName="frame" Property="BorderBrush" Value="#FFD277"/>
                      <Setter TargetName="tick" Property="Visibility" Value="Visible"/>
                    </Trigger>
                    <Trigger Property="IsChecked" Value="{x:Null}">
                      <Setter TargetName="frame" Property="Background" Value="#E5C381"/>
                      <Setter TargetName="frame" Property="BorderBrush" Value="#E5C381"/>
                      <Setter TargetName="tick" Property="Visibility" Value="Visible"/>
                      <Setter TargetName="tick" Property="Data" Value="M1,4 H11 V5 H1 Z"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate></CheckBox.Template>
              </CheckBox>
            </Grid>
          </Border>
          <DataTemplate.Triggers>
            <Trigger SourceName="row" Property="IsMouseOver" Value="True"><Setter TargetName="row" Property="Background" Value="#393B42"/></Trigger>
          </DataTemplate.Triggers>
        </DataTemplate>
        """);

    private readonly Dictionary<string,Resource> resources;
    private readonly List<Row> roots=[];
    private readonly HashSet<string> direct;
    private readonly HashSet<string> required=[];
    private readonly TextBox query=Input("",150);
    private readonly ListBox list=ListSurface("共享资源");
    private readonly TextBlock count=Label("",13,true),empty=Label("未找到匹配的资源",14,true);
    private readonly Button deps,all,confirm;
    private Resource[] visible=[];
    internal string[] DirectKeys=>direct.Order().ToArray();
    private bool extraOnly;
    private static readonly string[] Kinds=["服务器节点图","客户端节点图","客户端脚本","信号","复合节点","结构体"];
    private static string Field(JsonElement row,string key)=>
        row.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?value.ToString():"";
    internal RoomPicker(JsonElement catalog,IEnumerable<string> chosen,Action<string[],string[]> done,
        Action cancel)
    {
        resources=new(StringComparer.Ordinal);
        foreach(var row in catalog.GetProperty("graphs").EnumerateArray())
        {
            string cat=Field(row,"category"),group=Field(row,"group");
            if(string.IsNullOrWhiteSpace(group))group="其他资源";
            string[] dependencies=row.TryGetProperty("dependencies",out var deps)&&deps.ValueKind==JsonValueKind.Array
                ?deps.EnumerateArray().Select(t=>t.GetString()!).ToArray():[];
            var resource=new Resource(Field(row,"key"),group,cat,Field(row,"name"),
                Field(row,"id"),Field(row,"family"),dependencies,Field(row,"warning"));
            resources.Add(resource.Key,resource);
        }
        direct=chosen.Where(resources.ContainsKey).ToHashSet(StringComparer.Ordinal);
        foreach(string group in Kinds.Concat(resources.Values.Select(r=>r.Group)).Distinct())
        {
            Resource[] items=resources.Values.Where(v=>v.Group==group).ToArray();
            if(items.Length==0)continue;
            var root=new Row(items,group,0,group);
            roots.Add(root);
            foreach(var category in items.GroupBy(i=>i.Category))
            {
                var parent=root;
                if(!string.IsNullOrWhiteSpace(category.Key) && group!=category.Key)
                {
                    parent=new(category.ToArray(),category.Key,1,group);
                    root.Children.Add(parent);
                }
                foreach(var item in category)
                    parent.Children.Add(new Row([item],item.Caption,parent.Depth+1,group,item));
            }
        }

        RowDefinitions.Add(new(){Height=GridLength.Auto});
        RowDefinitions.Add(new());
        RowDefinitions.Add(new(){Height=GridLength.Auto});
        RowDefinitions.Add(new(){Height=GridLength.Auto});
        var search=new DockPanel{Margin=new(0,0,0,8)};
        query.Name="RoomResourceSearch";query.Height=35;query.ToolTip="搜索名称、编号、类别或图族";
        AutomationProperties.SetName(query,"搜索名称或编号");
        query.TextChanged+=(_,_)=>Rebuild();
        all=Btn("全选",()=>Toggle(visible));
        all.MinWidth=96;DockPanel.SetDock(all,Dock.Right);search.Children.Add(all);
        var caption=Label("搜索名称或编号",13,true);
        caption.Margin=new(2,0,12,0);DockPanel.SetDock(caption,Dock.Left);
        search.Children.Add(caption);search.Children.Add(query);Children.Add(search);
        list.ItemTemplate=RowTemplate;
        list.AddHandler(ButtonBase.ClickEvent,new RoutedEventHandler(Click),true);
        list.PreviewKeyDown+=Navigate;
        SetRow(list,1);Children.Add(list);
        empty.HorizontalAlignment=HorizontalAlignment.Center;empty.IsHitTestVisible=false;
        SetRow(empty,1);Children.Add(empty);
        var tally=new DockPanel{Margin=new(0,7,0,7)};
        deps=Btn("查看依赖",()=>{extraOnly=!extraOnly;query.Text="";Rebuild();});
        deps.MinWidth=105;DockPanel.SetDock(deps,Dock.Right);tally.Children.Add(deps);
        tally.Children.Add(count);SetRow(tally,2);Children.Add(tally);
        var bottom=new Grid();
        for(int i=0;i<3;i++)bottom.ColumnDefinitions.Add(new());
        var clear=Btn("清空",()=>{direct.Clear();extraOnly=false;query.Clear();Rebuild();});
        var back=Btn("取消",cancel);
        confirm=Btn("确认选择",()=>done(direct.Order().ToArray(),required.Order().ToArray()),true);
        confirm.Name="ConfirmResourceSelection";
        SetColumn(back,1);SetColumn(confirm,2);
        bottom.Children.Add(clear);bottom.Children.Add(back);bottom.Children.Add(confirm);
        SetRow(bottom,3);Children.Add(bottom);
        Rebuild();
    }
    private void Navigate(object sender,KeyEventArgs e)
    {
        if(list.SelectedItem is not Row row || e.OriginalSource is ButtonBase)return;
        switch(e.Key)
        {
            case Key.Space:Toggle(row.Matches);break;
            case Key.Left:case Key.Right:
                row.Open=e.Key==Key.Right;Rebuild(false,row);break;
            default:return;
        }
        e.Handled=true;
    }
    private void Click(object sender,RoutedEventArgs e)
    {
        if(e.OriginalSource is not ButtonBase {DataContext:Row row} b)return;
        e.Handled=true;
        if(b is CheckBox || row.Item!=null) Toggle(row.Matches);
        else {row.Open=!row.Expanded;Rebuild(false,row);}
    }
    private void Toggle(Resource[] rows)
    {
        if(rows.Length==0)return;
        bool add=rows.Any(r=>!direct.Contains(r.Key));
        foreach(var r in rows)
        {
            if(add)direct.Add(r.Key);else direct.Remove(r.Key);
        }
        Rebuild(false);
    }
    private void Rebuild(bool reset=true,Row? clicked=null)
    {
        if(reset)newSearch.Clear();
        required.Clear();
        var queue=new Queue<string>(direct);
        while(queue.TryDequeue(out var key))
            if(required.Add(key)&&resources.TryGetValue(key,out var resource))
                foreach(var dep in resource.Dependencies)queue.Enqueue(dep);
        var extras=required.Count-direct.Count;
        if(extras==0)extraOnly=false;
        var term=query.Text.Trim();
        bool filter=extraOnly||term.Length!=0;
        bool IsVisibleItem(Resource r)=>
            (!extraOnly || required.Contains(r.Key)&&!direct.Contains(r.Key)) &&
            (term.Length==0||r.Search.Contains(term,StringComparison.OrdinalIgnoreCase));
        var rows=new List<Row>();
        void Append(Row row)
        {
            row.Matches=filter?row.Resources.Where(IsVisibleItem).ToArray():row.Resources;
            if(row.Matches.Length==0)return;
            int n=row.Matches.Count(v=>direct.Contains(v.Key));
            int depCount=row.Matches.Count(v=>required.Contains(v.Key))-n;
            row.Selected=n==0?false:n==row.Matches.Length?true:null;
            if(clicked==row && filter)newSearch[row]=row.Open;
            row.Expanded=filter?newSearch.GetValueOrDefault(row,true):row.Open;
            if(row.Item is {} leaf)
            {
                string tip=leaf.Group+" · "+leaf.Caption+"  "+leaf.Code;
                var depNames=leaf.Dependencies.Select(k=>resources.TryGetValue(k,out var d)?d.Caption:k).ToArray();
                if(depNames.Length>0)tip+="\n依赖　"+string.Join("、",depNames.Take(16))+(depNames.Length>16?" 等":"");
                if(leaf.Warning?.Length>0)tip+="\n"+leaf.Warning;
                row.Tip=tip;
                row.Summary=leaf.Code;
                row.Badge=depCount>0?"自动包含":leaf.Warning?.Length>0?"检查依赖":depNames.Length>0?$"依赖 {depNames.Length} 项":"";
            }
            else
            {
                row.Summary=$"已选择 {n}/{row.Matches.Length} 项"+(depCount>0?$"    自动包含 {depCount} 项":"");
                row.Badge=extraOnly?"依赖项":filter?"匹配项":"";
                row.Tip=row.Title+"    "+row.Summary;
            }
            row.Changed();rows.Add(row);
            if(row.Expanded)foreach(var child in row.Children)Append(child);
        }
        foreach(var root in roots)Append(root);
        visible=resources.Values.Where(IsVisibleItem).ToArray();
        all.Content=(visible.Length>0&&visible.All(v=>direct.Contains(v.Key))?"取消全选":"全选")+(filter?"匹配项":"");
        all.IsEnabled=visible.Length>0;
        all.Visibility=extraOnly?Visibility.Collapsed:Visibility.Visible;
        empty.Text=resources.Count==0?"当前存档暂无可用资源，保存后请刷新目录":"未找到匹配的资源";
        empty.Visibility=rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        deps.Content=extraOnly?"返回全部":"查看依赖";
        deps.IsEnabled=extras>0;
        confirm.IsEnabled=direct.Count>0;
        count.Text=$"直接选择 {direct.Count} 项    自动包含 {extras} 项    合计 {required.Count} 项";
        if(list.ItemsSource is not List<Row> old || !old.SequenceEqual(rows))
        {
            var selected=list.SelectedItem;
            var scroll=GraphPicture.Children<ScrollViewer>(list).FirstOrDefault();
            double top=scroll?.VerticalOffset??0;
            list.ItemsSource=rows;
            if(selected is Row prev && rows.Contains(prev))list.SelectedItem=prev;
            scroll?.ScrollToVerticalOffset(reset?0:top);
        }
    }
    private readonly Dictionary<Row,bool> newSearch=[];
}
