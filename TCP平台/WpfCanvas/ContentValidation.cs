using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

internal static class ContentValidation
{
    private static readonly ConditionalWeakTable<object, object> Entries = new();
    private static readonly ConditionalWeakTable<Menu, object> Menus = new();
    private static readonly ConditionalWeakTable<Window, ContentValidationPane> Panes = new();
    private static DispatcherTimer? startup;

    internal static void Install()
    {
        EventManager.RegisterClassHandler(typeof(Menu), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Observe((Menu)sender)));
        // Some WPF template branches never broadcast Loaded when no element has an
        // instance-level Loaded handler. Probe until the first native header is ready.
        startup = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        startup.Tick += (_, _) => FindHeader();
        startup.Start();
        FindHeader();
    }

    private static void FindHeader()
    {
        foreach (Window window in Application.Current.Windows)
        {
            var header = GraphPicture.Children<Menu>(window).FirstOrDefault(IsHeader);
            if (header != null) { Observe(header); Bind(header); }
            if (startup == null) return;
        }
    }

    private static bool IsHeader(Menu menu) =>
        menu.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path == "vmMenu.vmItems";

    private static void Observe(Menu menu)
    {
        if (!IsHeader(menu) || Menus.TryGetValue(menu, out _)) return;
        Menus.Add(menu, new object());
        // The header can load before the editor has assigned its menu view model.
        DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(Menu))
            .AddValueChanged(menu, SourceChanged);
        menu.Unloaded += MenuUnloaded;
        Bind(menu);
    }

    private static void MenuUnloaded(object sender, RoutedEventArgs args)
    {
        var menu = (Menu)sender;
        menu.Unloaded -= MenuUnloaded;
        DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(Menu))
            .RemoveValueChanged(menu, SourceChanged);
        Menus.Remove(menu);
    }

    private static void SourceChanged(object? sender, EventArgs args) => Bind((Menu)sender!);

    private static void Bind(Menu menu)
    {
        try
        {
            var window = Window.GetWindow(menu);
            var model = menu.DataContext?.GetType().GetProperty("vmMenu")?.GetValue(menu.DataContext);
            if (window == null || model == null || Entries.TryGetValue(model, out _)) return;
            // Native header model's append action (text, click, checked). Use the signature
            // rather than a release-specific obfuscated name.
            var append = model.GetType().GetMethods().Single(m =>
                m.ReturnType == model.GetType() && m.GetParameters().Select(p => p.ParameterType)
                    .SequenceEqual(new[] { typeof(string), typeof(Action), typeof(bool) }));
            var entry = append.Invoke(model, ["内容校验", (Action)(() => Open(window)), false])
                ?? throw new InvalidOperationException("编辑器未创建校验菜单项");
            Entries.Add(model, entry);
            RoomUi.Bind(window, model, append);
            startup?.Stop();
            startup = null;
            EditorEvents.Log("validation", "MenuReady");
        }
        catch (Exception ex) { EditorEvents.Log("validation", "MenuError", ex.GetBaseException().Message); }
    }

    private static void Open(Window window)
    {
        try
        {
            Pane(window).OpenPane();
        }
        catch (Exception ex)
        {
            EditorEvents.Log("validation", "OpenError", ex.GetBaseException().Message);
            MessageBox.Show(window, ex.GetBaseException().Message, "内容校验");
        }
    }

    internal static Window MainWindow() => Application.Current.Windows.Cast<Window>()
        .FirstOrDefault(w => GraphPicture.Children<Menu>(w).Any(IsHeader))
        ?? throw new InvalidOperationException("尚未找到编辑器的顶部菜单");

    internal static ContentValidationPane ExistingPane(Window window) =>
        Panes.TryGetValue(window,out var pane) && pane.IsVisible ? pane :
            throw new InvalidOperationException("请先打开内容校验");

    internal static ContentValidationPane Pane(Window window)
    {
        if (!Panes.TryGetValue(window, out var pane))
        {
            // Template_MainWindowBody places windowContent at z=0 and native dialogs at z=2.
            var content = GraphPicture.Children<ContentControl>(window).FirstOrDefault(c =>
                c.GetBindingExpression(ContentControl.ContentProperty)?.ParentBinding.Path?.Path == "windowContent");
            if (content == null || VisualTreeHelper.GetParent(content) is not Grid host)
                throw new InvalidOperationException("无法定位当前版本编辑器的 windowContent 容器");
            pane = new ContentValidationPane(window, content);
            Panel.SetZIndex(pane, 1);
            host.Children.Add(pane);
            Panes.Add(window, pane);
            window.Closed += (_, _) => pane.ClosePane();
        }
        return pane;
    }

    internal static void Hide(Window window)
    {
        if (Panes.TryGetValue(window, out var pane) && pane.IsVisible) pane.ClosePane();
    }
}

internal sealed class ContentValidationPane : Grid
{
    private const int PageSize = 12;
    private const string DefaultScope = "关卡检查读取已保存的存档与关联资源，节点图风险检查读取编辑器已加载的图。";
    private readonly TextBlock scope = Label(13, "Foreground_3");
    private readonly TextBlock level = Label(17, "Foreground_0");
    private readonly TextBlock summary = Label(14, "Foreground_2");
    private readonly TextBlock pageLabel = Label(14, "Foreground_2");
    private readonly StackPanel resultList = new();
    private readonly ScrollViewer scroller;
    private readonly Button back, forward;
    private readonly Dictionary<string, Button> filters = new();
    private readonly Window window;
    private List<ValidationRow> rows = [];
    private string category = "";
    private int page;
    private CancellationTokenSource? scan;
    private FileSystemWatcher? watcher;
    private long generation;
    private Task? currentCheck;
    private bool hasResults;
    private string? resultSession;

    private sealed record Receipt(string Source, Guid RequestId, int ProcessId, DateTimeOffset CheckedAt);
    private sealed record Report(JsonElement LevelId, string? LevelName, JsonElement Revision, List<ValidationRow> Results,
        Receipt? Receipt = null);
    private sealed record SaveReport(Report? Report, List<ValidationRow> Rows);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    internal ContentValidationPane(Window window, FrameworkElement editorContent)
    {
        this.window = window;
        Resources = ContentValidationTheme.For(window, editorContent);
        Name = "OfflineContentValidation";
        Focusable = true;
        Visibility = Visibility.Collapsed;
        SetResourceReference(BackgroundProperty, "SolidColorBrush_ThemeCommon_Background_2");
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(24, 16, 24, 8) };
        Children.Add(header);
        var actions = new DockPanel();
        header.Children.Add(actions);
        var close = ActionButton("返回编辑器", ClosePane);
        DockPanel.SetDock(close, Dock.Right);
        actions.Children.Add(close);
        var refresh = ActionButton("重新校验", OpenPane);
        DockPanel.SetDock(refresh, Dock.Right);
        actions.Children.Add(refresh);
        var title = Label(22, "Foreground_0");
        title.Text = "内容校验";
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(title);
        level.Margin = new Thickness(0, 8, 0, 2);
        header.Children.Add(level);
        scope.Text = DefaultScope;
        header.Children.Add(scope);
        var controls = new WrapPanel { Margin = new Thickness(0, 10, 0, 4) };
        header.Children.Add(controls);
        foreach (var (id, name) in new[] { ("", "全部"), ("playtest", "试玩校验"), ("risk", "风险检查") })
        {
            var choice = ActionButton(name, () => { category = id; page = 0; Render(); });
            filters.Add(id, choice);
            controls.Children.Add(choice);
        }
        header.Children.Add(summary);

        scroller = new ScrollViewer { Content = resultList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(24, 0, 18, 0) };
        SetRow(scroller, 1);
        Children.Add(scroller);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(10) };
        SetRow(footer, 2);
        Children.Add(footer);
        back = ActionButton("上一页", () => { page--; Render(); });
        forward = ActionButton("下一页", () => { page++; Render(); });
        pageLabel.VerticalAlignment = VerticalAlignment.Center;
        pageLabel.Margin = new Thickness(8, 0, 12, 0);
        footer.Children.Add(back);
        footer.Children.Add(pageLabel);
        footer.Children.Add(forward);
        Unloaded += (_, _) => CancelScan();
        PreviewKeyDown += (_, e) => {
            if (e.Key == Key.Escape) { e.Handled = true; ClosePane(); }
        };
    }

    private static TextBlock Label(double size, string brush)
    {
        var text = new TextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "BeyondDefaultFontFamily");
        text.SetResourceReference(TextBlock.ForegroundProperty, "SolidColorBrush_ThemeCommon_" + brush);
        return text;
    }

    private static Button ActionButton(string label, Action click)
    {
        // Native dialog templates bind their TextBlock to DataContext.text.
        var button = new Button { Content = label, DataContext = new { text = label }, MinWidth = 84,
            Margin = new Thickness(0, 0, 6, 0) };
        button.SetResourceReference(StyleProperty, "Style_Button_DialogCommon");
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    internal void OpenPane()
    {
        Visibility = Visibility.Visible;
        Focus();
        currentCheck = RefreshAsync();
    }

    internal void ClosePane()
    {
        CancelScan();
        hasResults = false;
        Visibility = Visibility.Collapsed;
        rows.Clear();
        resultList.Children.Clear();
    }

    internal async Task<object> ResultsAsync(bool refresh, string? filter, int offset, int limit, CancellationToken token)
    {
        if (filter is not (null or "" or "playtest" or "risk") || offset < 0 || limit <= 0)
            throw new ArgumentException("校验分组或分页参数无效");
        if (refresh) OpenPane();
        if (currentCheck == null || !IsVisible) throw new InvalidOperationException("请先打开内容校验");
        var requested = currentCheck;
        await requested.WaitAsync(token);
        if (OnlineSession.Enabled && (resultSession==null || OnlineSession.Read()?.Token!=resultSession))
            throw new InvalidOperationException("当前校验结果属于其他会话，请先在编辑器中刷新内容校验。");
        if (!hasResults || currentCheck != requested || !IsVisible)
            throw new InvalidOperationException("当前校验结果不可用。" + summary.Text);
        var items = rows.Where(row => string.IsNullOrEmpty(filter) || row.Category == filter).ToList();
        return new { level = level.Text, total = items.Count, offset, limit,
            results = items.Skip(offset).Take(limit).Select(r => new { category = r.Category, status = r.Status,
                code = r.Code, title = r.Title, detail = r.Detail, resourceId = r.ResourceId,
                resourceName = r.ResourceName, family = r.Family, nodeId = r.NodeId,
                jump = string.IsNullOrEmpty(r.Family) || string.IsNullOrEmpty(r.ResourceId) ? null :
                    string.IsNullOrEmpty(r.NodeId) ? (object)new { family = r.Family, id = r.ResourceId } :
                    new { family = r.Family, id = r.ResourceId, nodeId = r.NodeId } }).ToArray(),
            counts = items.GroupBy(row => row.Status).ToDictionary(g => g.Key, g => g.Count()) };
    }

    private void CancelScan()
    {
        generation++;
        watcher?.Dispose();
        watcher = null;
        scan?.Cancel();
        scan = null;
    }

    private async Task RefreshAsync()
    {
        CancelScan();
        hasResults = false;
        var version = generation;
        using var operation = new CancellationTokenSource();
        scan = operation;
        rows = [];
        page = 0;
        level.Text = "";
        scope.Text = DefaultScope;
        summary.Text = "正在校验…";
        Render();
        try
        {
            var online=OnlineSession.Read();
            resultSession=online?.Token;
            if(OnlineSession.Enabled && online==null)
                throw new InvalidOperationException("游戏尚未同步关卡，请等待资源树加载完成。");
            if(online!=null) {
                level.Text=$"游戏关卡 [{online.Level}]";
                scope.Text="在线会话。关卡规则以已保存的本地副本为准，当前图由 WPF 检查。请在游戏内确认试玩结果。";
                if(online.FileName==null){
                    var live=await ReadGraphs(operation.Token);
                    if (operation.IsCancellationRequested || scan!=operation)return;
                    if (OnlineSession.Read()?.Token!=online.Token)throw new InvalidOperationException("关卡已切换，请重新校验。");
                    scope.Text="仅检查 WPF 中可读取的节点图。未找到与当前账号和关卡匹配的本机存档。";
                    rows=[new("playtest","unavailable","online.level","本机存档不可用","请在游戏中保存当前关卡后重试。"),..live];
                    Render();hasResults=true;return;
                }
            }
            var file = Path.GetFullPath(online?.FileName ?? OnlineSession.OfflineFile
                ?? throw new InvalidOperationException("当前窗口没有关联关卡"));
            level.Text = Path.GetFileName(file);
            level.ToolTip = file;
            var original = Stamp(file);
            void Invalidate() => Dispatcher.BeginInvoke(() => {
                if (generation != version || !IsVisible) return;
                hasResults = false;
                rows = [];
                scope.Text = DefaultScope;
                level.ToolTip = file;
                summary.Text = "关卡文件已变化，请重新校验。";
                scan?.Cancel();
                Render();
            });
            var dir = Path.GetDirectoryName(file)!;
            if (Directory.Exists(dir))
            {
                // Also catch atomic replaces. Events from previous refreshes carry their own operation token.
                string scripts = Path.Combine(dir, "external_lua_file");
                bool Relevant(string path) => string.Equals(path, file, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, scripts, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(scripts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                watcher = new FileSystemWatcher(dir) { IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                FileSystemEventHandler changed = (_, e) => { if (Relevant(e.FullPath)) Invalidate(); };
                watcher.Changed += changed;
                watcher.Created += changed;
                watcher.Renamed += (_, e) => { if (Relevant(e.FullPath) || Relevant(e.OldFullPath)) Invalidate(); };
                watcher.Deleted += changed;
                watcher.Error += (_, _) => Invalidate();
                watcher.EnableRaisingEvents = true;
            }
            var saved = ReadSave(file, operation.Token);
            var graph = ReadGraphs(operation.Token);
            await Task.WhenAll(saved, graph);
            if (operation.IsCancellationRequested || scan != operation) return;
            if (online!=null && OnlineSession.Read()?.Token!=online.Token)
                throw new InvalidOperationException("当前游戏关卡已切换，请重新校验。");
            if (Stamp(file) != original) { Invalidate(); return; }
            var data = await saved;
            if (data.Report is {} report)
            {
                var filename = Path.GetFileNameWithoutExtension(file);
                level.Text = uint.TryParse(filename, out _) && filename != report.LevelId.ToString()
                    ? $"{report.LevelName}  [存档 {filename} · 内部关卡 {report.LevelId}]"
                    : $"{report.LevelName}  [{report.LevelId}]";
                level.ToolTip = $"{file}\n存档版本 {report.Revision}";
                if (report.Receipt is { Source: "offline-native-session" } receipt)
                {
                    scope.Text = $"本地 TCP 平台已于 {receipt.CheckedAt.ToLocalTime():HH:mm:ss} 返回此版存档的检查结果。节点图风险另由当前 WPF 检查。";
                    level.ToolTip += $"\n本地进程 {receipt.ProcessId} · 请求 {receipt.RequestId:N}";
                }
            }
            rows = data.Rows.Concat(await graph).OrderBy(r => Rank(r.Status))
                .ThenBy(r => r.Category, StringComparer.Ordinal).ToList();
            if (rows.Count == 0) summary.Text = "本次未返回检查结果。";
            Render();
            hasResults = true;
            EditorEvents.Log("validation", "ResultsReady", $"rows={rows.Count}; level={level.Text}");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (scan == operation && !operation.IsCancellationRequested)
            {
                summary.Text = "读取关卡校验结果失败：" + ex.GetBaseException().Message;
                EditorEvents.Log("validation", "RefreshError", ex.ToString());
            }
        }
        finally { if (scan == operation) scan = null; }
    }

    private static (bool Exists, long Length, DateTime Stamp) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (true, file.Length, file.LastWriteTimeUtc) : (false, 0, default);
    }

    private static async Task<List<ValidationRow>> ReadGraphs(CancellationToken token)
    {
        try { return await NativeGraphContentValidation.RunAsync(token); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return [new("risk", "unavailable", "wpf.graph.read", "节点图风险检查未完成", ex.GetBaseException().Message)];
        }
    }

    private static async Task<SaveReport> ReadSave(string file, CancellationToken token)
    {
        try
        {
            var root = Environment.GetEnvironmentVariable("BEYOND_OFFLINE_ROOT") ?? throw new IOException("缺少离线沙箱路径");
            var validator = Environment.GetEnvironmentVariable("BEYOND_OFFLINE_VALIDATOR_DLL") ?? throw new IOException("缺少关卡校验器路径");
            var dotnet = Environment.GetEnvironmentVariable("BEYOND_OFFLINE_DOTNET");
            var start = new ProcessStartInfo(string.IsNullOrWhiteSpace(dotnet) ? Path.Combine(root, "运行环境", "dotnet", "dotnet.exe") : dotnet) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                RedirectStandardOutput = true, StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
            // This dotnet child must not inherit the parent WPF startup hook.
            start.Environment.Remove("DOTNET_STARTUP_HOOKS");
            start.ArgumentList.Add(validator);
            start.ArgumentList.Add(OnlineSession.Enabled ? "--validate-saved-readonly" : "--validate-content");
            start.ArgumentList.Add(file);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException("无法启动关卡校验器");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                await Task.WhenAll(output, errors);
                throw;
            }
            var json = await output;
            var error = await errors;
            if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(error)
                ? $"校验器退出码 {process.ExitCode}" : error.Trim());
            var report = JsonSerializer.Deserialize<Report>(json, Json);
            if (report?.Results == null) throw new InvalidDataException("校验器没有返回关卡检查结果");
            return new(report, report.Results);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            var detail = ex.GetBaseException().Message;
            return new(null, [new("playtest", "unavailable", "gil.playtest.read", "存档试玩校验未完成", detail),
                new("risk", "unavailable", "gil.risk.read", "存档风险检查未完成", detail)]);
        }
    }

    private static int Rank(string status) => status switch {
        "error" => 0, "warning" => 1, "unavailable" => 2, "passed" => 3, _ => 4 };
    private static string StatusText(string status) => status switch {
        "error" => "错误", "warning" => "警告", "unavailable" => "未能核验", "passed" => "通过", "info" => "说明", _ => status };
    private static string CategoryText(string value) => value switch {
        "playtest" => "试玩校验", "risk" => "风险检查", _ => value };

    // Passed is green, warnings keep the editor's yellow, information stays white and
    // anything that could not be verified fades to grey.
    private static string StatusBrush(string status) => status switch {
        "error" => "SolidColorBrush_ThemeCommon_Warning",
        "warning" => "SolidColorBrush_ThemeCommon_Warning_Yellow",
        "passed" => "SolidColorBrush_ThemeCommon_Success",
        "unavailable" => "SolidColorBrush_ThemeCommon_Muted",
        _ => "SolidColorBrush_ThemeCommon_Foreground_0" };

    private static string Reference(ValidationRow row)
    {
        var parts = new List<string> { CategoryText(row.Category), row.Code };
        bool hasName = !string.IsNullOrWhiteSpace(row.ResourceName);
        bool hasId = !string.IsNullOrWhiteSpace(row.ResourceId);
        if (hasName || hasId)
            parts.Add(hasName && hasId ? $"{row.ResourceName}（id={row.ResourceId}）"
                : hasName ? row.ResourceName! : $"id={row.ResourceId}");
        if (!string.IsNullOrWhiteSpace(row.Family)) parts.Add($"资源族 {row.Family}");
        return string.Join("  ·  ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private void Jump(int family, uint id)
    {
        ClosePane();
        if (!NativeGraphContentValidation.TryOpenGraph(family, id, out var error))
            MessageBox.Show(window, error ?? "无法跳转到该节点图。", "内容校验");
    }

    private void Render()
    {
        foreach (var (id, button) in filters)
            button.SetResourceReference(StyleProperty, id == category ? "Style_Button_DialogAccent" : "Style_Button_DialogCommon");
        var visible = category == "" ? rows : rows.Where(r => r.Category == category).ToList();
        if (rows.Count != 0)
            summary.Text = visible.Count == 0 ? "此类别没有检查结果。" :
                string.Join("   ", visible.GroupBy(r => r.Status).Select(group => $"{StatusText(group.Key)} {group.Count()}"));
        // One card per graph and error type: repeated node hits are shown as lines in the
        // same message instead of separate cards.
        var groups = visible.GroupBy(r => (r.Category, r.Status, r.Code, r.Title, r.ResourceId, r.ResourceName, r.Family))
            .Select(group => (Row: group.First(), Details: group.Select(r => r.Detail).Distinct().ToArray()))
            .ToList();
        int pages = Math.Max(1, (groups.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        pageLabel.Text = $"第 {page + 1} / {pages} 页 · 共 {groups.Count} 组 / {visible.Count} 条";
        back.IsEnabled = page > 0;
        forward.IsEnabled = page + 1 < pages;
        resultList.Children.Clear();
        foreach (var item in groups.Skip(page * PageSize).Take(PageSize))
        {
            var row = item.Row;
            var card = new Border { Margin = new Thickness(0, 2, 6, 3), Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(4) };
            card.SetResourceReference(Border.BackgroundProperty, "SolidColorBrush_ThemeCommon_Background_4");
            var content = new StackPanel();
            card.Child = content;
            var header = new DockPanel { LastChildFill = true };
            content.Children.Add(header);
            if (int.TryParse(row.Family, out int family) && uint.TryParse(row.ResourceId, out uint graphId))
            {
                var jump = ActionButton("跳转", () => Jump(family, graphId));
                jump.MinWidth = 64;
                jump.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(jump, Dock.Right);
                header.Children.Add(jump);
            }
            var title = Label(15, "Foreground_0");
            title.Text = $"{StatusText(row.Status)}  ·  {row.Title}";
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            title.SetResourceReference(TextBlock.ForegroundProperty, StatusBrush(row.Status));
            header.Children.Add(title);
            var description = Label(14, "Foreground_2");
            description.Text = string.Join("\n", item.Details.Select(line => "• " + line));
            description.Margin = new Thickness(0, 3, 0, 3);
            content.Children.Add(description);
            var reference = Label(12, "Foreground_3");
            reference.Text = Reference(row);
            content.Children.Add(reference);
            resultList.Children.Add(card);
        }
        scroller.ScrollToTop();
    }
}
