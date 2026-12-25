using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

// Keep the user's focus on the edit. The notice stays visible until acknowledged.
internal static class CollaborationNotice
{
    private static Window? popup;
    private static TextBlock? text;

    internal static InvalidOperationException Conflict(string message)
    {
        Show(message);
        return new InvalidOperationException("EDIT_CONFLICT " + message);
    }

    internal static object Show(string message)
    {
        EditorEvents.Log("collaboration","Conflict",message);
        try
        {
            if (popup == null)
            {
                var owner = ContentValidation.MainWindow();
                var body = new StackPanel { Margin = new Thickness(18,12,18,15) };
                text = new TextBlock { Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap,
                    LineHeight = 22, MaxWidth = 370, Text = message };
                body.Children.Add(text);
                var button = new Button { Content = "知道了", MinWidth=84, Padding=new Thickness(12,4,12,4),
                    HorizontalAlignment=HorizontalAlignment.Right, Margin=new Thickness(0,12,0,0) };
                body.Children.Add(button);
                var notice = new Window { Title="千星沙箱 Plus · 协作编辑提示", Content=body, Width=420,
                    SizeToContent=SizeToContent.Height, ResizeMode=ResizeMode.NoResize,
                    ShowActivated=false, ShowInTaskbar=false, Owner=owner, WindowStartupLocation=WindowStartupLocation.CenterOwner,
                    Background=new SolidColorBrush(Color.FromRgb(47,48,55)) };
                button.Click+=(_,_)=>notice.Close();
                notice.Closed+=(_,_)=>{popup=null; text=null;};
                notice.Show();
                popup=notice;
            }
            else if(text!=null) text.Text=message;
            return new {shown=true};
        }
        catch(Exception ex)
        {
            EditorEvents.Log("collaboration","NoticeFailed",ex.GetBaseException().Message);
            return new {shown=false};
        }
    }
}
