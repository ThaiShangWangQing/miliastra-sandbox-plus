using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

internal static class EditorUi
{
    internal sealed class ForegroundDeniedException():InvalidOperationException("Windows 未授予主窗口前台焦点") { }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd,int command);

    private static bool Foreground(Process editor)
    {
        GetWindowThreadProcessId(GetForegroundWindow(),out uint pid);
        return pid==editor.Id;
    }

    private static IEnumerable<string> Captions(AutomationElement parent)
    {
        var walker=TreeWalker.RawViewWalker;
        for(var child=walker.GetFirstChild(parent); child!=null; child=walker.GetNextSibling(child))
        {
            if((bool)child.GetCurrentPropertyValue(AutomationElement.IsSelectionItemPatternAvailableProperty)) continue;
            if(child.Current.ControlType==ControlType.Text && !string.IsNullOrWhiteSpace(child.Current.Name))
                yield return child.Current.Name;
            else
                foreach(var caption in Captions(child)) yield return caption;
        }
    }

    internal static async Task<object> Execute(Process editor,string action,string? element)
    {
        editor.Refresh();
        nint hwnd=editor.MainWindowHandle;
        if(hwnd==0 || GetWindowThreadProcessId(hwnd,out uint owner)==0 || owner!=editor.Id)
            throw new InvalidOperationException("编辑器尚无可访问的主窗口");
        if(action=="ui.focus" && (GetForegroundWindow()!=hwnd || IsIconic(hwnd)))
        {
            if(IsIconic(hwnd)) ShowWindowAsync(hwnd,9);
            if(!SetForegroundWindow(hwnd))
            {
                // Ask the registered WPF provider to focus its own window.
                // Windows still decides whether foreground activation is permitted.
                try { AutomationElement.FromHandle(hwnd).SetFocus(); }
                catch(InvalidOperationException) { }
            }
            for(int i=0;i<10 && (GetForegroundWindow()!=hwnd || IsIconic(hwnd));i++) await Task.Delay(50);
            if(GetForegroundWindow()!=hwnd || IsIconic(hwnd)) throw new ForegroundDeniedException();
        }
        if(action is "ui.window" or "ui.focus")
            return new {pid=editor.Id,title=editor.MainWindowTitle,foreground=GetForegroundWindow()==hwnd,
                editorForeground=Foreground(editor),minimized=IsIconic(hwnd)};

        var root=AutomationElement.FromHandle(hwnd);
        var selectable=root.FindAll(TreeScope.Descendants,new PropertyCondition(
            AutomationElement.IsSelectionItemPatternAvailableProperty,true));
        var items=new List<object>();
        foreach(AutomationElement item in selectable)
        {
            try
            {
                if(item.Current.ProcessId!=editor.Id || !item.TryGetCurrentPattern(SelectionItemPattern.Pattern,out var raw)) continue;
                var pattern=(SelectionItemPattern)raw;
                var id=string.Join(".",item.GetRuntimeId());
                bool byId=action!="ui.selection";
                if(byId && id!=element) continue;
                var tree=item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern,out var rawTree)?(ExpandCollapsePattern)rawTree:null;
                if(action=="ui.select")
                {
                    pattern.Select();
                    if(!pattern.Current.IsSelected) throw new InvalidOperationException("WPF 未确认选中");
                }
                if(action is "ui.expand" or "ui.collapse")
                {
                    if(tree==null || tree.Current.ExpandCollapseState==ExpandCollapseState.LeafNode)
                        throw new InvalidOperationException("该控件没有可展开的子项");
                    var desired=action=="ui.expand"?ExpandCollapseState.Expanded:ExpandCollapseState.Collapsed;
                    if(tree.Current.ExpandCollapseState!=desired)
                    {
                        if(action=="ui.expand") tree.Expand(); else tree.Collapse();
                    }
                    if(tree.Current.ExpandCollapseState!=desired) throw new InvalidOperationException("WPF 未确认展开状态");
                }
                var entry=new {id,name=item.Current.Name,captions=Captions(item).Distinct().ToArray(),
                    control=item.Current.ControlType.ProgrammaticName,
                    automationId=item.Current.AutomationId,selected=pattern.Current.IsSelected,
                    expansion=tree?.Current.ExpandCollapseState.ToString(),
                    visible=!item.Current.IsOffscreen,enabled=item.Current.IsEnabled};
                if(byId) return entry;
                items.Add(entry);
            }
            catch(ElementNotAvailableException) { /* Virtualized item disappeared during enumeration. */ }
        }
        if(action!="ui.selection") throw new InvalidOperationException("选区元素已失效，请重新读取列表");
        return new {scope="WPF.SelectionItemPattern",items};
    }
}
