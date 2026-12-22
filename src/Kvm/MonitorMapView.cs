using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Ultax;

internal sealed class MonitorMapView : FrameworkElement
{
    private readonly EdgeMap map;
    private readonly EdgeRoutes routes;
    private readonly Edge blocked;
    private readonly List<(Display Display, Rect Bounds)> targets = [];
    private readonly Action<Display> select;

    internal MonitorMapView(EdgeMap map, EdgeRoutes routes, Edge blocked, Action<Display> select)
    {
        this.map = map;
        this.routes = routes;
        this.blocked = blocked;
        this.select = select;
        Height = 174;
        Margin = new(0,14,0,0);
    }

    private Display? Hit(Point location) => targets.FirstOrDefault(t => t.Bounds.Contains(location)).Display;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = Hit(e.GetPosition(this)) == null ? Cursors.Arrow : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (Hit(e.GetPosition(this)) is { } screen) select(screen);
    }

    private void Caption(DrawingContext dc, Rect box, string text, double size, double dy, string color)
    {
        var face = new Typeface((FontFamily)FindResource("Inter"), FontStyles.Normal,
            FontWeights.SemiBold, FontStretches.Normal);
        var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            face, size, Paint.B(color), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (box.Width < label.Width + 12 || box.Height < label.Height + Math.Abs(dy) * 2 + 6) return;
        dc.DrawText(label, new(box.Left + (box.Width - label.Width) / 2, box.Top + (box.Height - label.Height) / 2 + dy));
    }

    protected override void OnRender(DrawingContext dc)
    {
        targets.Clear();
        if (ActualWidth < 40 || ActualHeight < 40 || !map.Valid) return;
        dc.DrawRoundedRectangle(Paint.B("#101317"), Paint.P("#343942", 1), new Rect(RenderSize), 4, 4);
        var dot = Paint.B("#292E36");
        for (int x = 12; x < ActualWidth - 4; x += 18)
            for (int y = 12; y < ActualHeight - 4; y += 18)
                dc.DrawEllipse(dot, null, new(x, y), 0.9, 0.9);
        int left = map.Screens.Min(s => s.X), top = map.Screens.Min(s => s.Y);
        int width = map.Screens.Max(s => s.X + s.Width) - left;
        int height = map.Screens.Max(s => s.Y + s.Height) - top;
        double scale = Math.Min((ActualWidth - 32) / width, (ActualHeight - 26) / height);
        foreach (var screen in map.Screens)
        {
            double x = (ActualWidth - width * scale) / 2 + (screen.X - left) * scale;
            double y = (ActualHeight - height * scale) / 2 + (screen.Y - top) * scale;
            double w = screen.Width * scale, h = screen.Height * scale;
            double gap = Math.Min(3, Math.Min(w, h) * .1);
            var rect = new Rect(x + gap, y + gap, w - 2 * gap, h - 2 * gap);
            targets.Add((screen, rect));
            bool selected = map.Selected == screen;
            bool paired = !selected && routes.Second?.Monitor == screen;
            var background = selected ? Paint.Gradient("#372E21", "#211E1C", 50) :
                paired ? Paint.Gradient("#193C35", "#162522", 50) :
                Paint.Gradient("#252C35", "#191D24", 50);
            dc.DrawRoundedRectangle(background, Paint.P(selected ? "#EABC77" : paired ? "#72DCB6" : "#707987", 1.4), rect, 3, 3);
            string name = screen.Name.Replace(@"\\.\", "");
            bool detail = rect.Height >= 64 && rect.Width >= 110;
            Caption(dc, rect, name, rect.Width > 104 ? 15 : 12, detail ? -10 : 0, selected ? "#FFDCA4" : "#E8ECF1");
            if (detail) Caption(dc, rect, $"{screen.Width} × {screen.Height}", 12, 12, "#B8C1CE");
            if (selected && blocked != Edge.Off)
            {
                var warning = Paint.P("#F28B82", 4);
                switch (blocked)
                {
                    case Edge.Left: dc.DrawLine(warning, rect.TopLeft, rect.BottomLeft); break;
                    case Edge.Top: dc.DrawLine(warning, rect.TopLeft, rect.TopRight); break;
                    case Edge.Right: dc.DrawLine(warning, rect.TopRight, rect.BottomRight); break;
                    case Edge.Bottom: dc.DrawLine(warning, rect.BottomLeft, rect.BottomRight); break;
                }
            }
            DrawTrack(routes.First);
            DrawTrack(routes.Second);

            void DrawTrack(EdgeTrack? track)
            {
                if (track?.Monitor != screen) return;
                var pen = Paint.P("#72DCB6", 4);
                foreach (var range in track.Ranges)
                {
                    bool vertical = track.Side is Edge.Left or Edge.Right;
                    double start = range.First * scale, end = (range.Last + 1) * scale;
                    double line = track.Side switch
                    {
                        Edge.Left => rect.Left, Edge.Right => rect.Right, Edge.Top => rect.Top, _ => rect.Bottom
                    };
                    if (vertical) dc.DrawLine(pen, new(line, y + start), new(line, y + end));
                    else dc.DrawLine(pen, new(x + start, line), new(x + end, line));
                }
            }
        }
    }
}
