using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

// Dispatcher only. The caller can address a visible folder row, never an arbitrary
// WPF control, automation ID, property, command, window handle or keyboard gesture.
internal static class OnlineNavigation
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);

    private sealed record Handle(string Session, TreeView Tree, object Model, string Name)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
    }
    private static readonly ConditionalWeakTable<TreeViewItem, Handle> Handles = new();

    private sealed record Row(TreeViewItem Item, Handle Key, string Explorer, int Depth)
    {
        internal object Describe() => new
        {
            id = Key.Id, name = Key.Name, captions = new[] { Key.Name }, explorer = Explorer, depth = Depth,
            control = "ControlType.TreeItem", visible = Item.IsVisible, enabled = Item.IsEnabled,
            selected = Item.IsSelected, highlighted = EditorCommands.Property(Key.Model, "isSelected") is true,
            expanded = Item.IsExpanded,
            expansion = !Item.HasItems ? "LeafNode" : Item.IsExpanded ? "Expanded" : "Collapsed"
        };
    }

    private static T? Parent<T>(DependencyObject item) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(item); p != null; p = VisualTreeHelper.GetParent(p))
            if (p is T parent) return parent;
        return null;
    }

    // 7.3 Template_InstructionExplorer_Category is also used by the script
    // editor (10). Limit navigation to graph categories (6/7) and attachments (8).
    private static string? Explorer(TreeView tree)
    {
        if (tree.GetType() != typeof(TreeView) || !tree.IsVisible ||
            tree.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path != "vmCategoryRoot.vmItems" ||
            Parent<GroupBox>(tree) is not { DataContext: { } owner } group ||
            group.GetBindingExpression(ContentControl.ContentProperty)?.ParentBinding.Path?.Path != "vmCategory" ||
            !ReferenceEquals(group.Content, tree.DataContext) ||
            owner.GetType().GetProperty("vmResourceView")?.GetValue(owner)?.GetType().FullName != EditorProfile.Get("resourceList") ||
            owner.GetType().GetProperty("containerType")?.GetValue(owner) is not Enum kind)
            return null;
        return Convert.ToInt32(kind) switch { 6 => "serverGraphs", 7 => "clientGraphs", 8 => "attachments", _ => null };
    }

    private static IEnumerable<Row> Rows(Window window)
    {
        if (!window.IsVisible || window.WindowState == WindowState.Minimized) yield break;
        var session = OnlineSession.Read()?.Token ?? throw new InvalidOperationException("请重新读取在线会话");
        foreach (var tree in GraphPicture.Children<TreeView>(window))
        {
            if (Explorer(tree) is not string explorer) continue;
            foreach (var item in GraphPicture.Children<TreeViewItem>(tree))
            {
                if (!item.IsLoaded || !item.IsVisible || item.GetType() != typeof(TreeViewItem) ||
                    item.DataContext is not { } model || model.GetType().FullName != EditorProfile.Get("folderTreeRow") ||
                    !ReferenceEquals(item.Header, model) ||
                    item.Template?.FindName("HeaderRoot", item) is not FrameworkElement { IsVisible: true } header)
                    continue;
                int depth = 0;
                var owner = ItemsControl.ItemsControlFromItemContainer(item);
                while (owner is TreeViewItem { IsExpanded: true } parent)
                {
                    depth++;
                    owner = ItemsControl.ItemsControlFromItemContainer(parent);
                }
                if (!ReferenceEquals(owner, tree)) continue;
                // IsVisible alone includes rows clipped by the ScrollViewer.
                var bounds = header.TransformToAncestor(tree).TransformBounds(new Rect(header.RenderSize));
                bounds.Intersect(new Rect(tree.RenderSize));
                if (bounds.Width <= 0 || bounds.Height <= 0) continue;

                // A zero-height attachment pane or an in-window overlay can also
                // hide a realized header. A hit test sends no mouse events.
                var point = tree.TranslatePoint(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), window);
                if (VisualTreeHelper.HitTest(window, point)?.VisualHit is not { } hit ||
                    !(ReferenceEquals(hit, header) || header.IsAncestorOf(hit))) continue;
                var text = model.GetType().GetProperty("vmEditableText")?.GetValue(model);
                if (text?.GetType().GetProperty("text")?.GetValue(text) is not string name) continue;
                // VirtualizingStackPanel recycles containers. A rebound container
                // must never make an old ID address another folder.
                if (!Handles.TryGetValue(item, out var key) || key.Session != session ||
                    !ReferenceEquals(key.Tree, tree) || !ReferenceEquals(key.Model, model) || key.Name != name)
                {
                    key = new Handle(session, tree, model, name);
                    Handles.AddOrUpdate(item, key);
                }
                yield return new Row(item, key, explorer, depth);
            }
        }
    }

    internal static object[] Items()
    {
        Window window;
        try { window = ContentValidation.MainWindow(); }
        catch (InvalidOperationException) { return []; } // No menu yet during startup.
        return Rows(window).Select(row => row.Describe()).ToArray();
    }

    internal static object Invoke(string action, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || action is not ("ui.focus" or "ui.expand" or "ui.collapse" or "ui.select"))
            throw new ArgumentException("未知窗口操作或参数无效");
        var fields = args.EnumerateObject().ToArray();
        if (action == "ui.focus" ? fields.Length != 0 :
            fields.Length != 1 || !fields[0].NameEquals("element") || fields[0].Value.ValueKind != JsonValueKind.String)
            throw new ArgumentException("ui.focus 无参数，目录操作只接受 ui.selection 返回的 element 标识");

        var window = ContentValidation.MainWindow();
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || !window.IsVisible || !window.IsEnabled || !IsWindowEnabled(hwnd) ||
            ComponentDispatcher.IsThreadModal || Mouse.Captured != null ||
            Application.Current.Windows.Cast<Window>().Any(w => w != window && w.IsActive) ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox ||
            FocusManager.GetFocusedElement(window) is TextBoxBase or PasswordBox)
            throw new InvalidOperationException("主窗口不可用，或有弹窗、输入或拖动操作尚未结束");

        if (action == "ui.focus")
        {
            if (window.WindowState == WindowState.Minimized) ShowWindow(hwnd, 9); // SW_RESTORE
            if (GetForegroundWindow() != hwnd) window.Activate();
            if (GetForegroundWindow() != hwnd || window.WindowState == WindowState.Minimized)
                throw new InvalidOperationException("Windows 未授予编辑器主窗口前台焦点");
            return new { pid = Environment.ProcessId, title = window.Title, foreground = true, minimized = false };
        }

        var id = fields[0].Value.GetString();
        var row = Rows(window).FirstOrDefault(r => r.Key.Id == id)
            ?? throw new InvalidOperationException("目录已切换、隐藏或标识失效，请重新读取 ui.selection");
        var item = row.Item;
        if (!item.IsEnabled || !item.IsHitTestVisible)
            throw new InvalidOperationException("该目录当前不可用");
        if (action == "ui.select")
        {
            if (!item.IsSelected) item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
            if (!item.IsSelected || !ReferenceEquals(row.Key.Tree.SelectedItem, row.Key.Model))
                throw new InvalidOperationException("WPF 未确认选中目录");
        }
        else
        {
            if (!item.HasItems) throw new InvalidOperationException("该目录没有可展开的子目录");
            bool expand = action == "ui.expand";
            if (item.IsExpanded != expand) item.SetCurrentValue(TreeViewItem.IsExpandedProperty, expand);
            if (item.IsExpanded != expand) throw new InvalidOperationException("WPF 未确认目录展开状态");
        }
        if (!ReferenceEquals(item.DataContext, row.Key.Model) || !item.IsLoaded)
            throw new InvalidOperationException("目录发生了变化，请重新读取 ui.selection");
        return row.Describe();
    }
}
