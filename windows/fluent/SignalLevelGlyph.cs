using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;

namespace Wea.App;

internal sealed class SignalLevelGlyph : FrameworkElement
{
    // Wi-Fi fills from the dot nearest the source outward. Grounded inactive
    // segments remain faint so the current level is readable at a glance.
    static readonly Geometry[] WifiArcs =
    {
        Arc("M8.3,13.9 Q12,10.8 15.7,13.9"),
        Arc("M5.1,11.1 Q12,5.6 18.9,11.1"),
        Arc("M2,8.2 Q12,0.5 22,8.2")
    };
    readonly Brush active, inactive;
    readonly Pen activePen, inactivePen;
    int? bars;

    internal SignalLevelGlyph(bool wifi, double size, Brush active, Brush inactive)
    {
        IsWifi = wifi;
        this.active = active;
        this.inactive = inactive;
        activePen = MakePen(active);
        inactivePen = MakePen(inactive);
        Width = Height = size;
        VerticalAlignment = VerticalAlignment.Center;
    }

    internal bool IsWifi { get; }
    internal int? Level => bars;

    internal void SetLevel(int? value, string label = null)
    {
        int? next = value is >= 0 and <= 4 ? value : null;
        if (bars != next) { bars = next; InvalidateVisual(); }
        if (label != null && !Equals(ToolTip, label))
        {
            ToolTip = label;
            AutomationProperties.SetName(this, label);
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        context.PushTransform(new ScaleTransform(RenderSize.Width / 24, RenderSize.Height / 24));
        for (int i = 0; i < 4; i++)
        {
            bool filled = i < (bars ?? 0);
            if (!filled) context.PushOpacity(bars.HasValue ? .32 : .48);
            var brush = filled ? active : inactive;
            if (!IsWifi)
            {
                double height = 4 + i * 4;
                context.DrawRoundedRectangle(brush, null, new Rect(2 + i * 5.25, 21 - height, 2.8, height), .9, .9);
            }
            else if (i == 0) context.DrawEllipse(brush, null, new Point(12, 17.4), 1.28, 1.28);
            else context.DrawGeometry(null, filled ? activePen : inactivePen, WifiArcs[i - 1]);
            if (!filled) context.Pop();
        }
        context.Pop();
    }

    static Pen MakePen(Brush brush) => new(brush, 1.85) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    static Geometry Arc(string outline)
    {
        var geometry = Geometry.Parse(outline);
        geometry.Freeze();
        return geometry;
    }
}
