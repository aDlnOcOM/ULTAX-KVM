using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace Ultax;

internal sealed class DeskBoard : FrameworkElement
{
    private readonly bool editable;
    private readonly Crossing rule;
    private readonly FontFamily font;
    private readonly Func<DeskPanel, string> caption;
    private DeskLayout? origin, undo;
    private Point pressed;
    private double zoom = 1, left, top;
    internal DeskLayout Model { get; private set; }
    internal int Selected { get; private set; }
    internal DeskPanel FocusPanel => Model.Panels[Selected];
    internal bool CanUndo => undo != null;
    internal bool Active { get; set; }
    internal bool Applied { get; set; }
    internal event Action? Changed;
    internal event Action? Placed;

    internal DeskBoard(DeskLayout model, Crossing rule, bool editable, FontFamily font, int selected = 0,
        Func<DeskPanel, string>? caption = null)
    {
        Model = model;
        this.rule = rule;
        this.font = font;
        this.caption = caption ?? (p => p.Label);
        this.editable = editable;
        Selected = selected;
        Height = 226;
        Margin = new(0, 16, 0, 10);
        ClipToBounds = Focusable = true;
        Cursor = editable ? Cursors.SizeAll : Cursors.Hand;
        Updated();
    }

    internal void RefreshLabels() => Updated();

    private void Updated()
    {
        var s = FocusPanel.Screen;
        AutomationProperties.SetName(this, $"Карта экранов. Выбран {caption(FocusPanel)}, {s.Width} на {s.Height}. " +
            (editable ? "Пробел выбирает экран. Стрелки перемещают его." : "Пробел выбирает экран."));
        Changed?.Invoke();
        InvalidateVisual();
    }

    internal void Next()
    {
        Selected = (Selected + 1) % Model.Panels.Length;
        Updated();
        Focus();
    }

    internal void Edit(DeskLayout next)
    {
        if (!editable || next.Panels.SequenceEqual(Model.Panels)) return;
        undo = Model;
        Model = next;
        Updated();
    }

    internal void Undo()
    {
        if (undo == null) return;
        bool revert = Applied;
        Model = undo;
        undo = null;
        Updated();
        if (revert) FinishPlacement();
    }

    private Rect Box(DeskRect r) => new(left + r.X * zoom, top + r.Y * zoom, r.W * zoom, r.H * zoom);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        pressed = e.GetPosition(this);
        bool physical = Model.Physical;
        for (int i = Model.Panels.Length - 1; i >= 0; i--)
        {
            if (!Box(Model.Panels[i].Rect(physical)).Contains(pressed)) continue;
            Selected = i;
            if (editable && CaptureMouse()) origin = Model;
            Focus();
            Updated();
            e.Handled = true;
            break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (origin == null || !IsMouseCaptured) return;
        Vector delta = e.GetPosition(this) - pressed;
        if (origin == Model && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var p = origin.Panels[Selected];
        int snap = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? 0 : (int)Math.Ceiling(10 / zoom);
        Model = origin.Move(Selected, p.X + (int)Math.Round(delta.X / zoom), p.Y + (int)Math.Round(delta.Y / zoom), snap);
        Updated();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (origin == null) return;
        bool moved = !Model.Panels.SequenceEqual(origin.Panels);
        if (moved) undo = origin;
        origin = null;
        ReleaseMouseCapture();
        Updated();
        if (moved) FinishPlacement();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (origin != null) { Model = origin; origin = null; Updated(); }
    }

    internal void FinishPlacement()
    {
        if (origin == null) Placed?.Invoke();
    }

    private bool movedWithKeys;
    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (!movedWithKeys || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        movedWithKeys = false;
        FinishPlacement();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (origin != null)
        {
            if (e.Key == Key.Escape) ReleaseMouseCapture();
        }
        else if (e.Key == Key.Space) Next();
        else if (editable && e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) Undo();
        else if (editable && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            bool fine = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            int step = fine ? 1 : (int)Math.Ceiling((Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 32 : 6) / zoom);
            int x = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            int y = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            Edit(Model.Move(Selected, FocusPanel.X + x, FocusPanel.Y + y, fine ? 0 : (int)(4 / zoom)));
            movedWithKeys = true;
        }
        else return;
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        movedWithKeys = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 10) return;
        var frame = new Rect(1, 1, ActualWidth - 2, ActualHeight - 2);
        dc.DrawRoundedRectangle(Paint.B("#101319"), Paint.P(IsKeyboardFocused ? "#F2C681" : "#363D49"), frame, 4, 4);
        var dot = Paint.B("#343B46");
        for (double x = 12; x < ActualWidth - 6; x += 18)
            for (double y = 14; y < ActualHeight - 6; y += 18) dc.DrawEllipse(dot, null, new(x,y), .8, .8);
        bool physical = Model.Physical;
        var rects = Model.Panels.Select(p => p.Rect(physical)).ToArray();
        if (origin == null)
        {
            int x = rects.Min(r => r.X), y = rects.Min(r => r.Y);
            int w = rects.Max(r => r.Right) - x, h = rects.Max(r => r.Bottom) - y;
            zoom = Math.Min(Math.Max(1, ActualWidth - 70) / w, (ActualHeight - 58) / h);
            left = (ActualWidth - w * zoom) / 2 - x * zoom;
            top = (ActualHeight - h * zoom) / 2 - y * zoom;
        }
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (int i in Enumerable.Range(0, rects.Length).OrderBy(index => index == Selected))
        {
            var p = Model.Panels[i];
            var s = p.Screen;
            bool selected = i == Selected;
            var box = Box(rects[i]);
            string accent = p.Remote ? "#9CC5FF" : "#F2C681";
            bool collision = rects.Where((_, j) => i != j).Any(rects[i].Overlaps);
            string outline = collision ? "#FF9C95" : selected ? accent : p.Remote ? "#6686AF" : "#9B8059";
            dc.DrawRoundedRectangle(Paint.B(collision ? "#42282C" : p.Remote ? "#1C3049" : "#352C22"),
                Paint.P(outline, selected ? 2 : 1), box, 3, 3);
            void Caption(string text, int height, double offset, string ink, bool bold)
            {
                var face = new Typeface(font, FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
                var label = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    face, height, Paint.B(ink), dpi);
                if (label.Width + 8 <= box.Width && label.Height + 2 * Math.Abs(offset) <= box.Height)
                    dc.DrawText(label, new(box.X + (box.Width - label.Width) / 2, box.Y + (box.Height - label.Height) / 2 + offset));
            }
            bool detail = box.Width >= 88 && box.Height >= 74;
            string name = caption(p);
            if (name != p.Label && detail)
            {
                var face = new Typeface(font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                var label = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    face, box.Width >= 146 ? 16 : 13, Paint.B(accent), dpi)
                {
                    MaxTextWidth = box.Width - 12, MaxLineCount = 1, TextAlignment = TextAlignment.Center,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(label, new(box.X + 6, box.Y + (box.Height - label.Height) / 2 - 11));
            }
            else Caption(p.Label, detail ? 23 : box.Width > 44 ? 17 : 12, detail ? -11 : 0, accent, true);
            if (detail) Caption($"{s.Width} × {s.Height}", box.Width >= 112 ? 13 : 12, 14, "#E3E8F0", false);
            if (selected && box.Width > 44 && box.Height > 30)
                dc.DrawRoundedRectangle(Paint.B(accent), null, new(box.X + (box.Width - 22) / 2, box.Bottom - 8, 22, 3), 1, 1);
        }
        foreach (var join in Model.Analyze(rule).Joins)
        {
            var a = Box(rects[join.A]);
            double x = join.Side == Edge.Left ? a.Left : a.Right;
            double y = join.Side == Edge.Top ? a.Top : a.Bottom;
            Point At(double t) => join.Vertical ? new(x, top + t * zoom) : new(left + t * zoom, y);
            dc.DrawLine(Paint.P("#101319", 8), At(join.Start), At(join.End));
            dc.DrawLine(Paint.P(Active ? "#70EDB4" : "#E4E8EF", 4), At(join.Start), At(join.End));
        }
    }
}
