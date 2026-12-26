using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

// The native undo list is a ContextMenu (Style_ContextMenu_ForHistory) with one ListBox
// bound to the history view model. Its template has a ScrollViewer, so long histories
// scrolled instead of paging. This hooks the context menu itself (not its internal Popup,
// whose DataContext is not the history model) and swaps the ListBox content for one page.
// The history header is also rewritten to show the actual number of retained steps.
internal static class HistoryPager
{
    private const int PageSize = 8;
    private const double RowHeight = 36;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static bool installed;
    private static readonly DependencyProperty PageProperty=DependencyProperty.RegisterAttached(
        "HistoryPage",typeof(PagerState),typeof(HistoryPager));

    private static void Detach(ContextMenu? menu)
    {
        if(menu?.GetValue(PageProperty) is not PagerState page)return;
        menu.ClearValue(PageProperty);
        page.Dispose();
    }

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent,
            new RoutedEventHandler((sender, _) => Detach(sender as ContextMenu)), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), FrameworkElement.UnloadedEvent,
            new RoutedEventHandler((sender, _) => Detach(sender as ContextMenu)), true);
        // A history menu can be reused; attach on both creation and every opening.
        EventManager.RegisterClassHandler(typeof(ContextMenu), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Attach(sender as ContextMenu)), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => Attach(sender as ContextMenu)), true);
    }

    private static void Attach(ContextMenu? menu)
    {
        if (menu == null) return;
        // The header/list content is populated by a Loaded command, so defer one dispatcher
        // turn to see the final items and header text.
        menu.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            try
            {
                Detach(menu);
                if (!menu.IsOpen || !menu.IsLoaded) return;
                var viewModel = menu.DataContext;
                if (viewModel == null || viewModel.GetType().FullName != EditorProfile.Get("historyViewModel")) return;
                FixHeader(menu);
                var list = Find<ListBox>(menu);
                if (list == null) return;
                var items = Snapshot(viewModel);
                if (items.Count <= PageSize) return;
                var state = new PagerState(items, list);
                menu.SetValue(PageProperty,state);
                AttachFooter(list, state);
                state.Show(state.PageForCurrent());
            }
            catch (Exception ex) { EditorEvents.Log("history", "PagerFailed", ex.GetBaseException().Message); }
        }));
    }

    private static void FixHeader(ContextMenu menu)
    {
        var block = FindAll<TextBlock>(menu).FirstOrDefault(text =>
        {
            var binding = BindingOperations.GetBinding(text, TextBlock.TextProperty);
            if (binding?.Path?.Path == "textHeader") return true;
            return text.Text != null && text.Text.StartsWith("历史记录", StringComparison.Ordinal);
        });
        if (block == null) return;
        if (block.Tag as string == "HistoryHeader") return;
        block.Tag = "HistoryHeader";
        block.SetBinding(TextBlock.TextProperty, new Binding("textHeader") { Converter = new HeaderConverter() });
    }

    private static void AttachFooter(ListBox list, PagerState state)
    {
        var footer = new DockPanel
        {
            LastChildFill = false,
            Margin = new Thickness(0, 6, 0, 2)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        var previous = new Button
        {
            Content = "上一页", Focusable = false, Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 0)
        };
        var next = new Button
        {
            Content = "下一页", Focusable = false, Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(6, 0, 0, 0)
        };
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MinWidth = 120,
            FontSize = 12
        };
        previous.Click += (_, _) => state.Show(state.Page - 1);
        next.Click += (_, _) => state.Show(state.Page + 1);
        footer.Children.Add(previous);
        footer.Children.Add(label);
        footer.Children.Add(next);
        state.Label = label;
        state.Previous = previous;
        state.Next = next;

        if (VisualTreeHelper.GetParent(list) is DockPanel dock)
        {
            int index = dock.Children.IndexOf(list);
            if (index >= 0) dock.Children.Insert(index, footer);
            else dock.Children.Add(footer);
            state.Footer = footer;
        }
        else if (VisualTreeHelper.GetParent(list) is Panel panel)
        {
            panel.Children.Add(footer);
            state.Footer = footer;
        }
        else
        {
            var layer = AdornerLayer.GetAdornerLayer(list);
            if (layer != null)
            {
                var adorner = new FooterAdorner(list, footer);
                layer.Add(adorner);
                state.Layer = layer;
                state.Adorner = adorner;
                state.Footer = footer;
            }
        }
    }

    private static List<object> Snapshot(object viewModel)
    {
        var result = new List<object>();
        var value = viewModel.GetType().GetProperty(EditorProfile.Get("historyItems"), Any)?.GetValue(viewModel);
        if (value is IEnumerable enumerable)
        {
            foreach (var item in enumerable) if (item != null) result.Add(item);
            return result;
        }
        if (value != null)
        {
            int count = Convert.ToInt32(value.GetType().GetProperty("Count", Any)?.GetValue(value) ?? 0);
            var indexer = value.GetType().GetProperty("Item", Any);
            for (int i = 0; i < count; i++)
            {
                var item = indexer?.GetValue(value, [i]);
                if (item != null) result.Add(item);
            }
        }
        return result;
    }

    private static T? Find<T>(DependencyObject? root) where T : DependencyObject =>
        FindAll<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindAll<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) yield break;
        if (root is T match) yield return match;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            foreach (var found in FindAll<T>(VisualTreeHelper.GetChild(root, i))) yield return found;
    }

    private sealed class PagerState(List<object> items, ListBox host) : IDisposable
    {
        private readonly BindingBase? binding=BindingOperations.GetBindingBase(host,ItemsControl.ItemsSourceProperty);
        private readonly IEnumerable? original=host.ItemsSource;
        private readonly double maxHeight=host.MaxHeight;
        public void Dispose()
        {
            if (Footer?.Parent is Panel panel) panel.Children.Remove(Footer);
            if (Adorner!=null) Layer?.Remove(Adorner);
            if (binding!=null) BindingOperations.SetBinding(host,ItemsControl.ItemsSourceProperty,binding);
            else host.ItemsSource=original;
            host.SetCurrentValue(FrameworkElement.MaxHeightProperty,maxHeight);
            items.Clear();
        }
        internal AdornerLayer? Layer;
        internal Adorner? Adorner;
        internal FrameworkElement? Footer;
        internal TextBlock? Label;
        internal Button? Previous;
        internal Button? Next;
        internal int Page;
        internal int Pages => Math.Max(1, (items.Count + PageSize - 1) / PageSize);

        internal int PageForCurrent()
        {
            // Open on the page containing the selected/current entry when possible.
            int selected = items.FindIndex(item => item.GetType().GetProperty("isSelected", Any)?.GetValue(item) is true);
            return selected < 0 ? 0 : selected / PageSize;
        }

        internal void Show(int page)
        {
            Page = Math.Clamp(page, 0, Pages - 1);
            var slice = new ObservableCollection<object>();
            int start = Page * PageSize;
            for (int i = start; i < Math.Min(items.Count, start + PageSize); i++) slice.Add(items[i]);
            host.ItemsSource = slice;
            host.SetCurrentValue(FrameworkElement.MaxHeightProperty,slice.Count * RowHeight + 4);
            if (Label != null) Label.Text = $"第 {Page + 1} / {Pages} 页";
            if (Previous != null) Previous.IsEnabled = Page > 0;
            if (Next != null) Next.IsEnabled = Page < Pages - 1;
            Adorner?.InvalidateVisual();
        }
    }

    private sealed class FooterAdorner(UIElement adorned, FrameworkElement footer) : Adorner(adorned)
    {
        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => footer;
        protected override Size MeasureOverride(Size constraint)
        {
            footer.Measure(constraint);
            return AdornedElement.RenderSize;
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            footer.Arrange(new Rect(0, Math.Max(0, finalSize.Height), finalSize.Width, footer.DesiredSize.Height));
            return finalSize;
        }
    }

    private sealed class HeaderConverter : IValueConverter
    {
        private static readonly Regex Pattern = new(@"^(.*?\()(\d+)(\s*/\s*)(\d+)(\).*)$");
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var text = value?.ToString() ?? "";
            var match = Pattern.Match(text);
            // Show the current maximum entry for both sides: 历史记录(22/22).
            return match.Success
                ? $"{match.Groups[1].Value}{match.Groups[2].Value}/{match.Groups[2].Value}{match.Groups[5].Value}"
                : text;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
