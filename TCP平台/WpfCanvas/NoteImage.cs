using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Drawing=System.Drawing;
using System.Drawing.Imaging;

internal static class NoteImage
{
    internal static readonly DependencyProperty OwnerProperty=DependencyProperty.RegisterAttached("Owner",
        typeof(InlineUIContainer),typeof(NoteImage));
    internal static event Action<NoteRun,NoteRun>? Resized;
    internal static bool Resizing;
    internal static InlineUIContainer? SelectedInline;
    private static ImageFrame? selected;

    // InputHitTest can return text content (Run, Hyperlink, etc.) as well as visuals.
    // Stop at the document host so text hits never select a surrounding canvas item.
    internal static ImageFrame? HitTest(UIElement host,Point point)
    {
        var hit=host.InputHitTest(point) as DependencyObject;
        while(hit!=null && !ReferenceEquals(hit,host))
        {
            if(hit is ImageFrame frame)return frame;
            if(hit is InlineUIContainer inline)return inline.Child as ImageFrame;
            hit=hit switch
            {
                Visual or System.Windows.Media.Media3D.Visual3D=>VisualTreeHelper.GetParent(hit),
                ContentElement content=>ContentOperations.GetParent(content)??(content as FrameworkContentElement)?.Parent,
                _=>null
            };
        }
        return null;
    }

    internal static FrameworkElement Create(string encoded,FrameworkElement container,double? width=null,double? height=null)
    {
        byte[] bytes=Convert.FromBase64String(encoded);
        using var input=new MemoryStream(bytes);
        var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
        var first=decoder.Frames[0];first.Freeze();
        var image=new Image{Source=first,Stretch=Stretch.Fill,HorizontalAlignment=HorizontalAlignment.Left,
            VerticalAlignment=VerticalAlignment.Top};
        Apply(image,width,height,first.Width,first.Height);
        var frame=new ImageFrame(image,first.Width,first.Height);
        if(width is >0)frame.ImageWidth=width.Value;
        if(height is >0)frame.ImageHeight=height.Value;
        if(decoder is GifBitmapDecoder && decoder.Frames.Count>1)
        {
            AnimateGif(frame,image,bytes,width,height);
            return frame;
        }
        if(decoder.Frames.Count>1)AnimateFrames(frame,image,decoder);
        return frame;
    }
    // Multi-frame formats that WIC exposes (for example animated WebP) are played with
    // their own frame delays. GIF uses the System.Drawing path below for transparency.
    private static void AnimateFrames(ImageFrame frame,Image image,BitmapDecoder decoder)
    {
        var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(100)};
        int index=0;
        void Show()
        {
            var source=decoder.Frames[index];source.Freeze();image.Source=source;
            int delay=100;
            try{
                if(source.Metadata is BitmapMetadata metadata)
                {
                    object? value=metadata.GetQuery("/grctlext/Delay")??metadata.GetQuery("/imgdesc/Delay");
                    if(value is ushort us)delay=us>0?us*10:100;
                    else if(value is int i)delay=i>0?i*10:100;
                }
            }catch(Exception){}
            timer.Interval=TimeSpan.FromMilliseconds(delay);
        }
        timer.Tick+=(_,_)=>{index=(index+1)%decoder.Frames.Count;Show();};
        image.Loaded+=(_,_)=>{Show();timer.Start();};
        image.Unloaded+=(_,_)=>timer.Stop();
    }
    private static void AnimateGif(ImageFrame frame,Image image,byte[] bytes,double? width,double? height)
    {
        var timer=new DispatcherTimer(DispatcherPriority.Background);
        Drawing.Image? gif=null;MemoryStream? source=null;
        int index=0;byte[] delays=[];
        void Show()
        {
            gif!.SelectActiveFrame(FrameDimension.Time,index);
            using var bitmap=new Drawing.Bitmap(gif.Width,gif.Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using(var graphics=Drawing.Graphics.FromImage(bitmap))graphics.DrawImage(gif,0,0,bitmap.Width,bitmap.Height);
            var rect=new Drawing.Rectangle(0,0,bitmap.Width,bitmap.Height);
            var bits=bitmap.LockBits(rect,ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try{
                var pixels=BitmapSource.Create(bitmap.Width,bitmap.Height,96,96,PixelFormats.Pbgra32,null,bits.Scan0,
                    checked(bits.Stride*bitmap.Height),bits.Stride);
                pixels.Freeze();image.Source=pixels;
            }finally{bitmap.UnlockBits(bits);}
            int delay=delays.Length>=4*index+4?BitConverter.ToInt32(delays,index*4):10;
            timer.Interval=TimeSpan.FromMilliseconds(delay>0?delay*10d:100d);
        }
        timer.Tick+=(_,_)=>{index=(index+1)%decoderFrames(gif!);Show();};
        image.Loaded+=(_,_)=>{
            if(gif!=null)return;
            source=new MemoryStream(bytes);gif=Drawing.Image.FromStream(source);
            index=0;
            frame.NaturalWidth=gif.Width;frame.NaturalHeight=gif.Height;
            delays=gif.PropertyIdList.Contains(0x5100)?gif.GetPropertyItem(0x5100)?.Value??[]:[];
            Apply(image,width,height,gif.Width,gif.Height);Show();timer.Start();
        };
        image.Unloaded+=(_,_)=>{timer.Stop();gif?.Dispose();gif=null;source?.Dispose();source=null;};
    }
    private static int decoderFrames(Drawing.Image gif)
    {
        try { return gif.GetFrameCount(FrameDimension.Time); } catch(Exception) { return 1; }
    }
    internal static void ClearSelection()
    {
        if(selected==null)return;
        selected.SetSelected(false);
        selected=null;
        SelectedInline=null;
    }
    private static void Apply(Image image,double? width,double? height,double naturalWidth,double naturalHeight)
    {
        if(width is >0){image.Width=width.Value;image.Height=height is >0?height.Value:double.NaN;}
        else if(height is >0){image.Height=height.Value;
            image.Width=naturalHeight>0?naturalWidth*height.Value/naturalHeight:double.NaN;}
        else{image.Width=naturalWidth;image.Height=double.NaN;}
    }

    // A note-style media frame: an invisible padding ring leaves room for eight small
    // handles on a dashed rectangle. Images, GIF/WebP animations and videos all share it,
    // so their resize behaviour is identical.
    internal sealed class ImageFrame : Border
    {
        internal readonly FrameworkElement Content;
        internal readonly Grid Overlay=new();
        internal double NaturalWidth,NaturalHeight;
        internal double ImageWidth,ImageHeight;
        internal NoteRun? Run;
        private NoteRun? beginRun;
        private double beginWidth,beginHeight,dragX,dragY;
        private string direction="se";

        internal ImageFrame(FrameworkElement content,double naturalWidth,double naturalHeight)
        {
            Content=content;NaturalWidth=naturalWidth;NaturalHeight=naturalHeight;
            Padding=new Thickness(6);
            Background=Brushes.Transparent;
            HorizontalAlignment=HorizontalAlignment.Left;
            VerticalAlignment=VerticalAlignment.Top;
            var inner=new Grid();
            inner.Children.Add(content);
            var dashed=new Rectangle
            {
                Stroke=new SolidColorBrush(Color.FromRgb(118,122,130)),
                StrokeThickness=1,
                StrokeDashArray=new DoubleCollection{3,3},
                Fill=Brushes.Transparent,
                IsHitTestVisible=false
            };
            Overlay.Children.Add(dashed);
            Overlay.Visibility=Visibility.Collapsed;
            inner.Children.Add(Overlay);
            Child=inner;
            AddHandles();
            MouseLeftButtonDown+=(_,e)=>{
                Select();
                e.Handled=true;
            };
            MouseEnter+=(_,_)=>Select();
            // A selected inline can otherwise root its entire document and canvas.
            Unloaded+=(_,_)=>{ if(ReferenceEquals(selected,this))ClearSelection(); };
        }
        internal void SetNoteRun(NoteRun run)=>Run=run;
        private void AddHandles()
        {
            Handle("nw",HorizontalAlignment.Left,VerticalAlignment.Top,Cursors.SizeNWSE);
            Handle("n",HorizontalAlignment.Center,VerticalAlignment.Top,Cursors.SizeNS);
            Handle("ne",HorizontalAlignment.Right,VerticalAlignment.Top,Cursors.SizeNESW);
            Handle("w",HorizontalAlignment.Left,VerticalAlignment.Center,Cursors.SizeWE);
            Handle("e",HorizontalAlignment.Right,VerticalAlignment.Center,Cursors.SizeWE);
            Handle("sw",HorizontalAlignment.Left,VerticalAlignment.Bottom,Cursors.SizeNESW);
            Handle("s",HorizontalAlignment.Center,VerticalAlignment.Bottom,Cursors.SizeNS);
            Handle("se",HorizontalAlignment.Right,VerticalAlignment.Bottom,Cursors.SizeNWSE);
        }
        private void Handle(string name,HorizontalAlignment horizontal,VerticalAlignment vertical,Cursor cursor)
        {
            var handle=new Thumb
            {
                Width=8,Height=8,Background=Brushes.White,
                BorderBrush=new SolidColorBrush(Color.FromRgb(96,100,108)),BorderThickness=new Thickness(1),
                HorizontalAlignment=horizontal,VerticalAlignment=vertical,
                Margin=new Thickness(-4),Cursor=cursor,ToolTip="拖动调整尺寸"
            };
            var box=new FrameworkElementFactory(typeof(Border));
            box.SetValue(Border.BackgroundProperty,Brushes.White);
            box.SetValue(Border.BorderBrushProperty,new SolidColorBrush(Color.FromRgb(96,100,108)));
            box.SetValue(Border.BorderThicknessProperty,new Thickness(1));
            handle.Template=new ControlTemplate(typeof(Thumb)){VisualTree=box};
            handle.DragStarted+=(_,_)=>{
                Resizing=true;
                MaxWidth=double.PositiveInfinity;
                MaxHeight=double.PositiveInfinity;
                beginRun=Run;
                beginWidth=Run?.ImageWidth is >0?Run.ImageWidth.Value:Content.ActualWidth>0?Content.ActualWidth:NaturalWidth;
                beginHeight=Run?.ImageHeight is >0?Run.ImageHeight.Value:Content.ActualHeight>0?Content.ActualHeight:NaturalHeight;
                if(beginWidth<=1)beginWidth=NaturalWidth;
                if(beginHeight<=1)beginHeight=NaturalHeight;
                if(beginWidth<=1)beginWidth=32;
                if(beginHeight<=1)beginHeight=32;
                dragX=dragY=0;
                direction=name;
            };
            handle.DragDelta+=(_,e)=>{
                dragX+=e.HorizontalChange;
                dragY+=e.VerticalChange;
                Resize();
            };
            handle.DragCompleted+=(_,_)=>{
                Resizing=false;
                if(Run==null || beginRun==null)return;
                var after=Run with {ImageWidth=ImageWidth,ImageHeight=ImageHeight};
                if(after!=beginRun)Resized?.Invoke(beginRun,after);
            };
            handle.Focusable=false;
            Overlay.Children.Add(handle);
        }
        private void Resize()
        {
            double dW=(direction.Contains('e')?dragX:0)-(direction.Contains('w')?dragX:0);
            double dH=(direction.Contains('s')?dragY:0)-(direction.Contains('n')?dragY:0);
            double width=beginWidth,height=beginHeight;
            if(direction is "n" or "s")
            {
                // Edge handles change one axis only; corners keep the aspect ratio.
                height=Math.Clamp(beginHeight+dH,32,1600);
                width=beginWidth;
            }
            else if(direction is "e" or "w")
            {
                width=Math.Clamp(beginWidth+dW,32,1600);
                height=beginHeight;
            }
            else
            {
                double horizontal=beginWidth>0?dW/beginWidth:0;
                double vertical=beginHeight>0?dH/beginHeight:0;
                // Use the larger axis movement, but never let a tiny base width turn a
                // one-pixel move into a huge or negative scale.
                double scale=1+(Math.Abs(vertical)>Math.Abs(horizontal)?vertical:horizontal);
                scale=Math.Clamp(scale,0.05,4.0);
                width=Math.Clamp(beginWidth*scale,32,1600);
                height=Math.Clamp(beginWidth>0?beginHeight*(width/beginWidth):beginHeight,32,1600);
            }
            Content.Width=width;
            Content.Height=height;
            ImageWidth=width;ImageHeight=height;
            if(Run!=null)Run=Run with {ImageWidth=width,ImageHeight=height};
        }
        internal void SelectFromOutside()=>Select();
        private void Select()
        {
            if(selected!=null && selected!=this)selected.SetSelected(false);
            selected=this;
            SetSelected(true);
            SelectedInline=GetValue(NoteImage.OwnerProperty) as InlineUIContainer;
        }
        internal void SetSelected(bool on)
        {
            Overlay.Visibility=on?Visibility.Visible:Visibility.Collapsed;
            if(!on)
            {
                if(selected==this)selected=null;
                var inline=GetValue(NoteImage.OwnerProperty) as InlineUIContainer;
                if(inline!=null && ReferenceEquals(SelectedInline,inline))SelectedInline=null;
            }
        }
    }
}
