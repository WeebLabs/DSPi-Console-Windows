using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace DSPiConsole.Controls;

/// <summary>The link symbol of the icon font with a line through it, for a channel
/// that is not linked. The font has no such symbol, so this one is drawn to match it:
/// the same chain, 16 units wide, open where the line crosses.</summary>
internal static class BrokenLinkIcon
{
    public static Path Create(double size, Brush brush) => new()
    {
        Width = size, Height = size,
        Data = Lines(size / 16),
        Stroke = brush, StrokeThickness = size / 16,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
    };

    private static PathGeometry Lines(double s)
    {
        Point At(double x, double y) => new(x * s, y * s);
        PathFigure Figure(Point start, params PathSegment[] segments)
        {
            var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
            foreach (var segment in segments) figure.Segments.Add(segment);
            return figure;
        }
        LineSegment To(double x, double y) => new() { Point = At(x, y) };
        ArcSegment Half(double x, double y) => new()
        {
            Point = At(x, y), Size = new Size(4 * s, 4 * s), SweepDirection = SweepDirection.Counterclockwise,
        };

        var lines = new PathGeometry();
        lines.Figures.Add(Figure(At(4.5, 4), Half(4.5, 12), To(6.5, 12)));     // left half
        lines.Figures.Add(Figure(At(11.5, 12), Half(11.5, 4), To(9.5, 4)));    // right half
        lines.Figures.Add(Figure(At(4.5, 8), To(6, 8)));                       // what joins them, cut
        lines.Figures.Add(Figure(At(10, 8), To(11.5, 8)));
        lines.Figures.Add(Figure(At(4.5, 1.5), To(11.5, 14.5)));               // the line through it
        return lines;
    }
}
