global using ClaudePace.Core;

using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace ClaudePace;

/// <summary>Light/dark colours that follow Windows' "app mode" setting.</summary>
internal static class Theme
{
    public static readonly Color ClaudeOrange = Color.FromRgb(0xD9, 0x77, 0x57);

    public static bool AppsLight => ReadDword("AppsUseLightTheme", 1) != 0;
    public static bool TaskbarLight => ReadDword("SystemUsesLightTheme", 0) != 0;

    static int ReadDword(string name, int fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue(name) is int value ? value : fallback;
        }
        catch { return fallback; }
    }

    public static void Apply(ResourceDictionary resources, bool light)
    {
        resources["CardBg"] = Brush(light ? "#F7F9F9F9" : "#F52B2B2B");
        resources["CardBorder"] = Brush(light ? "#1F000000" : "#2EFFFFFF");
        resources["Primary"] = Brush(light ? "#E6000000" : "#FFFFFFFF");
        resources["Secondary"] = Brush(light ? "#99000000" : "#A6FFFFFF");
        resources["Track"] = Brush(light ? "#17000000" : "#26FFFFFF");
        resources["Marker"] = Brush(light ? "#B3000000" : "#B3FFFFFF");
        resources["Chip"] = Brush(light ? "#0F000000" : "#17FFFFFF");
    }

    public static Color ColorFor(VerdictLevel level) => level switch
    {
        VerdictLevel.Under => Color.FromRgb(0x2E, 0xB0, 0x67),
        VerdictLevel.OnPace => Color.FromRgb(0x3B, 0x82, 0xF6),
        VerdictLevel.Over => Color.FromRgb(0xF7, 0x63, 0x0C),
        _ => Color.FromRgb(0xE5, 0x48, 0x4D),
    };

    public static SolidColorBrush Brush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>A rounded progress bar with an optional "where you should be" marker.</summary>
public sealed class PaceBar : FrameworkElement
{
    double? used;
    double? target;
    Brush fill = Brushes.Gray;

    public double BarHeight { get; set; } = 8;

    public void Update(double? used, double? target, Color color)
    {
        this.used = used;
        this.target = target;
        fill = Theme.Brush(color);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, BarHeight * 2);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = BarHeight;
        var top = (ActualHeight - height) / 2;
        var radius = height / 2;
        dc.DrawRoundedRectangle((Brush)FindResource("Track"), null, new Rect(0, top, width, height), radius, radius);
        if (used is double u && u > 0)
            dc.DrawRoundedRectangle(fill, null, new Rect(0, top, Math.Max(height, width * Math.Min(u, 100) / 100), height), radius, radius);
        if (target is double t)
        {
            const double markerWidth = 2;
            var x = Math.Clamp(width * t / 100 - markerWidth / 2, 0, Math.Max(0, width - markerWidth));
            dc.DrawRoundedRectangle((Brush)FindResource("Marker"), null, new Rect(x, 0, markerWidth, ActualHeight), 1, 1);
        }
    }
}

/// <summary>The Claude-style spark as WPF geometry.</summary>
internal static class SparkGeometry
{
    public static Geometry Build(double radius)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var ray in Spark.Rays(radius))
        {
            var shape = new RectangleGeometry(
                new Rect(ray.Start, -ray.Width / 2, ray.End - ray.Start, ray.Width), ray.Width / 2, ray.Width / 2);
            var transform = new TransformGroup();
            transform.Children.Add(new RotateTransform(ray.Angle * 180 / Math.PI - 90));   // 0 = pointing up
            transform.Children.Add(new TranslateTransform(radius, radius));
            shape.Transform = transform;
            group.Children.Add(shape);
        }
        group.Freeze();
        return group;
    }
}
