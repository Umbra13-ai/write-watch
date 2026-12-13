using System.Drawing.Drawing2D;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>A simple bar chart of byte amounts over time, with a value axis and a hover readout.</summary>
internal sealed class BarChart : Control
{
    private long[] _values = Array.Empty<long>();
    private string[] _labels = Array.Empty<string>();
    private long? _limit;
    private string? _limitText;
    private int _hover = -1;
    private readonly ToolTip _tip = new() { InitialDelay = 0, ReshowDelay = 0 };

    // Read at paint time, so the chart follows the current theme.
    private static Color Bar => AppTheme.Colors.Bar;
    private static Color BarHover => AppTheme.Colors.BarHover;
    private static Color Grid => AppTheme.Colors.Grid;
    private static Color Axis => AppTheme.Colors.ChartText;
    private static Color LimitColor => AppTheme.Colors.Limit;

    public BarChart()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI", 8.5f);
    }

    /// <summary>The bars, one label per bar (shown on hover; a few are printed under the axis), and an optional limit line.</summary>
    public void SetData(long[] values, string[] labels, long? limit = null, string? limitText = null)
    {
        _values = values;
        _labels = labels;
        _limit = limit is > 0 ? limit : null;
        _limitText = limitText;
        _hover = -1;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;
        g.Clear(AppTheme.Colors.ChartBack);
        if (_values.Length == 0) { TextRenderer.DrawText(g, "No data yet.", Font, ClientRectangle, Axis); return; }

        long max = Math.Max(_values.Max(), 1);
        if (_limit is long l && l > max && l < max * 4) max = l; // show the limit line when it is in reach
        long top = NiceCeiling(max);
        var plot = PlotArea();

        using var gridPen = new Pen(Grid);
        using var axisBrush = new SolidBrush(Axis);
        for (int i = 0; i <= 4; i++)
        {
            int y = plot.Bottom - (int)(plot.Height * i / 4.0);
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
            string t = Units.FormatBytes(top * i / 4);
            var sz = TextRenderer.MeasureText(t, Font);
            TextRenderer.DrawText(g, t, Font, new Point(plot.Left - sz.Width - 4, y - sz.Height / 2), Axis);
        }

        float w = plot.Width / (float)_values.Length;
        for (int i = 0; i < _values.Length; i++)
        {
            if (_values[i] <= 0) continue;
            float h = Math.Max(1, (float)(plot.Height * (_values[i] / (double)top)));
            var r = new RectangleF(plot.Left + i * w + (w > 4 ? 1 : 0), plot.Bottom - h, Math.Max(1, w - (w > 4 ? 2 : 0)), h);
            using var b = new SolidBrush(i == _hover ? BarHover : Bar);
            g.FillRectangle(b, r);
        }

        if (_limit is long lim && lim <= top)
        {
            int y = plot.Bottom - (int)(plot.Height * (lim / (double)top));
            using var p = new Pen(LimitColor) { DashStyle = DashStyle.Dash };
            g.DrawLine(p, plot.Left, y, plot.Right, y);
            if (_limitText is not null) TextRenderer.DrawText(g, _limitText, Font, new Point(plot.Left + 4, y - 16), LimitColor);
        }

        // A handful of time labels under the axis: first, last and evenly spaced ones between.
        int steps = Math.Min(6, _labels.Length);
        for (int k = 0; k < steps && _labels.Length > 0; k++)
        {
            int i = steps == 1 ? 0 : (int)Math.Round(k * (_labels.Length - 1) / (double)(steps - 1));
            string t = _labels[i];
            var sz = TextRenderer.MeasureText(t, Font);
            int x = (int)(plot.Left + i * w + w / 2 - sz.Width / 2.0);
            x = Math.Clamp(x, plot.Left - 10, plot.Right - sz.Width + 10);
            TextRenderer.DrawText(g, t, Font, new Point(x, plot.Bottom + 4), Axis);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var plot = PlotArea();
        int i = _values.Length == 0 || !plot.Contains(e.Location) ? -1 : (int)((e.X - plot.Left) / (plot.Width / (float)_values.Length));
        if (i >= _values.Length) i = -1;
        if (i == _hover) return;
        _hover = i;
        Invalidate();
        if (i >= 0) _tip.Show($"{_labels.ElementAtOrDefault(i)}: {Units.FormatBytes(_values[i])}", this, e.X + 12, e.Y - 24, 4000);
        else _tip.Hide(this);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _tip.Hide(this);
        Invalidate();
    }

    private Rectangle PlotArea() => new(78, 10, Math.Max(10, ClientSize.Width - 92), Math.Max(10, ClientSize.Height - 34));

    private static long NiceCeiling(long v)
    {
        double exp = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (double m in new[] { 1, 2, 2.5, 5, 10 })
            if (m * exp >= v) return (long)(m * exp);
        return (long)(10 * exp);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
