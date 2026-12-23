using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private bool ignoredDrag;

    private Border FileTargetLabel(DeskPanel to)
    {
        var body = new StackPanel();
        var title = Text("Отпустите файл", "Title");
        title.TextAlignment = TextAlignment.Center;
        title.Foreground = Paint.B("#72DCB6");
        body.Children.Add(title);
        var where = Text($"На ПК {(to.Remote ? "B" : "A")}  ·  {PanelCaption(to)}");
        where.MaxWidth = 230;
        where.TextWrapping = TextWrapping.NoWrap;
        where.TextTrimming = TextTrimming.CharacterEllipsis;
        where.TextAlignment = TextAlignment.Center;
        body.Children.Add(where);
        return new Border { IsHitTestVisible = false, Background = Paint.B("#162B29"), BorderBrush = Paint.B("#72DCB6"),
            BorderThickness = new(2), Padding = new(6),
            Child = new Viewbox { Child = body, StretchDirection = StretchDirection.DownOnly } };
    }

    internal static WindowRecovery.Bounds TargetBounds(EdgeTrack track, EdgeRange range, int? along, double scale)
    {
        var screen = track.Monitor;
        bool vertical = track.Side is Edge.Left or Edge.Right;
        int thickness = Math.Min(vertical ? screen.Width : screen.Height,
            (int)Math.Round((along == null ? 34 : vertical ? 182 : 86) * scale));
        int length = along == null ? range.Count : Math.Min(range.Count, (int)Math.Round((vertical ? 86 : 182) * scale));
        int start = along == null ? range.First : Math.Clamp(along.Value - length / 2, range.First, range.Last - length + 1);
        int x = screen.X, y = screen.Y, right = x + screen.Width, bottom = y + screen.Height;
        return track.Side switch
        {
            Edge.Left => new(x, y + start, x + thickness, y + start + length),
            Edge.Right => new(right - thickness, y + start, right, y + start + length),
            Edge.Top => new(x + start, y, x + start + length, y + thickness),
            _ => new(x + start, bottom - thickness, x + start + length, bottom)
        };
    }

    private void OpenFileTarget(Link session, EdgeTrack track, int part)
    {
        CloseDropZone();
        var state = session.Desk;
        if (state.Plan is not { Map: { } map, Enabled: true } plan || Selected == null) return;
        var joins = map.Analyze(plan.Rule(state.Revision)).Joins;
        if (track.RouteId <= 0 || track.RouteId > joins.Length) return;
        var join = joins[track.RouteId - 1];
        var from = map.Panels[controller ? join.A : join.B];
        var to = map.Panels[controller ? join.B : join.A];
        double factor = from.Screen.Scale > 0 ? from.Screen.Scale / 100.0 : 1;
        var range = track.Ranges[part];
        var sourceId = selectedId;
        var device = Selected.DeviceId;
        var permission = session.Access;
        var transparent = Paint.B("#01000000");
        var surface = new Border { Background = transparent, AllowDrop = true };
        var target = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false,
            ShowInTaskbar = false, AllowsTransparency = true, Width = 12, Height = 12, Topmost = true,
            Background = transparent, AllowDrop = true, Content = surface
        };
        dropZone = target;
        dropTrack = track;
        dropPart = part;
        hoveredUntil = 0;
        bool Current() => link == session && target == dropZone && selectedId == sourceId &&
            Selected?.DeviceId == device && session.Access == permission && permission.Send && session.Edges.Ready &&
            session.Desk.Revision == state.Revision && session.Edges.Routes.ById(track.RouteId) == track &&
            !session.VideoBlocksInput && fileQueue.Count < 8 && !FileCard.Dragging;
        bool Accept(DragEventArgs e) => Current() && (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
            e.Data.GetDataPresent(DataFormats.FileDrop, false);
        ScreenPoint Location(DragEventArgs e)
        {
            var pixel = target.PointToScreen(e.GetPosition(target));
            return track.Point((int)Math.Round(pixel.X), (int)Math.Round(pixel.Y));
        }
        void Hover(object sender, DragEventArgs e)
        {
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            try
            {
                if (!Accept(e))
                {
                    ignoredDrag = true;
                    if (target == dropZone) CloseDropZone();
                    return;
                }
                var p = Location(e);
                if (!p.Valid || !range.Contains(p.Along(track.Side))) return;
                if (surface.Child == null)
                {
                    var bounds = TargetBounds(track, range, p.Along(track.Side), factor);
                    if (!ControlWindow.FitZone(target, bounds)) return;
                    surface.Child = FileTargetLabel(to);
                }
                hoveredUntil = Environment.TickCount64 + 350;
                e.Effects = DragDropEffects.Copy;
            }
            catch (Exception ex) when (TransferError(ex)) { CloseDropZone(); }
        }
        target.DragEnter += Hover;
        target.DragOver += Hover;
        target.DragLeave += (_,_) => { if (dropZone == target) CloseDropZone(); };
        target.Drop += (_,e) =>
        {
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            try
            {
                if (!Accept(e) || !track.IsCurrent()) return;
                if (e.Data.GetData(DataFormats.FileDrop, false) is not string[] { Length: > 0 and <= 32 } paths)
                {
                    Dispatcher.InvokeAsync(() => FileError(ParcelError.Invalid));
                    return;
                }
                var p = Location(e);
                if (!p.Valid || track.Offset(p.Along(track.Side)) is not int offset) return;
                var sources = paths.Select(FileSource.Inspect).ToArray();
                var request = new DropRequest(sourceId, device, map, track.RouteId, offset, sources,
                    session, permission, state.Revision);
                // End Explorer's gesture locally before opening a file channel.
                e.Effects = DragDropEffects.Copy;
                Dispatcher.InvokeAsync(() => EnqueueFile(request));
            }
            catch (Exception ex) when (TransferError(ex))
            { Dispatcher.InvokeAsync(() => FileError(ParcelError.Invalid)); }
            finally
            {
                track.Gate.Reset();
                if (dropZone == target) CloseDropZone();
            }
        };
        target.Show();
        if (!ControlWindow.FitZone(target, TargetBounds(track, range, null, factor))) CloseDropZone();
    }
}
