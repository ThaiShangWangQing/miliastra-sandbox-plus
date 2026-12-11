using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Text.RegularExpressions;

internal sealed record NoteEdit(string Name,List<NoteRun> Before,List<NoteRun> After);

// A small note-style editor: the toolbar mirrors what a note app offers (character
// formatting, colour/highlight, font family/size, lists, images, links) and keeps a
// journal of user operations so every toolbar action can become its own undo step.
internal sealed class NoteDialog : Window
{
    private readonly RichTextBox editor=new()
    {
        AcceptsReturn=true,AcceptsTab=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,FontSize=16,
        BorderThickness=new Thickness(0),Padding=new Thickness(14,12,14,12),
        Background=Brushes.White,Foreground=new SolidColorBrush(Color.FromRgb(32,34,38))
    };
    private readonly TextBlock status=new(){FontSize=12,Foreground=new SolidColorBrush(Color.FromRgb(96,100,108)),Margin=new Thickness(14,0,0,0)};
    private readonly ComboBox family=new(){Width=138,Margin=new Thickness(0,0,5,5),Focusable=false,ToolTip="字体"};
    private readonly ComboBox size=new(){IsEditable=true,Width=68,Margin=new Thickness(0,0,5,5),ToolTip="字号（DIP）"};
    private readonly ComboBox colors=new(){Width=92,Margin=new Thickness(0,0,5,5),Focusable=false,ToolTip="文字颜色"};
    private readonly ComboBox highlights=new(){Width=92,Margin=new Thickness(0,0,5,5),Focusable=false,ToolTip="高亮颜色"};
    private readonly TextBox colorText=new(){Width=82,Margin=new Thickness(0,0,5,5),ToolTip="#RRGGBB"};
    private readonly Border colorPreview=new(){Width=26,Height=20,BorderThickness=new Thickness(1),
        BorderBrush=Brushes.Gray,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,8,5)};
    private bool suppress,textDirty;
    private InlineUIContainer? contextMedia;
    private List<NoteRun> lastSnapshot=[];
    private List<NoteRun>? textBefore;
    internal List<NoteRun>? Result {get;private set;}
    internal List<NoteEdit> Edits {get;}=[];

    internal NoteDialog(List<NoteRun> runs,double defaultSize)
    {
        editor.FontSize=defaultSize;
        Title="编辑富文本注释";
        Width=760;Height=540;MinHeight=360;MinWidth=560;ResizeMode=ResizeMode.CanResize;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Background=new SolidColorBrush(Color.FromRgb(247,248,250))};
        var toolbar=BuildToolbar();
        DockPanel.SetDock(toolbar,Dock.Top);
        root.Children.Add(toolbar);
        root.Children.Add(BuildFooter());
        var frame=new Border{Margin=new Thickness(12),Background=Brushes.White,CornerRadius=new CornerRadius(8),
            BorderBrush=new SolidColorBrush(Color.FromRgb(220,223,228)),BorderThickness=new Thickness(1)};
        frame.Child=editor;
        root.Children.Add(frame);
        Content=root;
        FillFamilies();
        FillSizes(defaultSize);
        FillPalette(colors,new[]{("默认",""),("红色","#C0392B"),("蓝色","#195DA8"),("绿色","#237B45"),
            ("紫色","#7635AB"),("橙色","#C05B00"),("灰色","#6B7078")});
        FillPalette(highlights,new[]{("无",""),("黄色","#FFF1A8"),("绿色","#D6F5D6"),("蓝色","#D9E9FF"),
            ("粉色","#FFD9E8"),("橙色","#FFE3C2")});
        colors.SelectionChanged+=(_,_)=>ApplyPalette(colors,TextElement.ForegroundProperty,Brushes.Black);
        highlights.SelectionChanged+=(_,_)=>ApplyPalette(highlights,TextElement.BackgroundProperty,Brushes.Transparent);
        editor.Document=BuildDocument(runs);
        DataObject.AddPastingHandler(editor,(_,e)=>{
            if(e.DataObject.GetDataPresent(DataFormats.UnicodeText))e.FormatToApply=DataFormats.UnicodeText;
            else if(e.DataObject.GetDataPresent(DataFormats.Bitmap))
            {
                try
                {
                    var source=new BitmapSourceConverter(e.DataObject);
                    if(source.Bitmap!=null)Insert(new NoteRun("",ImageData:source.Encode()));
                }
                catch(Exception ex){EditorEvents.Log("comment","PasteImageFailed",ex.GetBaseException().Message);}
                e.CancelCommand();
            }
            else e.CancelCommand();
        });
        editor.TextChanged+=(_,_)=>{if(!suppress){if(!textDirty){textBefore=lastSnapshot;textDirty=true;}UpdateStatus();}};
        editor.SelectionChanged+=(_,_)=>SyncFromSelection();
        editor.PreviewKeyDown+=EditorKeyDown;
        BuildMediaMenu();
        lastSnapshot=Snapshot();
        UpdateStatus();
        ContentRendered+=(_,_)=>{editor.Focus();editor.CaretPosition=editor.Document.ContentStart;};
    }

    private UIElement BuildToolbar()
    {
        var host=new Border{Padding=new Thickness(10,8,10,4),Background=Brushes.White,
            BorderBrush=new SolidColorBrush(Color.FromRgb(224,226,230)),BorderThickness=new Thickness(0,0,0,1)};
        var rows=new StackPanel();
        host.Child=rows;
        rows.Children.Add(Row(
            ToggleFor("加粗",()=>Apply("设置加粗",()=>EditingCommands.ToggleBold.Execute(null,editor)),"Ctrl+B"),
            ToggleFor("斜体",()=>Apply("设置斜体",()=>EditingCommands.ToggleItalic.Execute(null,editor)),"Ctrl+I"),
            ToggleFor("下划线",()=>Apply("设置下划线",()=>EditingCommands.ToggleUnderline.Execute(null,editor)),"Ctrl+U"),
            ToggleFor("删除线",()=>Apply("设置删除线",()=>ToggleDecoration(TextDecorations.Strikethrough)),"Ctrl+Shift+X"),
            Separator(),
            family,size,ButtonFor("应用",ApplyFontSize,"应用当前字号"),
            ButtonFor("清除格式",ClearFormat,"清除字符格式")));
        rows.Children.Add(Row(
            Label("颜色"),colors,colorText,colorPreview,
            ButtonFor("取色…",PickColor,"选择自定义颜色"),
            Separator(),
            Label("高亮"),highlights,
            Separator(),
            ButtonFor("左对齐",()=>ApplyAlignment("左对齐",TextAlignment.Left),"左对齐"),
            ButtonFor("居中",()=>ApplyAlignment("居中对齐",TextAlignment.Center),"居中对齐"),
            ButtonFor("右对齐",()=>ApplyAlignment("右对齐",TextAlignment.Right),"右对齐"),
            ButtonFor("两端对齐",()=>ApplyAlignment("两端对齐",TextAlignment.Justify),"两端对齐"),
            Separator(),
            ButtonFor("图片…",InsertImage,"插入图片、GIF 或 WebP"),
            ButtonFor("视频…",InsertVideo,"插入视频"),
            ButtonFor("链接…",EditLinkAction,"插入或编辑超链接"),
            ButtonFor("分割线",()=>Apply("插入分割线",()=>InsertText("\n────────\n")),"插入分割线")));
        return host;
    }

    private UIElement BuildFooter()
    {
        var bar=new DockPanel{Margin=new Thickness(14,0,14,10),LastChildFill=false};
        DockPanel.SetDock(bar,Dock.Bottom);
        var hint=new TextBlock{Text="Ctrl+B 加粗 · Ctrl+I 斜体 · Ctrl+U 下划线 · Ctrl+Enter 确定",
            FontSize=12,Foreground=new SolidColorBrush(Color.FromRgb(132,136,144)),VerticalAlignment=VerticalAlignment.Center};
        bar.Children.Add(hint);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=ButtonFor("确定",()=>{Result=Snapshot();DialogResult=true;},"保存注释");
        ok.IsDefault=true;
        var cancel=ButtonFor("取消",()=>DialogResult=false,"放弃本次编辑");
        cancel.IsCancel=true;
        buttons.Children.Add(ok);buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons,Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(status);
        return bar;
    }

    private static TextBlock Label(string text)=>new()
    {
        Text=text,FontSize=12,Foreground=new SolidColorBrush(Color.FromRgb(110,114,122)),
        VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,5,5)
    };
    private static Border Separator()=>new()
    {
        Width=1,Height=20,Background=new SolidColorBrush(Color.FromRgb(228,230,234)),
        Margin=new Thickness(5,2,7,7)
    };
    private static WrapPanel Row(params UIElement[] children)
    {
        var panel=new WrapPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,0,0,2)};
        foreach(var child in children)panel.Children.Add(child);
        return panel;
    }
    private static Button ButtonFor(string title,Action handler,string? tip=null)
    {
        var button=new Button{Content=title,Focusable=false,Padding=new Thickness(9,4,9,4),
            Margin=new Thickness(0,0,4,5),ToolTip=tip,Background=new SolidColorBrush(Color.FromRgb(248,249,251)),
            BorderBrush=new SolidColorBrush(Color.FromRgb(216,219,224)),BorderThickness=new Thickness(1)};
        button.Click+=(_,_)=>{handler();button.Focusable=false;};
        return button;
    }
    private static Button ToggleFor(string title,Action handler,string tip)=>ButtonFor(title,handler,tip);

    private void FillFamilies()
    {
        var candidates=new[]{"默认","微软雅黑","宋体","黑体","楷体","Segoe UI","Consolas","Arial"};
        foreach(var item in candidates)
            family.Items.Add(new ComboBoxItem{Content=item,Tag=item=="默认"?"":item});
        family.SelectedIndex=0;
        // Only an explicit user pick applies the style. Programmatic selection updates
        // (when the caret moves) must not re-apply anything.
        family.DropDownClosed+=(_,_)=>{
            if(suppress || family.SelectedItem is not ComboBoxItem item)return;
            var value=(string)item.Tag;
            Apply("设置字体",()=>editor.Selection.ApplyPropertyValue(TextElement.FontFamilyProperty,
                value.Length==0?editor.FontFamily:new FontFamily(value)));
        };
    }
    private void FillSizes(double defaultSize)
    {
        foreach(var value in new[]{10,11,12,14,16,18,20,24,28,32,40,48,64,72})size.Items.Add(value);
        size.Text=defaultSize.ToString("0.##");
        size.DropDownClosed+=(_,_)=>{if(!suppress && size.IsDropDownOpen==false)ApplyFontSize();};
        size.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){ApplyFontSize();e.Handled=true;}};
    }
    private void ApplyFontSize()
    {
        if(!double.TryParse(size.Text,out double value) || value<1 || value>35791)return;
        Apply("调整字号",()=>editor.Selection.ApplyPropertyValue(TextElement.FontSizeProperty,value));
    }
    private void FillPalette(ComboBox box,(string Label,string Hex)[] entries)
    {
        foreach(var (label,hex) in entries)
        {
            var item=new ComboBoxItem{Content=label,Tag=hex};
            if(hex.Length==7)item.Background=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            box.Items.Add(item);
        }
        box.SelectedIndex=0;
    }
    private void ApplyPalette(ComboBox box,DependencyProperty property,Brush fallback)
    {
        if(suppress || box.SelectedItem is not ComboBoxItem item)return;
        var hex=(string)item.Tag;
        var brush=hex.Length==0?fallback:new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        Apply(property==TextElement.BackgroundProperty?"设置高亮":"设置颜色",
            ()=>editor.Selection.ApplyPropertyValue(property,brush));
    }
    private void SyncFromSelection()
    {
        if(suppress)return;
        suppress=true;
        try
        {
            var inline=editor.CaretPosition.Parent as Inline;
            // When a range is selected the caret parent is the Paragraph, which has only
            // inherited defaults. Read the first selected inline so the toolbar reflects
            // the actual formatting of the selected text.
            if(editor.Selection.IsEmpty==false)
                inline=editor.Selection.Start.Paragraph?.Inlines.FirstInline ?? inline;
            var (bold,italic,underline,strike,color,highlight,fontSize,fontFamily)=ReadStyle(inline);
            var hex=color is SolidColorBrush c && c.Color!=Colors.Black?$"#{c.Color.R:X2}{c.Color.G:X2}{c.Color.B:X2}":"";
            colorText.Text=hex;
            colorPreview.Background=hex.Length==0?Brushes.Transparent:color;
            var currentSize=fontSize;
            if(!size.IsKeyboardFocusWithin)size.Text=currentSize.ToString("0.##");
            family.SelectedIndex=0;
            if(fontFamily is {Length:>0} && !fontFamily.Equals(DefaultFamily,StringComparison.OrdinalIgnoreCase))
                for(int i=0;i<family.Items.Count;i++)
                    if(family.Items[i] is ComboBoxItem item && string.Equals((string)item.Tag,fontFamily,StringComparison.OrdinalIgnoreCase))
                    {family.SelectedIndex=i;break;}
        }
        finally{suppress=false;}
    }
    // EditingCommands' alignment commands only work while the editor owns focus, which a
    // toolbar click can take away. Apply TextAlignment to every touched paragraph directly.
    private void ApplyAlignment(string name,TextAlignment alignment)
    {
        Apply(name,()=>{
            // A comment is a short note; applying the chosen alignment to every paragraph
            // is predictable and also covers selections that span paragraph boundaries.
            foreach(var block in editor.Document.Blocks)
                if(block is Paragraph paragraph)paragraph.TextAlignment=alignment;
        });
    }
    private void ClearFormat()
    {
        Apply("清除格式",()=>{
            var selection=editor.Selection;
            selection.ApplyPropertyValue(TextElement.FontWeightProperty,FontWeights.Normal);
            selection.ApplyPropertyValue(TextElement.FontStyleProperty,FontStyles.Normal);
            selection.ApplyPropertyValue(Inline.TextDecorationsProperty,null);
            selection.ApplyPropertyValue(TextElement.ForegroundProperty,editor.Foreground);
            selection.ApplyPropertyValue(TextElement.BackgroundProperty,Brushes.Transparent);
            selection.ApplyPropertyValue(TextElement.FontSizeProperty,editor.FontSize);
            selection.ApplyPropertyValue(TextElement.FontFamilyProperty,editor.FontFamily);
        });
    }
    private void PickColor()
    {
        using var picker=new System.Windows.Forms.ColorDialog{FullOpen=true,Color=System.Drawing.Color.FromArgb(32,64,128)};
        if(picker.ShowDialog()!=System.Windows.Forms.DialogResult.OK)return;
        colorText.Text=$"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
        colorPreview.Background=new SolidColorBrush(Color.FromRgb(picker.Color.R,picker.Color.G,picker.Color.B));
        Apply("设置颜色",()=>editor.Selection.ApplyPropertyValue(TextElement.ForegroundProperty,
            new SolidColorBrush(Color.FromRgb(picker.Color.R,picker.Color.G,picker.Color.B))));
        editor.Focus();
    }
    private void Apply(string name,Action action)
    {
        FlushText();
        var before=Snapshot();
        suppress=true;
        try{action();}
        catch(Exception ex){MessageBox.Show(this,ex.GetBaseException().Message,"编辑注释");return;}
        finally{suppress=false;}
        var after=Snapshot();
        if(!after.SequenceEqual(before))
        {
            Edits.Add(new NoteEdit(name,before,after));
            lastSnapshot=after;
        }
        UpdateStatus();
    }
    // Consecutive typing is one "输入文字" step. A formatting action first closes that
    // step, so the undo history reads like the user's own operations.
    private void FlushText()
    {
        if(!textDirty)return;
        textDirty=false;
        var before=textBefore??lastSnapshot;
        var after=Snapshot();
        if(!after.SequenceEqual(before))
        {
            Edits.Add(new NoteEdit("输入文字",before,after));
            lastSnapshot=after;
        }
    }
    private void ToggleDecoration(TextDecorationCollection decoration)
    {
        var chain=new List<DependencyObject>();
        for(DependencyObject? current=editor.CaretPosition.Parent;current!=null;current=LogicalTreeHelper.GetParent(current))
        {
            chain.Add(current);
            if(current is Paragraph)break;
        }
        bool on=chain.OfType<Inline>().Any(i=>i.TextDecorations!=null && i.TextDecorations.Any(d=>d.Location==decoration[0].Location)
            || i is Hyperlink);
        editor.Selection.ApplyPropertyValue(Inline.TextDecorationsProperty,on?null:decoration);
    }
    private void InsertText(string text)
    {
        editor.Selection.Text=text;
        editor.CaretPosition=editor.Selection.End;
        editor.Focus();
    }
    private void InsertImage()
    {
        var pick=new Microsoft.Win32.OpenFileDialog{Filter="图片|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.tif;*.tiff"};
        if(pick.ShowDialog(this)!=true)return;
        try
        {
            var data=Convert.ToBase64String(File.ReadAllBytes(pick.FileName));
            Apply("插入图片",()=>Insert(new NoteRun("",ImageData:data)));
        }
        catch(Exception ex){MessageBox.Show(this,ex.GetBaseException().Message,"无法插入图片");}
    }
    private void InsertVideo()
    {
        var pick=new Microsoft.Win32.OpenFileDialog{Filter="视频|*.mp4;*.webm;*.mov;*.m4v;*.avi;*.wmv"};
        if(pick.ShowDialog(this)!=true)return;
        try
        {
            var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BeyondEditorMCP","media");
            Directory.CreateDirectory(directory);
            var bytes=File.ReadAllBytes(pick.FileName);
            var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];
            var target=Path.Combine(directory,hash+Path.GetExtension(pick.FileName).ToLowerInvariant());
            if(!File.Exists(target))File.WriteAllBytes(target,bytes);
            Apply("插入视频",()=>Insert(new NoteRun("",ImageWidth:480,ImageHeight:270,VideoPath:target)));
        }
        catch(Exception ex){MessageBox.Show(this,ex.GetBaseException().Message,"无法插入视频");}
    }
    private void Insert(NoteRun data)
    {
        var inline=data.Inline(editor,true);
        editor.Selection.Text="";
        var position=editor.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
        if(position.Paragraph==null)throw new InvalidOperationException("请选择一个注释段落");
        var marker=new Run("",position);
        var list=marker.SiblingInlines!;
        list.InsertBefore(marker,inline);
        editor.CaretPosition=marker.ContentStart;
        editor.Focus();
    }
    private void EditLinkAction()
    {
        FlushText();
        var before=Snapshot();
        if(!EditLink())return;
        var after=Snapshot();
        if(!after.SequenceEqual(before)){Edits.Add(new NoteEdit("设置超链接",before,after));lastSnapshot=after;}
        UpdateStatus();
    }
    private bool EditLink()
    {
        var current=editor.CaretPosition.Parent as DependencyObject;
        while(current is Inline && current is not Hyperlink)current=LogicalTreeHelper.GetParent(current);
        var old=current as Hyperlink;
        var selected=old==null?editor.Selection.Text:new TextRange(old.ContentStart,old.ContentEnd).Text;
        var label=new TextBox{Text=selected,Margin=new Thickness(0,4,0,10)};
        var address=new TextBox{Text=old?.NavigateUri?.AbsoluteUri??(NoteRun.Web(selected,out _)?selected:""),Margin=new Thickness(0,4,0,10)};
        var panel=new StackPanel{Margin=new Thickness(12)};
        panel.Children.Add(new TextBlock{Text="显示文字"});panel.Children.Add(label);
        panel.Children.Add(new TextBlock{Text="网址（http 或 https）"});panel.Children.Add(address);
        var ok=new Button{Content="插入 / 更新",IsDefault=true,HorizontalAlignment=HorizontalAlignment.Right,
            Padding=new Thickness(12,4,12,4)};
        panel.Children.Add(ok);
        var dialog=new Window{Title="注释超链接",Content=panel,Width=450,SizeToContent=SizeToContent.Height,
            Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        ok.Click+=(_,_)=>{if(NoteRun.Web(address.Text.Trim(),out _))dialog.DialogResult=true;
            else MessageBox.Show(dialog,"请输入有效的 HTTP 或 HTTPS 网址。");};
        if(dialog.ShowDialog()!=true)return false;
        string caption=string.IsNullOrWhiteSpace(label.Text)?address.Text.Trim():label.Text;
        string fallback=old?.Tag is NoteRun note?note.Text:(WebText.IsMatch(selected)?"":selected);
        suppress=true;
        try
        {
            if(old!=null)
            {
                var siblings=old.SiblingInlines!;
                var marker=new Run();siblings.InsertBefore(old,marker);siblings.Remove(old);
                editor.CaretPosition=marker.ContentStart;
            }
            Insert(new NoteRun(fallback,Href:address.Text.Trim(),Label:caption));
        }
        finally{suppress=false;}
        return true;
    }
    private void BuildMediaMenu()
    {
        var menu=new ContextMenu();
        var cut=new MenuItem{Header="剪切",Command=ApplicationCommands.Cut,CommandTarget=editor};
        var copy=new MenuItem{Header="复制",Command=ApplicationCommands.Copy,CommandTarget=editor};
        var paste=new MenuItem{Header="粘贴",Command=ApplicationCommands.Paste,CommandTarget=editor};
        var delete=new MenuItem{Header="删除图片/视频"};
        delete.Click+=(_,_)=>DeleteMedia(contextMedia);
        menu.Items.Add(cut);
        menu.Items.Add(copy);
        menu.Items.Add(paste);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);
        editor.ContextMenu=menu;
        editor.ContextMenuOpening+=(_,e)=>{
            contextMedia=MediaUnderPointer(Mouse.GetPosition(editor))??MediaAtCaret();
            delete.IsEnabled=contextMedia!=null;
        };
    }
    private InlineUIContainer? MediaUnderPointer(Point point)
    {
        var hit=editor.InputHitTest(point) as DependencyObject;
        while(hit!=null)
        {
            if(hit is FrameworkElement element && element.GetValue(NoteImage.OwnerProperty) is InlineUIContainer media)
                return media;
            hit=VisualTreeHelper.GetParent(hit);
        }
        return null;
    }
    private InlineUIContainer? MediaAtCaret()
    {
        var before=editor.CaretPosition.GetAdjacentElement(LogicalDirection.Backward) as InlineUIContainer;
        if(before!=null && InDocument(before))return before;
        var after=editor.CaretPosition.GetAdjacentElement(LogicalDirection.Forward) as InlineUIContainer;
        return after!=null && InDocument(after)?after:null;
    }
    private InlineUIContainer? MediaInSelection()
    {
        if(editor.Selection.IsEmpty)return null;
        var start=editor.Selection.Start;
        var end=editor.Selection.End;
        foreach(var block in editor.Document.Blocks)
        {
            if(block is not Paragraph paragraph)continue;
            foreach(var inline in AllInlines(paragraph.Inlines))
                if(inline is InlineUIContainer media &&
                   media.ContentStart.CompareTo(end)<=0 && media.ContentEnd.CompareTo(start)>=0)
                    return media;
        }
        return null;
    }
    private static IEnumerable<Inline> AllInlines(InlineCollection inlines)
    {
        foreach(var inline in inlines)
        {
            yield return inline;
            if(inline is Span span)
                foreach(var child in AllInlines(span.Inlines))yield return child;
        }
    }
    private bool InDocument(Inline inline)
    {
        for(DependencyObject? current=inline;current!=null;current=LogicalTreeHelper.GetParent(current))
            if(ReferenceEquals(current,editor.Document))return true;
        return false;
    }
    private void DeleteMedia(InlineUIContainer? media)
    {
        if(media==null || !InDocument(media))return;
        Apply("删除图片/视频",()=>RemoveMedia(media));
        editor.Focus();
    }
    private static void RemoveMedia(InlineUIContainer media)
    {
        media.SiblingInlines?.Remove(media);
        if(ReferenceEquals(NoteImage.SelectedInline,media))NoteImage.ClearSelection();
    }
    private void EditorKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key is Key.Delete or Key.Back)
        {
            var media=NoteImage.SelectedInline;
            if(media==null || !InDocument(media))media=MediaInSelection()??MediaAtCaret();
            if(media!=null && InDocument(media))
            {
                Apply("删除图片/视频",()=>{
                    RemoveMedia(media);
                    if(!editor.Selection.IsEmpty)editor.Selection.Text="";
                });
                e.Handled=true;
                return;
            }
        }
        if(e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control)
        {
            Result=Snapshot();
            DialogResult=true;
            e.Handled=true;
        }
        else if(e.Key==Key.X && Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
        {
            Apply("设置删除线",()=>ToggleDecoration(TextDecorations.Strikethrough));
            e.Handled=true;
        }
    }
    private void UpdateStatus()
    {
        if(status==null)return;
        var text=new TextRange(editor.Document.ContentStart,editor.Document.ContentEnd).Text
            .Replace("\r","").Replace("\n","");
        var edits=Edits.Count+(textDirty?1:0);
        status.Text=$"{text.Length} 个字符 · {edits} 项操作";
    }
    private static readonly Regex WebText=new(@"https?://[^\s<>""“”]+",RegexOptions.IgnoreCase);

    // Runs are stored as a flat stream with newlines between paragraphs. Alignment is a
    // paragraph property, so each paragraph starts with an empty marker run carrying it.
    private FlowDocument BuildDocument(List<NoteRun> runs)
    {
        var document=new FlowDocument{PagePadding=new Thickness(0),Foreground=editor.Foreground,FontFamily=editor.FontFamily};
        var paragraph=CreateParagraph(TextAlignment.Left);
        document.Blocks.Add(paragraph);
        foreach(var run in runs)
        {
            if(run.Align!=null && run.Text.Length==0 && run.Href==null && run.ImageData==null)
            {
                paragraph.TextAlignment=ParseAlign(run.Align);
                continue;
            }
            if(run.ImageData!=null || run.VideoPath!=null){paragraph.Inlines.Add(run.Inline(editor,true));continue;}
            var parts=NoteRun.Normalize(run.Text).Split('\n');
            for(int i=0;i<parts.Length;i++)
            {
                if(i>0)
                {
                    paragraph=CreateParagraph(TextAlignment.Left);
                    document.Blocks.Add(paragraph);
                }
                if(parts[i].Length>0)paragraph.Inlines.Add((run with {Text=parts[i],Align=null}).Inline(editor,true));
            }
        }
        return document;
    }
    private static Paragraph CreateParagraph(TextAlignment alignment)=>new(){Margin=new Thickness(0),TextAlignment=alignment};
    private static TextAlignment ParseAlign(string? value)=>
        Enum.TryParse<TextAlignment>(value,true,out var alignment)?alignment:TextAlignment.Left;

    private List<NoteRun> Snapshot()
    {
        var result=new List<NoteRun>();
        void Add(NoteRun run)
        {
            if(run.Text.Length==0 && run.Href==null && run.ImageData==null && run.VideoPath==null && run.Align==null)return;
            if(run.Href==null && run.ImageData==null && run.VideoPath==null && result.Count>0 && (result[^1] with {Text=run.Text})==run)
                result[^1]=result[^1] with {Text=result[^1].Text+run.Text};
            else result.Add(run);
        }
        void Walk(Inline inline)
        {
            if(inline is InlineUIContainer {Tag:NoteRun image}){Add(image);return;}
            if(inline is Hyperlink {Tag:NoteRun link} hyperlink)
            {
                var (bold,italic,underline,strike,color,highlight,fontSize,fontFamily)=ReadStyle(hyperlink);
                Add(link with {Label=new TextRange(hyperlink.ContentStart,hyperlink.ContentEnd).Text,
                    Color=color is SolidColorBrush brush?Hex(brush):link.Color,
                    Bold=bold,Italic=italic,Underline=underline,Strike=strike,
                    Highlight=highlight is SolidColorBrush back?Hex(back):link.Highlight,
                    Size=fontSize,
                    Family=fontFamily==DefaultFamily?null:fontFamily});
                return;
            }
            if(inline is Span span)
            {
                foreach(var child in span.Inlines)Walk(child);
                return;
            }
            var style=ReadStyle(inline);
            var text=inline is Run run?NoteRun.Normalize(run.Text):inline is LineBreak?"\n":"";
            var value=new NoteRun("",style.Bold,style.Italic,
                style.Color is SolidColorBrush foreground?Hex(foreground):null,
                style.Size,
                Underline:style.Underline,Strike:style.Strike,
                Highlight:style.Highlight is SolidColorBrush background?Hex(background):null,
                Family:style.Family==DefaultFamily?null:style.Family);
            int offset=0;
            foreach(Match url in WebText.Matches(text))
            {
                if(!NoteRun.Web(url.Value,out _))continue;
                Add(value with {Text=text[offset..url.Index]});
                Add(value with {Href=url.Value,Label=url.Value});
                offset=url.Index+url.Length;
            }
            Add(value with {Text=text[offset..]});
        }
        bool first=true;
        foreach(var block in editor.Document.Blocks)
        {
            if(!first)Add(new NoteRun("\n"));
            first=false;
            if(block is not Paragraph paragraph)continue;
            Add(new NoteRun("",Align:paragraph.TextAlignment.ToString()));
            foreach(var inline in paragraph.Inlines)Walk(inline);
        }
        return result;
    }
    private string DefaultFamily=>editor.FontFamily.Source;
    private static string Hex(SolidColorBrush brush)=>$"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
    // Walks the inline and its ancestors so formatting applied to a wrapping Span
    // (which is how the WPF editor often stores italic) is not lost when reading back.
    private (bool Bold,bool Italic,bool Underline,bool Strike,Brush? Color,Brush? Highlight,double Size,string Family)
        ReadStyle(Inline? inline)
    {
        bool bold=false,italic=false,underline=false,strike=false;
        Brush? color=null,highlight=null;
        double size=editor.FontSize;
        string family=DefaultFamily;
        bool sizeSet=false,familySet=false;
        for(DependencyObject? current=inline;current!=null;current=LogicalTreeHelper.GetParent(current))
        {
            if(current is not TextElement element)continue;
            if(element.FontWeight.ToOpenTypeWeight()>=600)bold=true;
            if(element.FontStyle!=FontStyles.Normal)italic=true;
            if(element is Inline {TextDecorations:{} decorations})
                foreach(var decoration in decorations)
                {
                    if(decoration.Location==TextDecorationLocation.Underline)underline=true;
                    if(decoration.Location==TextDecorationLocation.Strikethrough)strike=true;
                }
            if(color is null && element.Foreground is SolidColorBrush foreground && foreground.Color!=Colors.Black)
                color=foreground;
            if(highlight is null && element.Background is SolidColorBrush background && background.Color.A!=0)
                highlight=background;
            if(!sizeSet && Math.Abs(element.FontSize-editor.FontSize)>0.01){size=element.FontSize;sizeSet=true;}
            if(!familySet && element.FontFamily is {} value && !string.Equals(value.Source,DefaultFamily,StringComparison.OrdinalIgnoreCase))
            {family=value.Source;familySet=true;}
            if(current is Paragraph)break;
        }
        return (bold,italic,underline,strike,color,highlight,size,family);
    }

    private sealed class BitmapSourceConverter
    {
        internal BitmapSource? Bitmap;
        internal BitmapSourceConverter(IDataObject data)
        {
            if(data.GetData(DataFormats.Bitmap) is BitmapSource source)Bitmap=source;
        }
        internal string Encode()
        {
            if(Bitmap==null)return "";
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Bitmap));
            using var stream=new MemoryStream();
            encoder.Save(stream);
            return Convert.ToBase64String(stream.ToArray());
        }
    }
}
