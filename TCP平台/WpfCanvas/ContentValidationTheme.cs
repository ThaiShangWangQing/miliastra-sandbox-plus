using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;

internal static class ContentValidationTheme
{
    // The editor uses native StaticResources inside its templates. A new visual added to the
    // instantiated body does not always see the dictionaries that defined these templates.
    internal static ResourceDictionary For(Window window, FrameworkElement content)
    {
        var scopes = new List<FrameworkElement> { content, window };
        var header = GraphPicture.Children<Menu>(window).FirstOrDefault();
        if (header != null) scopes.Insert(0, header);
        object? Find(string key) => scopes.Select(s => s.TryFindResource(key)).FirstOrDefault(v => v != null);
        var resources = new ResourceDictionary();
        Brush BrushFor(string key, string fallback)
        {
            if (Find(key) is SolidColorBrush { Color.A: > 0, Opacity: > 0 } native &&
                (!key.EndsWith("Background_2", StringComparison.Ordinal) || native.Color.A == 255 && native.Opacity == 1))
                return native.CloneCurrentValue();
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(fallback)!;
            brush.Freeze();
            return brush;
        }
        foreach (var (role, color) in new[] {
            ("Background_2", "#26262c"), ("Background_4", "#3e3e44"), ("Foreground_0", "#ffffff"),
            ("Foreground_2", "#e6e6e6"), ("Foreground_3", "#d7d7d7"), ("Warning", "#ff6666"), ("Warning_Yellow", "#ffcc66"),
            ("Success", "#68c878"), ("Muted", "#9a9a9a") })
        {
            string key = "SolidColorBrush_ThemeCommon_" + role;
            resources[key] = BrushFor(key, color);
        }
        resources["BeyondDefaultFontFamily"] = Find("BeyondDefaultFontFamily") as FontFamily
            ?? new FontFamily(new Uri("pack://application:,,,/BeyondEditor;component/"), "./Resource/Font/#梦源黑体 SC W17, Microsoft YaHei UI");
        var nativeScroll = GraphPicture.Children<ScrollBar>(content).FirstOrDefault(bar =>
            bar.Orientation == Orientation.Vertical && bar.IsVisible
            && bar.Template?.TargetType?.IsAssignableFrom(typeof(ScrollBar)) == true);
        if (nativeScroll != null)
        {
            var scrollStyle = new Style(typeof(ScrollBar));
            scrollStyle.Setters.Add(new Setter(Control.TemplateProperty, nativeScroll.Template));
            scrollStyle.Setters.Add(new Setter(Control.BackgroundProperty, nativeScroll.Background));
            scrollStyle.Setters.Add(new Setter(Control.ForegroundProperty, nativeScroll.Foreground));
            resources[typeof(ScrollBar)] = scrollStyle;
        }
        // Port the editor's dialog button template and palette if the host's styles are
        // scoped to a different BAML tree. The local template displays Content directly.
        var template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
              <Border CornerRadius="17" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                      BorderThickness="{TemplateBinding BorderThickness}" SnapsToDevicePixels="True">
                <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" Margin="{TemplateBinding Padding}"
                                  RecognizesAccessKey="True"/>
              </Border>
            </ControlTemplate>
            """);
        Style ButtonStyle(bool accent)
        {
            string nativeKey = accent ? "Style_Button_DialogAccent" : "Style_Button_DialogCommon";
            if (Find(nativeKey) is Style nativeStyle) return nativeStyle;
            var style = new Style(typeof(Button));
            void Set(DependencyProperty property, object value) => style.Setters.Add(new Setter(property, value));
            Brush ButtonBrush(string role, string color) => BrushFor("SolidColorBrush_Button_DialogCommon_" + role, color);
            var edge = ButtonBrush("BorderBrush", "#33f3f3f3");
            Set(Control.TemplateProperty, template);
            Set(FrameworkElement.HeightProperty, 36d);
            Set(Control.FontFamilyProperty, resources["BeyondDefaultFontFamily"]);
            Set(Control.FontSizeProperty, 14d);
            Set(Control.PaddingProperty, new Thickness(10, 2, 10, 2));
            Set(Control.BorderThicknessProperty, new Thickness(accent ? 0 : 2));
            Set(Control.BorderBrushProperty, edge);
            Set(Control.ForegroundProperty, accent ? ButtonBrush("Foreground_Accent", "#cc131316") : ButtonBrush("Foreground", "#ccf3f3f3"));
            Set(Control.BackgroundProperty, accent ? ButtonBrush("Background_Accent", "#ffcc66") : ButtonBrush("Background", "#1af3f3f3"));
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, accent ? ButtonBrush("Background_Accent_Hover", "#ffdd66") : edge));
            style.Triggers.Add(hover);
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5d));
            style.Triggers.Add(disabled);
            return style;
        }
        resources["Style_Button_DialogCommon"] = ButtonStyle(false);
        resources["Style_Button_DialogAccent"] = ButtonStyle(true);
        return resources;
    }
}
