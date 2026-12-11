using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class GraphPicture
{
    private static DrawingGroup Capture(Visual visual,Visual parent)
    {
        var group=new DrawingGroup();
        if(visual is UIElement {Visibility:not Visibility.Visible})return group;
        var transform=visual.TransformToAncestor(parent);
        var origin=transform.Transform(new Point());
        var dx=transform.Transform(new Point(1,0))-origin;var dy=transform.Transform(new Point(0,1))-origin;
        group.Transform=new MatrixTransform(dx.X,dx.Y,dy.X,dy.Y,origin.X,origin.Y);
        group.Opacity=VisualTreeHelper.GetOpacity(visual);
        group.ClipGeometry=VisualTreeHelper.GetClip(visual);
        var own=VisualTreeHelper.GetDrawing(visual);if(own!=null)group.Children.Add(own);
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(visual);i++)
            if(VisualTreeHelper.GetChild(visual,i) is Visual child)group.Children.Add(Capture(child,visual));
        return group;
    }
    internal static IEnumerable<T> Children<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T item) yield return item;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach(var child in Children<T>(VisualTreeHelper.GetChild(root,i)))yield return child;
    }
    internal static async Task<(int Width,int Height,int Nodes)> Write(Stream output,object canvas)
    {
        var layers=Application.Current.Windows.Cast<Window>().SelectMany(Children<ItemsControl>)
            .Where(c=>c.IsVisible && ReferenceEquals(c.DataContext,canvas))
            .Select(c=>(Control:c,Path:c.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path))
            .Where(x=>x.Path is "vmDisplayConnections" or "vmDisplayNodes" or "vmDisplayFreeComments").ToArray();
        if(!layers.Any(x=>x.Path=="vmDisplayNodes"))throw new InvalidOperationException("当前图的画布尚未完成布局");
        var restore=new Stack<Action>();
        var bounds=Rect.Empty;
        var parts=new List<(Rect Bounds,DrawingGroup Drawing)>();
        int nodes=0;
        try{
            foreach(var (control,path) in layers){
                string full=path switch{"vmDisplayNodes"=>"vmNodes","vmDisplayConnections"=>"vmConnections",_=>"vmFreeComments"};
                var original=control.ItemsSource;
                var all=((IEnumerable)canvas.GetType().GetProperty(full)!.GetValue(canvas)!).Cast<object>().ToArray();
                if(!all.SequenceEqual(control.Items.Cast<object>(),ReferenceEqualityComparer.Instance)){
                    restore.Push(()=>{control.SetCurrentValue(ItemsControl.ItemsSourceProperty,original);
                        control.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();control.UpdateLayout();});
                    control.SetCurrentValue(ItemsControl.ItemsSourceProperty,all);control.ApplyTemplate();control.UpdateLayout();
                }
                if(path=="vmDisplayNodes")nodes=all.Length;
            }
            await Application.Current.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
            foreach(var (control,path) in layers){
                control.UpdateLayout();
                int drawn=0;
                for(int i=0;i<control.Items.Count;i++){
                    var child=control.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement
                        ??throw new InvalidOperationException("节点或连接的完整布局不可用");
                    var panel=(Visual)VisualTreeHelper.GetParent(child);
                    var group=Capture(child,panel);
                    var world=group.Bounds;
                    if(world.IsEmpty || world.Width<=0 || world.Height<=0)continue;
                    bounds.Union(world);parts.Add((world,group));drawn++;
                }
                EditorEvents.Log("export","Layer",$"{path}: {drawn}/{control.Items.Count}");
            }
            if(bounds.IsEmpty)bounds=new Rect(0,0,1,1);
            bounds.Inflate(24,24);
            double left=Math.Floor(bounds.Left),top=Math.Floor(bounds.Top);
            int width=checked((int)(Math.Ceiling(bounds.Right)-left)),height=checked((int)(Math.Ceiling(bounds.Bottom)-top));
            StreamingPng.Write(output,width,height,(x,y,w,h)=>{
                var tile=new DrawingVisual();var region=new Rect(left+x,top+y,w,h);
                using(var dc=tile.RenderOpen()){
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(49,49,54)),null,new Rect(0,0,w,h));
                    dc.PushTransform(new TranslateTransform(-region.X,-region.Y));
                    foreach(var part in parts)if(region.IntersectsWith(part.Bounds))dc.DrawDrawing(part.Drawing);
                    dc.Pop();
                }
                var bitmap=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);bitmap.Render(tile);
                byte[] rgb=new byte[checked(w*h*3)];
                new FormatConvertedBitmap(bitmap,PixelFormats.Rgb24,null,0).CopyPixels(rgb,w*3,0);
                return rgb;
            });
            return (width,height,nodes);
        }finally{while(restore.TryPop(out var action))action();}
    }
}

internal static class StreamingPng
{
    private static readonly uint[] Table=Enumerable.Range(0,256).Select(i=>{
        uint v=(uint)i;for(int b=0;b<8;b++)v=(v&1)!=0?0xedb88320u^(v>>1):v>>1;return v;
    }).ToArray();
    private static void Chunk(Stream dest,ReadOnlySpan<byte> type,ReadOnlySpan<byte> data)
    {
        Span<byte> word=stackalloc byte[4];BinaryPrimitives.WriteInt32BigEndian(word,data.Length);dest.Write(word);
        dest.Write(type);dest.Write(data);uint crc=uint.MaxValue;
        foreach(byte b in type)crc=Table[(crc^b)&255]^(crc>>8);
        foreach(byte b in data)crc=Table[(crc^b)&255]^(crc>>8);
        BinaryPrimitives.WriteUInt32BigEndian(word,~crc);dest.Write(word);
    }
    private sealed class Idat(Stream dest):Stream
    {
        public override void Write(byte[] buf,int i,int count)=>Write(buf.AsSpan(i,count));
        public override void Write(ReadOnlySpan<byte> b){if(!b.IsEmpty)Chunk(dest,"IDAT"u8,b);}
        public override bool CanWrite=>true;public override bool CanRead=>false;public override bool CanSeek=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>dest.Flush();
        public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();
        public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();
        public override void SetLength(long l)=>throw new NotSupportedException();
    }
    internal static void Write(Stream dest,int width,int height,Func<int,int,int,int,byte[]> render)
    {
        dest.Write(new byte[]{137,80,78,71,13,10,26,10});
        byte[] header=new byte[13];BinaryPrimitives.WriteInt32BigEndian(header,width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),height);header[8]=8;header[9]=2;Chunk(dest,"IHDR"u8,header);
        using(var zip=new ZLibStream(new Idat(dest),CompressionLevel.Fastest)){
            // Bound temporary RAM, never the output dimensions. Very wide rows are streamed in segments.
            int band=(int)Math.Clamp((8L<<20)/(3L*width),1,128);
            for(int y=0;y<height;){
                int h=Math.Min(height-y,band);
                var tiles=new List<(byte[] Data,int Stride)>();
                if(h==1)zip.WriteByte(0);
                for(int x=0;x<width;){
                    int w=Math.Min(1024,width-x);var data=render(x,y,w,h);
                    if(h==1)zip.Write(data);else tiles.Add((data,w*3));
                    x+=w;
                }
                if(h>1)for(int line=0;line<h;line++){
                    zip.WriteByte(0);foreach(var tile in tiles)zip.Write(tile.Data,line*tile.Stride,tile.Stride);
                }
                y+=h;
            }
        }
        Chunk(dest,"IEND"u8,[]);
    }
}
