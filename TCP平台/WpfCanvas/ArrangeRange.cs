using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

internal static class ArrangeRange
{
    // Points received from WPF are viewport-relative. Store the initial point in graph units
    // and convert the current mouse point again after each native viewport pan.
    internal sealed class Gesture(Canvas overlay,Panel host,object canvas,Action<Rect?> finish)
    {
        private Point? anchor;
        public bool Started=>anchor.HasValue;
        private Point Clamp(Point p)=>new(Math.Clamp(p.X,0,overlay.ActualWidth),Math.Clamp(p.Y,0,overlay.ActualHeight));
        public void Begin(Point p)=>anchor=overlay.TransformToVisual(host).Transform(Clamp(p));
        public Rect? Area(Point p)=>anchor.HasValue?new Rect(anchor.Value,overlay.TransformToVisual(host).Transform(Clamp(p))):null;
        public Rect RubberBand(Point p)=>new(host.TransformToVisual(overlay).Transform(anchor!.Value),Clamp(p));
        public void Complete(Point p)=>finish(Area(p));
        public void Pan(Point mouse)
        {
            if(!Started)return;
            var p=Clamp(mouse);
            static double Speed(double at,double size)=>at<32?(32-at)*.48:at>size-32?-(at-size+32)*.48:0;
            double dx=Speed(p.X,overlay.ActualWidth),dy=Speed(p.Y,overlay.ActualHeight);
            if(dx==0 && dy==0)return;
            var trans=canvas.GetType().GetProperty("renderTransComp")!.GetValue(canvas)!;
            trans.GetType().GetMethod(EditorProfile.Get("panBy"))!.Invoke(trans,[dx,dy]);
        }
    }
    internal static Task<Rect?> Pick(object canvas)
    {
        var nodes=GraphLayout.NodeControl(canvas);
        var host=GraphPicture.Children<Panel>(nodes).FirstOrDefault(p=>p.IsItemsHost);
        if(host==null)return Task.FromResult<Rect?>(null);
        Grid? view=null;
        for(DependencyObject? d=nodes;d!=null;d=VisualTreeHelper.GetParent(d))
            if(d is Grid {ClipToBounds:true,ActualWidth:>100,ActualHeight:>100} g){view=g;break;}
        if(view==null)throw new InvalidOperationException("找不到节点图视口");
        var overlay=new Canvas{Name="OfflineArrangeRange",Background=Brushes.Transparent,ClipToBounds=true,Focusable=true,Cursor=Cursors.Cross};
        Grid.SetColumnSpan(overlay,Math.Max(1,view.ColumnDefinitions.Count));
        Grid.SetRowSpan(overlay,Math.Max(1,view.RowDefinitions.Count));
        Panel.SetZIndex(overlay,int.MaxValue);
        var hint=new Border{Background=new SolidColorBrush(Color.FromArgb(235,46,46,52)),CornerRadius=new CornerRadius(4),
            Padding=new Thickness(12,6,12,6),IsHitTestVisible=false,
            Child=new TextBlock{Text="左键拖出整理区域，松开后整理完整框入的节点。Esc 取消",Foreground=Brushes.White}};
        Canvas.SetLeft(hint,12);Canvas.SetTop(hint,12);
        var box=new Rectangle{Stroke=Brushes.Gold,StrokeThickness=1,Fill=new SolidColorBrush(Color.FromArgb(42,255,205,85)),IsHitTestVisible=false};
        overlay.Children.Add(box);overlay.Children.Add(hint);
        var result=new TaskCompletionSource<Rect?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(16)};
        var window=Window.GetWindow(view);var priorFocus=Keyboard.FocusedElement;
        bool finished=false;
        var drag=new Gesture(overlay,host,canvas,End);overlay.Tag=drag;
        Point CursorPoint()=>Mouse.GetPosition(overlay);
        void Draw(){
            if(!drag.Started)return;
            var r=drag.RubberBand(CursorPoint());
            Canvas.SetLeft(box,r.X);Canvas.SetTop(box,r.Y);box.Width=r.Width;box.Height=r.Height;
        }
        void End(Rect? area){
            if(finished)return;finished=true;timer.Stop();
            window.Deactivated-=Cancel;
            if(overlay.IsMouseCaptured)overlay.ReleaseMouseCapture();
            view.Children.Remove(overlay);
            if(priorFocus is UIElement {IsVisible:true} old)old.Focus();
            result.TrySetResult(area);
        }
        void Cancel(object? _,EventArgs e)=>End(null);
        overlay.MouseLeftButtonDown+=(_,e)=>{e.Handled=true;drag.Begin(CursorPoint());if(!overlay.CaptureMouse()){End(null);return;}Draw();timer.Start();};
        overlay.MouseMove+=(_,e)=>{e.Handled=true;if(overlay.IsMouseCaptured)Draw();};
        overlay.MouseLeftButtonUp+=(_,e)=>{e.Handled=true;drag.Complete(CursorPoint());};
        overlay.MouseRightButtonDown+=(_,e)=>{e.Handled=true;End(null);};
        overlay.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;End(null);}};
        overlay.LostMouseCapture+=(_,_)=>End(null);
        overlay.Unloaded+=(_,_)=>End(null);
        overlay.IsVisibleChanged+=(_,_)=>{if(!overlay.IsVisible)End(null);};
        window.Deactivated+=Cancel;
        timer.Tick+=(_,_)=>{
            if(!overlay.IsMouseCaptured){End(null);return;}
            drag.Pan(CursorPoint());Draw();
        };
        view.Children.Add(overlay);overlay.Focus();return result.Task;
    }
}
