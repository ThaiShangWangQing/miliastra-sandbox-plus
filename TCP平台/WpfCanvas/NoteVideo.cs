using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

// A note video starts paused on its first frame with a centred play button. Clicking the
// frame plays or pauses it; the shared media frame supplies the resize handles.
internal static class NoteVideo
{
    internal static string Store(string file)
    {
        string extension = System.IO.Path.GetExtension(file).ToLowerInvariant();
        if (extension is not (".mp4" or ".webm" or ".mov" or ".m4v" or ".avi" or ".wmv"))
            throw new ArgumentException("不支持该视频格式");
        var directory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BeyondEditorMCP", "media");
        Directory.CreateDirectory(directory);
        using var input = File.OpenRead(file);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))[..16];
        var target = System.IO.Path.Combine(directory, hash + extension);
        if (File.Exists(target)) return target;
        var temp = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            input.Position = 0;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
            try { File.Move(temp, target); }
            catch (IOException) when (File.Exists(target)) { }
            return target;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static FrameworkElement Create(string path,FrameworkElement container,double? width,double? height)
    {
        var view=new VideoView(path);
        double naturalWidth=480,naturalHeight=270;
        if(width is >0){view.Width=width.Value;view.Height=height is >0?height.Value:double.NaN;}
        else{view.Width=naturalWidth;view.Height=naturalHeight;}
        var frame=new NoteImage.ImageFrame(view,naturalWidth,naturalHeight);
        view.NaturalSize+=(w,h)=>{
            frame.NaturalWidth=w;frame.NaturalHeight=h;
            if(width is not >0 && height is not >0)
            {
                view.Width=w;view.Height=h;
            }
        };
        return frame;
    }

    internal sealed class VideoView : Grid
    {
        internal event Action<double,double>? NaturalSize;
        private readonly string path;
        private readonly MediaElement player;
        private readonly Viewbox play;
        private bool started;

        internal VideoView(string path)
        {
            this.path=path;
            Background=new SolidColorBrush(Color.FromRgb(20,22,26));
            ClipToBounds=true;
            player=new MediaElement
            {
                LoadedBehavior=MediaState.Manual,
                UnloadedBehavior=MediaState.Close,
                ScrubbingEnabled=true,
                Stretch=Stretch.Fill,
                Volume=0,
                IsHitTestVisible=false
            };
            Children.Add(player);
            var design=new Grid{Width=64,Height=64};
            design.Children.Add(new Ellipse{Fill=new SolidColorBrush(Color.FromArgb(160,0,0,0)),
                Stroke=Brushes.White,StrokeThickness=2});
            design.Children.Add(new Polygon{Points=new PointCollection{new Point(25,18),new Point(25,46),new Point(48,32)},
                Fill=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center});
            play=new Viewbox{Child=design,Width=64,Height=64,Stretch=Stretch.Uniform,
                HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,
                IsHitTestVisible=false};
            Children.Add(play);
            SizeChanged+=(_,_)=>UpdatePlaySize();
            // Preview so the first click plays even if the graph item consumes the normal
            // mouse-down for selection.
            PreviewMouseLeftButtonDown+=(_,e)=>{Toggle();e.Handled=true;};
            if(File.Exists(path))
            {
                player.Source=new Uri(path,UriKind.Absolute);
                Unloaded+=(_,_)=>{
                    started=false;
                    player.Volume=0;
                    play.Visibility=Visibility.Visible;
                };
                player.MediaOpened+=(_,_)=>{
                    if(player.NaturalVideoWidth>0 && player.NaturalVideoHeight>0)
                        NaturalSize?.Invoke(player.NaturalVideoWidth,player.NaturalVideoHeight);
                    if(started)
                    {
                        player.Volume=1;
                        player.Play();
                        play.Visibility=Visibility.Collapsed;
                    }
                    else
                    {
                        player.Volume=0;
                        try{player.Position=TimeSpan.FromMilliseconds(1);}catch(Exception){}
                        player.Pause();
                    }
                };
                player.MediaEnded+=(_,_)=>{
                    player.Stop();
                    started=false;
                    play.Visibility=Visibility.Visible;
                };
                player.MediaFailed+=(_,_)=>{play.Visibility=Visibility.Visible;};
            }
            else
            {
                Children.Add(new TextBlock{Text="视频文件不可用",Foreground=Brushes.White,
                    HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
                play.Visibility=Visibility.Collapsed;
            }
        }
        // The play badge scales with the video instead of staying a fixed 64px button.
        private void UpdatePlaySize()
        {
            double side=Math.Clamp(Math.Min(ActualWidth,ActualHeight)*0.22,24,120);
            play.Width=side;
            play.Height=side;
        }
        private void Toggle()
        {
            if(!File.Exists(path))return;
            if(!started)
            {
                started=true;
                player.Volume=1;
                player.Play();
                play.Visibility=Visibility.Collapsed;
                return;
            }
            if(player.CanPause)
            {
                if(play.Visibility==Visibility.Visible)
                {
                    player.Play();
                    play.Visibility=Visibility.Collapsed;
                }
                else
                {
                    player.Pause();
                    play.Visibility=Visibility.Visible;
                }
            }
        }
    }
}
