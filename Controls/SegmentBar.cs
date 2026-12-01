using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FluxDM.Engine;

namespace FluxDM.Controls;

public sealed class SegmentBar : Control
{
    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#0E121A"));
    private static readonly IBrush DoneBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush MergeBrush = new SolidColorBrush(Color.Parse("#22C55E"));

    private SegmentSnapshot[] _segments = Array.Empty<SegmentSnapshot>();
    private long _total;
    private double _fallbackFraction;
    private bool _isMerging;

    public void UpdateDownload(SegmentSnapshot[] segments, long total, double fallbackFraction)
    {
        _segments = segments;
        _total = total;
        _fallbackFraction = Math.Clamp(fallbackFraction, 0.0, 1.0);
        _isMerging = false;
        InvalidateVisual();
    }

    public void UpdateMerging(double fraction)
    {
        _fallbackFraction = Math.Clamp(fraction, 0.0, 1.0);
        _isMerging = true;
        InvalidateVisual();
    }

    public void Reset()
    {
        _segments = Array.Empty<SegmentSnapshot>();
        _total = 0;
        _fallbackFraction = 0;
        _isMerging = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        context.FillRectangle(TrackBrush, new Rect(0, 0, w, h));

        if (_isMerging)
        {
            double mw = w * _fallbackFraction;
            if (mw > 0)
                context.FillRectangle(MergeBrush, new Rect(0, 0, mw, h));
            return;
        }

        if (_total > 0 && _segments.Length > 0)
        {
            foreach (var seg in _segments)
            {
                if (seg.Pos <= seg.Start) continue;
                double x1 = (double)seg.Start / _total * w;
                double x2 = (double)seg.Pos / _total * w;
                double sw = Math.Max(1.5, x2 - x1);
                context.FillRectangle(seg.InUse ? ActiveBrush : DoneBrush, new Rect(x1, 0, Math.Min(sw, w - x1), h));
            }
        }
        else if (_fallbackFraction > 0)
        {
            context.FillRectangle(DoneBrush, new Rect(0, 0, w * _fallbackFraction, h));
        }
    }
}
