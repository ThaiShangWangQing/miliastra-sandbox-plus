using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

// The native load-detection window lays out fixed-size parts: four 84px tab cards, a
// 600x324 chart plus a 300px legend that force the chart group to 432px, and a screenshot
// column that receives whatever is left (27px on a 1536x832 client area). The detail list
// is bottom-aligned below the overflow, so it is clipped on most displays.
//
// This adapter keeps the native bindings and templates but re-proportions the window:
// compact header cards, a narrower anomaly list, a horizontally stretched chart, a fixed
// screenshot column that together fill the row, and a detail table with content-width
// columns. Element lookup is cached and only re-run when the tab, report, or size changes,
// because the native tab content is large (100+ anomalies, 60+ detail rows).
internal static class LoadMonitorLayout
{
    private static readonly ConditionalWeakTable<Window, State> States = new();
    // Per-element "already adapted" markers. Each indicator tab owns a fresh list and detail
    // tree, and re-creating the styles/containers on every switch made the native tab change
    // several times slower, so the work is remembered per instance instead of per window.
    private static readonly ConditionalWeakTable<ListBox, Style> ListStyles = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> Compacted = new();
    // Source geometry -> the same geometry re-projected onto the real plot size. The native
    // binding keeps writing 600x300 geometries, so each Path remembers what it was given.
    private static readonly ConditionalWeakTable<Path, Projection> Projections = new();
    private static readonly ConditionalWeakTable<ContentPresenter, object> Hooked = new();
    private static readonly object Marker = new();
    private static bool installed;
    private const double CardHeight = 56;
    // The native chart draws into a fixed 600x300 coordinate space (x = sample * 60,
    // y = 300 - value * 300 / max) and the timeline has 11 marks / 60px columns.
    private const double NativePlotHeight = 300;
    private const double NativeColumnWidth = 60;

    private sealed class Projection
    {
        internal Geometry? Source;
        internal Geometry? Produced;
        internal double ScaleX;
        internal double ScaleY;
    }

    private sealed class State
    {
        internal bool Attached;
        internal bool Pending;
        internal bool Applying;
        internal bool Applied;
        internal TabControl? Tab;
        internal ContentPresenter? ContentHost;
        internal ListBox? List;
        internal Style? ListStyle;
        internal ItemsControl? Details;
        internal DockPanel? ContentRoot;
        internal ItemsControl? Area;
        internal Grid? MainGrid;
        internal GroupBox? ChartGroup;
        internal ContentPresenter? ChartPresenter;
        internal ContentPresenter? LegendPresenter;
        internal Canvas? Plot;
        internal ItemsControl? LineLayer;
        internal ListBox? Timeline;
        internal readonly List<Path> Paths = new();
        internal double PlotWidth;
        internal double PlotHeight;
        internal GroupBox? ScreenshotGroup;
        internal Image? Screenshot;
        internal double Width;
        internal double Height;
        internal double GridWidth;
        internal double GridHeight;
        internal int TabIndex = -1;
        internal int Items = -1;
        internal int Retries;
        internal bool EverApplied;
        internal bool TimerInstalled;
    }

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => { if (sender is Window w) Attach(w); }), true);
        foreach (Window window in Application.Current.Windows) Attach(window);
    }

    private static void Attach(Window window)
    {
        var state = States.GetOrCreateValue(window);
        if (state.Attached) return;
        if (HasLoadTab(window)) { AttachCore(window, state); return; }
        // The load-monitor body can be built after Loaded (cold start on another machine), so a
        // single miss must not be read as "this is not the load-monitor window". Probe a few
        // layout passes instead; the editor's main window is always skipped so the large graph
        // tree is never walked.
        if (ReferenceEquals(window, Application.Current.MainWindow)) return;
        int probes = 0;
        EventHandler? probe = null;
        probe = (_, _) =>
        {
            if (++probes > 20) { window.LayoutUpdated -= probe; return; }
            if (!HasLoadTab(window)) return;
            window.LayoutUpdated -= probe;
            AttachCore(window, state);
            Schedule(window);
        };
        window.LayoutUpdated += probe;
    }

    private static bool HasLoadTab(Window window) =>
        Find<TabControl>(window).Any(t => t.Name == "LoadTabControl");

    private static void AttachCore(Window window, State state)
    {
        if (state.Attached) return;
        state.Attached = true;
        // Loaded fires before the first visible frame; pin the window right away so the
        // native size-to-content layout is not what the user sees first.
        PinWindow(window);
        // Only the indicator tabs and the report selector change the body. Inner list/tree
        // selections raise the same routed event; reacting to them re-ran the whole layout
        // on every row click and amplified tab-switch lag.
        window.AddHandler(Selector.SelectionChangedEvent,
            new SelectionChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource is TabControl || e.OriginalSource is ComboBox { Name: "ReportComboxBox" })
                    Schedule(window);
            }), true);
        window.SizeChanged += (_, _) => Schedule(window);
        window.ContentRendered += (_, _) =>
        {
            // ContentRendered can fire again whenever the window content is re-rendered, and
            // each pass used to install another DispatcherTimer plus another Closed handler.
            // Rapid tab switches then accumulated timers (CPU and memory climbing with every
            // switch), so install the watchdog exactly once.
            Schedule(window);
            if (state.TimerInstalled) return;
            state.TimerInstalled = true;
            var started = DateTime.UtcNow;
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += (_, _) =>
            {
                ApplyIfNeeded(window);
                if ((DateTime.UtcNow - started).TotalSeconds > 3) timer.Interval = TimeSpan.FromSeconds(1.5);
            };
            window.Closed += (_, _) => timer.Stop();
            timer.Start();
            ApplyIfNeeded(window);
        };
    }

    private static void Schedule(Window window)
    {
        var state = States.GetOrCreateValue(window);
        state.Applied = false;
        // Apply only when the dispatcher is idle: doing layout work while a tab switch is
        // still rendering made rapid switches progressively slower. ApplicationIdle runs
        // after input, layout and rendering have settled.
        if (state.Pending) return;
        state.Pending = true;
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            state.Pending = false;
            ApplyIfNeeded(window);
        }));
    }

    private static void ApplyIfNeeded(Window window)
    {
        var state = States.GetOrCreateValue(window);
        if (state.Applying) return;
        if (state.Tab == null || !IsAncestor(window, state.Tab))
        {
            state.Tab = Find<TabControl>(window).FirstOrDefault(t => t.Name == "LoadTabControl");
            state.ContentHost = null;
            state.List = null;
            state.ListStyle = null;
            state.Details = null;
            state.ContentRoot = null;
            state.Area = null;
            state.MainGrid = null;
            state.ChartGroup = null;
            state.ChartPresenter = null;
            state.LegendPresenter = null;
            state.ScreenshotGroup = null;
            state.Screenshot = null;
            state.Applied = false;
        }
        var tab = state.Tab;
        if (tab == null) return;
        // During a tab switch the content briefly reports zero size. Applying at that point
        // rewrites widths/scales from the transient values and costs another full layout.
        if (tab.ActualWidth < 200 || tab.ActualHeight < 150) return;
        // A freshly deployed bundle can show the window before the tab body is measured; every
        // part lookup would come back empty and the half-applied layout would then be treated as
        // done. Wait for a realized body - the watchdog timer and SizeChanged keep retrying.
        if (!ContentRealized(state, tab)) return;
        if (tab.SelectedIndex != state.TabIndex)
        {
            // Each indicator tab owns a different visual tree, so cached chart parts from the
            // previous tab must not be reused for the new one.
            state.Area = null;
            state.ChartGroup = null;
            state.ChartPresenter = null;
            state.LegendPresenter = null;
            state.Plot = null;
            state.LineLayer = null;
            state.Timeline = null;
            state.Paths.Clear();
            state.PlotWidth = 0;
            state.PlotHeight = 0;
            state.ScreenshotGroup = null;
            state.Screenshot = null;
            state.MainGrid = null;
            state.Details = null;
            state.Retries = 0;
        }
        // Empty indicator tabs only host a centered text block; they need no adaptation.
        // Touching their layout on every switch added hundreds of milliseconds, so once the
        // window itself has been adapted, leave them to the native layout. The content must be
        // realized first: before the new tab body exists, "no AreaLayer" merely means "not yet".
        if (state.EverApplied && tab.SelectedIndex != state.TabIndex
            && !Find<ItemsControl>(tab).Any(i => i.Name == "AreaLayer"))
        {
            state.Applied = true;
            state.Width = window.ActualWidth;
            state.Height = window.ActualHeight;
            state.GridWidth = 0;
            state.GridHeight = 0;
            state.TabIndex = tab.SelectedIndex;
            state.Details = null;
            state.Items = -1;
            return;
        }
        // Cheap signature: skip the expensive visual-tree passes while nothing changed.
        // The body width is part of the signature because the window can already be at its
        // final size while the tab content is still settling; that produced a chart width
        // computed from a transient (narrower) body that never got corrected.
        bool clean = state.Applied
            && Math.Abs(window.ActualWidth - state.Width) < 0.5
            && Math.Abs(window.ActualHeight - state.Height) < 0.5
            && Math.Abs((state.MainGrid?.ActualWidth ?? 0) - state.GridWidth) < 0.5
            && Math.Abs((state.MainGrid?.ActualHeight ?? 0) - state.GridHeight) < 0.5
            && tab.SelectedIndex == state.TabIndex
            && (state.Details?.Items.Count ?? -1) == state.Items;
        if (clean) return;
        state.Applying = true;
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { Apply(window, state, tab, !state.EverApplied
                    || Math.Abs(window.ActualWidth - state.Width) > 0.5
                    || Math.Abs(window.ActualHeight - state.Height) > 0.5); }
            catch (Exception ex) { EditorEvents.Log("load-layout", "ApplyError", ex.GetBaseException().Message); return; }
            watch.Stop();
            if (watch.ElapsedMilliseconds > 200)
                EditorEvents.Log("load-layout", "ApplySlow", $"{watch.ElapsedMilliseconds}ms tab={tab.SelectedIndex}");
            if (state.Area == null && state.MainGrid == null && state.Details == null
                && state.Retries < 3)
            {
                // Nothing at all was located: the tab body was still being built. Retry through
                // the watchdog instead of marking the window adapted while it still renders the
                // native fixed-size layout.
                state.Retries++;
                state.Applied = false;
                state.TabIndex = tab.SelectedIndex;
                state.Items = -1;
                return;
            }
            state.Retries = 0;
            state.Applied = true;
            state.EverApplied = true;
            state.Width = window.ActualWidth;
            state.Height = window.ActualHeight;
            state.GridWidth = state.MainGrid?.ActualWidth ?? 0;
            state.GridHeight = state.MainGrid?.ActualHeight ?? 0;
            state.TabIndex = tab.SelectedIndex;
            state.Items = state.Details?.Items.Count ?? -1;
        }
        finally { state.Applying = false; }
    }

    private static void Apply(Window window, State state, TabControl tab, bool windowChanged)
    {
        // The window shell and header cards only depend on the window size. Re-writing them on
        // every tab switch invalidated the whole tree again and multiplied the native switch
        // cost (the header alone is four templated cards).
        if (windowChanged)
        {
            CompactWindow(window, state);
            CompactCards(tab);
        }
        StretchContentWidth(window, tab);
        CompactAnomalyList(state, tab);
        LayoutChartAndDetails(state, tab);
    }

    private static void PinWindow(Window window)
    {
        // The native window sizes itself to its content (SizeToContent=WidthAndHeight).
        // Once the chart and list shrink, content sizing would collapse the window to a
        // narrow column, so pin it to the work area before the first frame.
        if (window.SizeToContent == SizeToContent.Manual) return;
        var work = SystemParameters.WorkArea;
        window.SizeToContent = SizeToContent.Manual;
        window.Width = work.Width;
        window.Height = work.Height;
        window.Left = work.Left;
        window.Top = work.Top;
    }

    private static void CompactWindow(Window window, State state)
    {
        PinWindow(window);
        if (window.Padding.Left > 16) window.Padding = new Thickness(16);
        // The template centers the content root so a size-to-content window hugs its
        // children. After pinning the window to the work area the root must fill it again,
        // otherwise the chart/list desired width keeps the whole dialog in a narrow column.
        if (state.ContentRoot == null || !IsAncestor(window, state.ContentRoot))
            state.ContentRoot = Find<DockPanel>(window).FirstOrDefault(d => d.Name == "ContentRoot");
        var dock = state.ContentRoot;
        if (dock != null)
        {
            // The template pins this root to 280px wide for size-to-content windows. A local
            // Width survives/binding resets would win again, so enforce a minimum instead:
            // MinWidth/MinHeight take precedence over Width/Height during layout.
            dock.SetValue(FrameworkElement.WidthProperty, double.NaN);
            dock.SetValue(FrameworkElement.HeightProperty, double.NaN);
            dock.SetValue(FrameworkElement.MinWidthProperty, Math.Max(0, window.ActualWidth - 32));
            dock.SetValue(FrameworkElement.MinHeightProperty, Math.Max(0, window.ActualHeight - 32));
            dock.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            dock.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        }
        // The window template binds this presenter margin to Padding; pin it as well so a
        // future template change cannot reintroduce the 24px inset.
        foreach (var presenter in Find<ContentPresenter>(window))
            if (presenter.Margin.Left >= 24 && presenter.ActualWidth > window.ActualWidth * 0.8)
                presenter.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(16));
    }

    private static void StretchContentWidth(Window window, TabControl tab)
    {
        if (tab.ActualWidth < 100) return;
        // The template centers the whole body and keeps it at its desired width. Enforcing a
        // minimum on each ancestor of the tab control makes the body fill the pinned window.
        double min = Math.Max(0, window.ActualWidth - 80);
        for (var node = VisualTreeHelper.GetParent(tab); node != null && !ReferenceEquals(node, window);
             node = VisualTreeHelper.GetParent(node))
            if (node is FrameworkElement element)
                element.SetValue(FrameworkElement.MinWidthProperty, min);

        // The tab control's own template root is pinned to its header width (280px). Widen it
        // and its direct children (header strip and content host) the same way.
        if (VisualTreeHelper.GetChildrenCount(tab) == 0) return;
        if (VisualTreeHelper.GetChild(tab, 0) is not FrameworkElement root) return;
        double width = Math.Max(min - 32, tab.ActualWidth);
        root.SetValue(FrameworkElement.MinWidthProperty, width);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (VisualTreeHelper.GetChild(root, i) is FrameworkElement child && child is not TabItem)
                child.SetValue(FrameworkElement.MinWidthProperty, width - 20);

        // The selected tab body repeats the same pinning inside ContentHost.
        var host = Find<ContentPresenter>(tab).FirstOrDefault(p => p.Name == "ContentHost");
        var body = host == null ? null : Find<DockPanel>(host).FirstOrDefault();
        if (host != null && body != null)
            body.SetValue(FrameworkElement.MinWidthProperty, Math.Max(0, host.ActualWidth - 8));
    }

    private static void CompactCards(TabControl tab)
    {
        var header = Find<UniformGrid>(tab).FirstOrDefault();
        if (header == null) return;
        foreach (var card in header.Children.OfType<TabItem>())
        {
            card.SetCurrentValue(FrameworkElement.HeightProperty, CardHeight);
            card.SetCurrentValue(FrameworkElement.MinHeightProperty, 0d);
            card.SetCurrentValue(Control.PaddingProperty, new Thickness(6));
            card.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
            card.SetCurrentValue(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch);
            card.SetCurrentValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);

            var icon = Find<Border>(card).FirstOrDefault(b => b.ActualWidth is >= 55 and <= 90 && b.ActualHeight is >= 55 and <= 90);
            if (icon != null)
            {
                // Keep the original 24px glyph and its 1.5x layout transform (36px); a 44px
                // frame leaves margins on every side. Shrinking the Path itself clipped it.
                icon.SetCurrentValue(FrameworkElement.WidthProperty, 44d);
                icon.SetCurrentValue(FrameworkElement.HeightProperty, 44d);
                icon.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
            }
            foreach (var presenter in Find<ContentPresenter>(card))
                if (presenter.Margin.Left >= 10)
                    presenter.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(6));

            var title = Find<TextBlock>(card).FirstOrDefault(t => t.Name == "TxtTitle" || AutomationProperties.GetAutomationId(t) == "TxtTitle");
            var number = Find<TextBlock>(card).FirstOrDefault(t => t.Name == "TxtNum" || AutomationProperties.GetAutomationId(t) == "TxtNum");
            if (title != null) title.SetCurrentValue(TextBlock.FontSizeProperty, 13d);
            if (number != null) number.SetCurrentValue(TextBlock.FontSizeProperty, 16d);
            // The tab template centers the header content; force the icon+text row to fill.
            if (title?.Parent is Grid && card.ActualWidth > 100 && Ancestor<DockPanel>(title, d => true) is { } content)
                content.SetValue(FrameworkElement.MinWidthProperty, Math.Max(120, card.ActualWidth - 64));

            // Stacked rows become one row with the number beside the caption.
            if (title?.Parent is not Grid host || number == null || !ReferenceEquals(number.Parent, host)) continue;
            if (host.RowDefinitions.Count >= 2) host.RowDefinitions[1].Height = new GridLength(0);
            if (host.ColumnDefinitions.Count == 0)
            {
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }
            Grid.SetRow(title, 0);
            Grid.SetRow(number, 0);
            Grid.SetColumn(title, 0);
            Grid.SetColumn(number, 1);
            title.SetCurrentValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            title.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            number.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            number.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 0, 0));
        }
    }

    private static void CompactAnomalyList(State state, TabControl tab)
    {
        var list = state.List;
        if (list == null || !IsAncestor(tab, list))
        {
            list = Find<ListBox>(tab).FirstOrDefault(l => l.Name == "LeftList");
            state.List = list;
            state.ListStyle = null;
        }
        if (list == null) return;
        var column = Ancestor<DockPanel>(list, d => d.ActualWidth > 300);
        if (column != null)
        {
            // Narrow the list proportionally so chart and screenshot keep their space on
            // smaller displays while the time/value gap stays tight.
            double width = Math.Clamp(SystemParameters.WorkArea.Width * 0.19, 210, 290);
            if (Math.Abs(column.Width - width) > 0.5) column.Width = width;
        }
        // Creating a new style on every pass re-generates all 100+ item containers and was
        // a main source of the tab-switch lag. Reuse the sealed style until the list or its
        // native style changes.
        if (ListStyles.TryGetValue(list, out var existing))
        {
            if (!ReferenceEquals(list.ItemContainerStyle, existing)) list.ItemContainerStyle = existing;
            return;
        }
        var style = new Style(typeof(ListBoxItem), list.ItemContainerStyle);
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 30d));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 0, 6, 0)));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 0)));
        style.Seal();
        ListStyles.Add(list, style);
        state.ListStyle = style;
        list.ItemContainerStyle = style;
    }

    private static void LayoutChartAndDetails(State state, TabControl tab)
    {
        var area = state.Area;
        if (area == null || !IsAncestor(tab, area))
        {
            state.Area = area = Find<ItemsControl>(tab).FirstOrDefault(i => i.Name == "AreaLayer");
            state.ChartGroup = null;
            state.ChartPresenter = null;
            state.LegendPresenter = null;
            state.Plot = null;
            state.LineLayer = null;
            state.Timeline = null;
            state.Paths.Clear();
            state.PlotWidth = 0;
            state.PlotHeight = 0;
            state.ScreenshotGroup = null;
            state.Screenshot = null;
            state.MainGrid = null;
        }
        if (area == null) return;
        if (state.ChartGroup == null || state.ChartPresenter == null || !IsAncestor(tab, state.ChartGroup))
        {
            var presenter = Ancestor<ContentPresenter>(area, p => p.ActualWidth > 400);
            var group = presenter == null ? null : Ancestor<GroupBox>(presenter, _ => true);
            if (presenter == null || group == null) return;
            state.ChartPresenter = presenter;
            state.LegendPresenter = (presenter.Parent as Panel)?.Children.OfType<ContentPresenter>()
                .FirstOrDefault(p => !ReferenceEquals(p, presenter));
            state.ChartGroup = group;
            state.ScreenshotGroup = (group.Parent as Panel)?.Children.OfType<GroupBox>().LastOrDefault();
            state.MainGrid = Ancestor<Grid>(group, g => g.RowDefinitions.Count >= 2);
        }
        var chartGroup = state.ChartGroup;
        var chartPresenter = state.ChartPresenter;
        var mainGrid = state.MainGrid;
        if (chartGroup == null || chartPresenter == null || mainGrid == null) return;
        if (mainGrid.ActualWidth < 400 || mainGrid.ActualHeight < 260) return;

        // Native metrics: the chart is a 640x364 presenter whose plot is a fixed 600x300
        // coordinate space, and the legend is a 300px column of 300x55 progress rows.
        // Scaling the 640px artwork shrinks the axis labels with it and thickens the strokes,
        // so the plot is re-drawn at the real pixel size instead (RedrawPlot) while the legend
        // keeps its native column width.
        // The row then fills the width: chart + 12 gap + screenshot (DockPanel last-child fill).
        const double legendWidth = 340; // native 300px column + its 20px side margins
        double available = Math.Max(480, mainGrid.ActualWidth - 48);
        double rowHeight = Math.Clamp(mainGrid.ActualHeight * 0.48, 290, 360);
        double screenshotWidth = Math.Clamp(available * 0.30, 260, 460);
        double chartWidth = Math.Max(520, available - 12 - screenshotWidth);
        // The presenter sits left of the 340px legend inside the group; give it the rest.
        double plotHostWidth = Math.Max(280, chartWidth - legendWidth - 20);

        StretchChart(chartPresenter, plotHostWidth);
        if (state.LegendPresenter != null) StretchLegend(state.LegendPresenter);

        // A NaN Width made "Math.Abs(Width - target) > 0.5" false, so this explicit width was
        // never applied and both groups fell back to their (much smaller) content width.
        if (!(Math.Abs(chartGroup.Width - chartWidth) <= 0.5)) chartGroup.Width = chartWidth;

        var screenshotGroup = state.ScreenshotGroup;
        if (screenshotGroup != null)
        {
            // The chart row is a DockPanel whose last child fills the remaining width; the old
            // Left alignment kept the group at its 16:9 content width and left a blank strip.
            screenshotGroup.ClearValue(FrameworkElement.WidthProperty);
            screenshotGroup.SetValue(FrameworkElement.MinWidthProperty, 0d);
            screenshotGroup.SetValue(FrameworkElement.MaxWidthProperty, double.PositiveInfinity);
            screenshotGroup.SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            screenshotGroup.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            FillScreenshot(state, screenshotGroup);
        }

        // Chart row keeps the scaled chart height; the detail row takes everything else. A
        // fixed row height is used because the native chart host keeps a 432px minimum in
        // its measure pass even after the visual is scaled, which would clip the details.
        mainGrid.RowDefinitions[0].MinHeight = 0;
        mainGrid.RowDefinitions[0].Height = new GridLength(rowHeight);
        if (!mainGrid.RowDefinitions[1].Height.IsStar)
            mainGrid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
        mainGrid.RowDefinitions[1].MinHeight = 0;

        if (chartGroup.Parent is DockPanel chartRow && chartRow.Children.OfType<GroupBox>().Count() > 1)
        {
            // The presenter used to keep the native 364px height, which made the group taller
            // than its row and clip the detail table, so the row was pinned to Top. Now that the
            // plot is re-drawn at whatever size it gets, the row can fill its height instead.
            chartRow.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            chartRow.SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        }

        // The final plot size is only known after the fixed row height and the presenter width
        // above have been laid out, and data refreshes replace Path.Data without changing the
        // layout signature at all. Watching the chart's own layout covers both cases.
        if (!Hooked.TryGetValue(chartPresenter, out _))
        {
            Hooked.Add(chartPresenter, Marker);
            chartPresenter.LayoutUpdated += (_, _) => RedrawPlot(state);
        }
        RedrawPlot(state);

        var detailsTitle = Find<TextBlock>(mainGrid).FirstOrDefault(t => t.Text == "负载详情");
        var detailsHeader = detailsTitle == null ? null : Ancestor<DockPanel>(detailsTitle, d => true);
        var detailsRow = detailsHeader == null ? null : Ancestor<DockPanel>(detailsHeader, d => true);
        if (detailsRow != null)
            detailsRow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        foreach (var element in Find<FrameworkElement>(mainGrid))
            if (element.GetType().Name == "TreeListView")
            {
                state.Details = element as ItemsControl;
                // The native tree sits in a bottom-docked container that keeps its 114px
                // content height. Give the whole chain a minimum so rows are laid out.
                for (var node = (DependencyObject)element; node != null && !ReferenceEquals(node, mainGrid);
                     node = VisualTreeHelper.GetParent(node))
                    if (node is FrameworkElement part)
                    {
                        part.SetValue(FrameworkElement.MinHeightProperty, 200d);
                        part.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
                    }
                CompactDetails(element);
            }
    }

    private static void StretchChart(ContentPresenter presenter, double width)
    {
        // The presenter no longer scales the 640x364 artwork; it fills the space left of the
        // legend and the plot inside is re-drawn at whatever size that turns out to be.
        if (presenter.LayoutTransform is not Transform { Value.IsIdentity: true })
            presenter.SetValue(FrameworkElement.LayoutTransformProperty, Transform.Identity);
        if (!(Math.Abs(presenter.Width - width) <= 0.5)) presenter.Width = width;
        if (!double.IsNaN(presenter.Height)) presenter.SetValue(FrameworkElement.HeightProperty, double.NaN);
        if (presenter.MinHeight > 0) presenter.SetValue(FrameworkElement.MinHeightProperty, 0d);
        if (presenter.VerticalAlignment != VerticalAlignment.Stretch)
            presenter.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        // The axis label of the last time mark is centred on the right edge of the plot, exactly
        // like the first one is on the left edge; the native template only reserved the left
        // margin, so the trailing label was clipped.
        var panel = Find<DockPanel>(presenter).FirstOrDefault();
        if (panel != null && Math.Abs(panel.Margin.Right - 20) > 0.5)
            panel.SetValue(FrameworkElement.MarginProperty, new Thickness(panel.Margin.Left, panel.Margin.Top, 20, panel.Margin.Bottom));
    }

    private static void RedrawPlot(State state)
    {
        var area = state.Area;
        if (area == null) return;
        // AreaLayer sits directly inside the plot canvas; its layers are the only paths whose
        // geometry uses the native 600x300 space (the hover bubble is a different path).
        if (state.Plot == null || !ReferenceEquals(VisualTreeHelper.GetParent(area), state.Plot))
        {
            state.Plot = VisualTreeHelper.GetParent(area) as Canvas;
            state.LineLayer = state.Plot == null ? null : Find<ItemsControl>(state.Plot).FirstOrDefault(i => i.Name == "FillLayer");
            state.Timeline = null;
            state.Paths.Clear();
        }
        var canvas = state.Plot;
        if (canvas == null) return;
        double width = canvas.ActualWidth, height = canvas.ActualHeight;
        // Before the first layout pass the plot reports zero; projecting then would fold every
        // curve onto the origin. The layout callback runs again once a real size exists.
        if (width < 80 || height < 40) return;
        bool resized = Math.Abs(width - state.PlotWidth) > 0.5 || Math.Abs(height - state.PlotHeight) > 0.5;
        // An empty list means the item containers were not generated yet; keep waiting instead
        // of recording this size as done.
        if (!resized && state.Paths.Count > 0 && !PathsChanged(state)) return;
        if (state.Paths.Count == 0 || resized || ContainersRebuilt(state))
        {
            state.Paths.Clear();
            state.Paths.AddRange(Find<Path>(area));
            if (state.LineLayer != null) state.Paths.AddRange(Find<Path>(state.LineLayer));
        }

        var timeline = state.Timeline ??= (VisualTreeHelper.GetParent(canvas) as Grid)?.Children.OfType<ListBox>().FirstOrDefault();
        // Sample k is drawn at x = k * 60 and the timeline puts one mark per sample, so the
        // native drawing always spans (marks - 1) columns.
        double nativeWidth = timeline != null && timeline.Items.Count > 1
            ? (timeline.Items.Count - 1) * NativeColumnWidth
            : 10 * NativeColumnWidth;
        double sx = width / nativeWidth;
        double sy = height / NativePlotHeight;
        foreach (var path in state.Paths) Project(path, sx, sy);
        state.PlotWidth = width;
        state.PlotHeight = height;
        FitTimeline(timeline, width);
        FitLimitLines(canvas);
    }

    private static bool ContainersRebuilt(State state)
    {
        // ItemsSource replacements regenerate the item containers, and the fresh paths have no
        // projection yet. The generator is the cheapest way to notice that.
        var area = state.Area;
        if (area == null || area.Items.Count == 0) return false;
        if (area.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container) return false;
        var current = Find<Path>(container).FirstOrDefault();
        return current != null && !ReferenceEquals(current, state.Paths[0]);
    }

    private static bool PathsChanged(State state)
    {
        foreach (var path in state.Paths)
            if (path.Data == null || !Projections.TryGetValue(path, out var entry)
                || !ReferenceEquals(path.Data, entry.Produced))
                return true;
        return false;
    }

    private static void Project(Path path, double sx, double sy)
    {
        var current = path.Data;
        if (current == null) return;
        var entry = Projections.GetOrCreateValue(path);
        bool ours = ReferenceEquals(current, entry.Produced);
        if (ours && Math.Abs(entry.ScaleX - sx) < 0.0005 && Math.Abs(entry.ScaleY - sy) < 0.0005) return;
        // When the native binding has not fired yet the current Data is still the source; once
        // we have replaced it the original is kept here so a resize can re-project from it.
        var source = ours ? entry.Source : current;
        if (source == null) return;
        var projected = ProjectGeometry(source, sx, sy);
        if (projected == null) return;
        entry.Source = source;
        entry.Produced = projected;
        entry.ScaleX = sx;
        entry.ScaleY = sy;
        // SetCurrentValue keeps the native binding alive: the next refresh of pathGeometry
        // overwrites the value and the layout callback re-projects it.
        path.SetCurrentValue(Path.DataProperty, projected);
    }

    private static Geometry? ProjectGeometry(Geometry source, double sx, double sy)
    {
        PathGeometry flat;
        try { flat = source.GetFlattenedPathGeometry(); }
        catch (Exception) { return null; }
        var result = new PathGeometry();
        foreach (var figure in flat.Figures)
        {
            var points = new PointCollection();
            bool polyline = true;
            foreach (var segment in figure.Segments)
            {
                if (segment is PolyLineSegment poly)
                    foreach (var point in poly.Points) points.Add(new Point(point.X * sx, point.Y * sy));
                else if (segment is LineSegment line)
                    points.Add(new Point(line.Point.X * sx, line.Point.Y * sy));
                else { polyline = false; break; }
            }
            if (!polyline) continue;
            result.Figures.Add(new PathFigure(
                new Point(figure.StartPoint.X * sx, figure.StartPoint.Y * sy),
                new PathSegment[] { new PolyLineSegment(points, true) }, figure.IsClosed));
        }
        if (result.Figures.Count == 0) return null;
        result.Freeze();
        return result;
    }

    private static void FitTimeline(ListBox? timeline, double width)
    {
        int count = timeline?.Items.Count ?? 0;
        if (timeline == null || count < 2) return;
        // The native grid overflows half a column on both sides (600px plot, 11 marks, -30px
        // margins) so the first mark sits exactly on the left edge and the last on the right.
        // Recompute that overflow for the real width to keep the gridlines under the curves.
        double side = width / (2.0 * (count - 1));
        if (Math.Abs(timeline.Margin.Left + side) > 0.5 || Math.Abs(timeline.Margin.Right + side) > 0.5)
            timeline.Margin = new Thickness(-side, 0, -side, 0);
    }

    private static void FitLimitLines(Canvas canvas)
    {
        // The two threshold markers are 0-height presenters whose Canvas.Top is bound to an
        // offset in the native 300px space; re-plotting the curves without moving them would
        // leave the limit lines floating away from the values they mark.
        foreach (var marker in canvas.Children.OfType<ContentPresenter>())
        {
            if (marker.Height != 0) continue;
            if (BindingOperations.GetMultiBinding(marker, Canvas.TopProperty) != null) continue;
            var legacy = BindingOperations.GetBinding(marker, Canvas.TopProperty);
            string? name = legacy?.Path?.Path;
            if (string.IsNullOrEmpty(name) || name.Contains('.')) continue;
            var multi = new MultiBinding { Converter = ProjectTopConverter.Instance, Mode = BindingMode.OneWay };
            multi.Bindings.Add(new Binding(name));
            multi.Bindings.Add(new Binding(nameof(FrameworkElement.ActualHeight))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Canvas), 1)
            });
            marker.SetBinding(Canvas.TopProperty, multi);
        }
    }

    private sealed class ProjectTopConverter : IMultiValueConverter
    {
        internal static readonly ProjectTopConverter Instance = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length < 2 || values[0] == null || values[0] == DependencyProperty.UnsetValue) return 0d;
            if (values[1] is not double height) return 0d;
            return System.Convert.ToDouble(values[0], CultureInfo.InvariantCulture) * height / NativePlotHeight;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private static void FillScreenshot(State state, GroupBox group)
    {
        var image = state.Screenshot;
        if (image == null || !IsAncestor(group, image))
            state.Screenshot = image = Find<Image>(group).FirstOrDefault();
        if (image == null) return;
        // The native frame keeps the 16:9 bitmap at its natural width, so a widened group left
        // a wide dark strip on the right. Fill the frame and clip the small overscan instead.
        image.SetValue(FrameworkElement.WidthProperty, double.NaN);
        image.SetValue(FrameworkElement.HeightProperty, double.NaN);
        image.SetValue(Image.StretchProperty, Stretch.UniformToFill);
        image.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        image.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        if (image.Margin.Left > 12) image.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(6));
        for (var node = (DependencyObject?)image.Parent; node != null && !ReferenceEquals(node, group);
             node = VisualTreeHelper.GetParent(node))
            if (node is FrameworkElement host)
            {
                host.SetValue(FrameworkElement.WidthProperty, double.NaN);
                host.SetValue(FrameworkElement.MinWidthProperty, 0d);
                host.SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
                host.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
                host.SetValue(UIElement.ClipToBoundsProperty, true);
            }
    }

    private static void StretchLegend(ContentPresenter legend)
    {
        // The legend holds 300x55 progress rows. It used to be shrunk with the chart (0.40x),
        // which made the percentage bars unreadable. Keep the native 300px column and let the
        // rows share the full row height so the bars are redrawn at a usable size.
        legend.LayoutTransform = Transform.Identity;
        legend.SetValue(FrameworkElement.WidthProperty, 300d);
        legend.SetValue(FrameworkElement.HeightProperty, double.NaN);
        legend.SetValue(FrameworkElement.MinWidthProperty, 0d);
        legend.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        var items = Find<ItemsControl>(legend).FirstOrDefault();
        if (items != null)
        {
            items.SetValue(FrameworkElement.HeightProperty, double.NaN);
            items.SetValue(FrameworkElement.MinHeightProperty, 0d);
            items.SetCurrentValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            items.SetCurrentValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        }
    }

    private static void CompactDetails(FrameworkElement tree)
    {
        if (tree is not ItemsControl items) return;
        // TreeListView derives from TreeView and exposes its own View property, so resolve
        // the GridView through reflection instead of a ListView cast. The native fixed widths
        // summed to ~1045px inside a ~1174px table, so the header row stretched while the
        // cells did not and the trailing columns were clipped. Columns are re-derived from the
        // live table width (not a scaled copy) so the grid is redrawn for the actual space.
        var grid = (tree as ListView)?.View as GridView
                   ?? tree.GetType().GetProperty("View")?.GetValue(tree) as GridView;
        if (grid != null && tree.ActualWidth >= 400)
        {
            double[] weights = { 2.55, 0.91, 1.0, 1.05, 1.18, 1.0, 1.18, 0.64 };
            // Leave room for the tree indent and the vertical scrollbar; filling to the last
            // pixel made the native horizontal scrollbar appear under the rows.
            double total = Math.Max(900, tree.ActualWidth - 80);
            double sum = 0;
            for (int i = 0; i < grid.Columns.Count; i++) sum += i < weights.Length ? weights[i] : 1.0;
            double unit = total / sum;
            for (int i = 0; i < grid.Columns.Count; i++)
            {
                double width = Math.Round((i < weights.Length ? weights[i] : 1.0) * unit);
                if (!(Math.Abs(grid.Columns[i].Width - width) <= 0.5)) grid.Columns[i].Width = width;
            }
        }
        // Padding and row containers only need to be applied once per table instance;
        // repeating it re-created the grid cells and their bindings on every tab switch.
        if (Compacted.TryGetValue(tree, out _)) return;
        Compacted.Add(tree, Marker);
        if (tree is Control control)
            control.SetValue(Control.PaddingProperty, new Thickness(8, 6, 8, 10));
        // No UpdateLayout here: forcing a synchronous layout of 60+ virtualized rows inside
        // a dispatcher timer stalled the UI during tab switches.
        for (int i = 0; i < items.Items.Count; i++)
            if (items.ItemContainerGenerator.ContainerFromIndex(i) is Control container)
            {
                container.SetValue(Control.PaddingProperty, new Thickness(4, 0, 4, 0));
                container.SetValue(FrameworkElement.MinHeightProperty, 0d);
                container.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
            }
    }

    private static bool ContentRealized(State state, TabControl tab)
    {
        // The tab body lives in the template's ContentHost presenter. Until that presenter has a
        // measured child, "no AreaLayer / no UniformGrid / no LeftList" only means "not yet".
        var host = state.ContentHost;
        if (host == null || !IsAncestor(tab, host))
            state.ContentHost = host = Find<ContentPresenter>(tab).FirstOrDefault(p => p.Name == "ContentHost");
        if (host == null) return true; // template without ContentHost: rely on the size checks above
        if (VisualTreeHelper.GetChildrenCount(host) == 0) return false;
        var body = VisualTreeHelper.GetChild(host, 0) as FrameworkElement;
        return body == null || (body.ActualWidth > 0 && body.ActualHeight > 0);
    }

    private static bool IsAncestor(DependencyObject root, DependencyObject node)
    {
        for (var current = VisualTreeHelper.GetParent(node); current != null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, root)) return true;
        return false;
    }

    private static T? Ancestor<T>(DependencyObject node, Func<T, bool> predicate) where T : DependencyObject
    {
        for (var current = VisualTreeHelper.GetParent(node); current != null; current = VisualTreeHelper.GetParent(current))
            if (current is T match && predicate(match)) return match;
        return null;
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        // Item containers pull in the anomaly rows (100+) and the detail table cells; they are
        // never targets of this adapter and made every full-tree pass several times slower.
        if (root is ListBoxItem or ListViewItem or TreeViewItem or GridViewRowPresenter) yield break;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
