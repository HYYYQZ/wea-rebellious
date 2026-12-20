using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;

namespace Wea.App;

// A compact, device-independent silhouette matching the device card's
// existing outline. Only the body (never the terminal) gets filled.
internal sealed class BatteryLevelGlyph : FrameworkElement
{
    static readonly Geometry Outline = CreateOutline();
    readonly Pen knownPen, unknownPen, chargingPen;
    bool charging;
    int? level;

    internal BatteryLevelGlyph(Brush known, Brush unknown, Brush charging)
    {
        knownPen = MakePen(known);
        unknownPen = MakePen(unknown);
        chargingPen = MakePen(charging);
        Width = Height = 15;
        VerticalAlignment = VerticalAlignment.Center;
    }

    internal bool IsKnown => level.HasValue;
    internal double FillFraction => (level ?? 0) / 100.0;

    internal void SetLevel(int? percent, bool isCharging, string label)
    {
        int? next = percent is >= 0 and <= 100 ? percent : null;
        if (next != level || isCharging != charging)
        {
            level = next;
            charging = isCharging;
            InvalidateVisual();
        }
        if (!Equals(ToolTip, label))
        {
            ToolTip = label;
            AutomationProperties.SetName(this, label);
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        var pen = !IsKnown ? unknownPen : charging ? chargingPen : knownPen;
        context.PushTransform(new ScaleTransform(RenderSize.Width / 24, RenderSize.Height / 24));
        if (FillFraction > 0)
            context.DrawRectangle(pen.Brush, null, new Rect(4.1, 9.1, 13.8 * FillFraction, 5.8));
        context.DrawGeometry(null, pen, Outline);
        context.Pop();
    }

    static Geometry CreateOutline()
    {
        var geometry = Geometry.Parse("M2,7 H20 V17 H2 Z M22,10 V14");
        geometry.Freeze();
        return geometry;
    }

    static Pen MakePen(Brush brush)
    {
        var pen = new Pen(brush, 1.7) { StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        return pen;
    }
}
