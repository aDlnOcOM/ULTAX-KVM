using System.Windows;
using System.Windows.Media;

namespace Ultax;

internal static class Paint
{
    public static Color C(string color) => (Color)ColorConverter.ConvertFromString(color);
    public static SolidColorBrush B(string color) => new(C(color));
    public static Pen P(string color, double width = 1) => new(B(color), width);
    public static LinearGradientBrush Gradient(string first, string last, double angle = 90) =>
        new(C(first), C(last), angle);
}

internal sealed class GridPaper : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        var dot = Paint.B("#303641");
        var size = RenderSize;
        dc.PushClip(new RectangleGeometry(new Rect(size), 4, 4));
        for (double x = size.Width / 2 % 20; x < size.Width; x += 20)
            for (double y = 9; y < size.Height; y += 20)
                dc.DrawEllipse(dot, null, new(x, y), .78, .78);
        dc.DrawRectangle(Paint.Gradient("#FF12151A", "#0012151A"), null, new(0, 0, size.Width, 76));
        dc.DrawRectangle(Paint.Gradient("#0012151A", "#E812151A"), null, new(0, size.Height-82, size.Width, 82));
        dc.Pop();
    }
}

internal sealed class Cable : FrameworkElement
{
    internal bool Linked { get; set; }
    internal bool Vertical { get; set; }
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, x = w / 2;
        double scale = Math.Min(Math.Min(w * .4,244)/232,ActualHeight/165);
        double y = ActualHeight/2 - 13.5 * scale;
        var line = Paint.P(Linked ? "#EEC379" : "#68707E", 1.3);
        if (!Linked) line.DashStyle = new DashStyle([3, 3], 0);
        if (Vertical)
        {
            dc.DrawLine(line, new(x,ActualHeight*.25), new(x,ActualHeight*.75));
            return;
        }
        dc.DrawLine(line, new(.2*w, y), new(.8*w, y));
        dc.DrawRoundedRectangle(Paint.B("#1B2027"), Paint.P(Linked ? "#EEC379" : "#464F5D"), new(x-17,y-17,34,34), 5, 5);
        var arrow = Paint.P(Linked ? "#EEC379" : "#B8C0CC", 1.5);
        arrow.StartLineCap = arrow.EndLineCap = PenLineCap.Round;
        foreach (int d in new[] {1,-1})
        {
            double h = y - d * 3;
            dc.DrawLine(arrow, new(x-8,h), new(x+8,h));
            dc.DrawLine(arrow, new(x+8*d,h), new(x+4*d,h-d*4));
        }
    }
}

internal sealed class MonitorArt : FrameworkElement
{
    internal int Number { get; set; }
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var scale = Math.Min(ActualWidth / 232, ActualHeight / 165);
        if (scale <= 0) return;
        dc.PushTransform(new TranslateTransform((ActualWidth-232*scale)/2,(ActualHeight-165*scale)/2));
        dc.PushTransform(new ScaleTransform(scale,scale));
        var ink = Number == 1 ? "#EDC383" : "#76DAB8";
        var blank = Number == 0;
        var frame = Paint.P(blank ? "#818A98" : ink, 1.5);
        if (blank) frame.DashStyle = new DashStyle([4, 3.5], 0);
        dc.DrawGeometry(blank ? Paint.B("#20252C") : Paint.Gradient("#181A1E","#696B6E"),
            Paint.P(blank ? "#535D6B" : "#94938E"), Geometry.Parse("M103,129 H129 L132,151 H100 Z"));
        dc.DrawRoundedRectangle(blank ? Paint.B("#343B46") : Paint.Gradient("#ABACA9","#5C5D5E"), null,
            new(75,150,82,4), 1.6, 1.6);
        dc.DrawRoundedRectangle(Paint.B(blank ? "#161A20" : "#1B1A19"), frame, new(2,5,228,128), 4, 4);
        if (blank)
        {
            var p = Paint.P("#CAD1DC", 2);
            dc.DrawLine(p, new(104,69),new(128,69));
            dc.DrawLine(p, new(116,57),new(116,81));
        }
        else
        {
            dc.PushClip(new RectangleGeometry(new Rect(7,10,218,118), 1.5, 1.5));
            dc.DrawRectangle(Paint.Gradient(Number == 1 ? "#191817" : "#101C20",
                Number == 1 ? "#493524" : "#144639", 34), null, new(7,10,218,118));
            var glow = new RadialGradientBrush(Paint.C(Number == 1 ? "#8DC47C34" : "#736DCBAE"), Colors.Transparent);
            dc.DrawEllipse(glow,null,new(184,85),106,82);
            for (int i=0; i<42; i++)
            {
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    double j = i/41.0;
                    g.BeginFigure(new Point(-4, 80+j*37), false, false);
                    g.BezierTo(new(58, 5+102*j), new(100, 164-56*j), new(169, 51+88*j), true, false);
                    g.BezierTo(new(191, 17+114*j), new(210,33+49*j),new(241,4+76*j),true,false);
                }
                var a = Paint.C(ink);
                a.A = (byte)(55+130*Math.Pow(Math.Cos(i*.114), 2));
                dc.DrawGeometry(null, new(new SolidColorBrush(a),.82), path);
            }
            dc.Pop();
            var digits = new FormattedText("0" + Number, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface((FontFamily)FindResource("Inter"), FontStyles.Normal,
                FontWeights.SemiBold, FontStretches.Normal), 17, Paint.B("#FFF2DB"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(digits,new(20,18));
        }
        dc.Pop();
        dc.Pop();
    }
}
