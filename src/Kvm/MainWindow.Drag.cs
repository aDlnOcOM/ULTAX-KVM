using System.Buffers.Binary;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ultax;

internal static class DragPacket
{
    internal static DataObject FileList(string[] files)
    {
        var list = new StringCollection();
        list.AddRange(files);
        var data = new DataObject();
        data.SetFileDropList(list);
        return data;
    }

    internal static byte[] Pack(Crossing entry, byte[] files)
    {
        if (!entry.Valid || entry.RouteId is < 0 or > 1024 || files.Length > Link.BinaryLimit - 4) throw new InvalidDataException();
        byte[] body = new byte[files.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(body, (entry.RouteId << 20) | ((int)entry.Side << 16) | entry.Offset);
        files.CopyTo(body, 4);
        return body;
    }

    internal static (Edge Side, int Offset) Landing(byte[] packet)
    {
        if (packet.Length < 8) throw new InvalidDataException();
        int point = BinaryPrimitives.ReadInt32LittleEndian(packet);
        var side = (Edge)((point >> 16) & 15);
        if ((point >>> 20) > 1024) throw new InvalidDataException();
        if (side is < Edge.Left or > Edge.Bottom) throw new InvalidDataException();
        return (side, point & 65535);
    }

    internal static int Route(byte[] packet) => BinaryPrimitives.ReadInt32LittleEndian(packet) >>> 20;

    internal static byte[] Files(byte[] packet)
    {
        Landing(packet);
        return packet[4..];
    }

    // Restrict the OLE target to the negotiated portion of the edge.
    internal static WindowRecovery.Bounds Area(EdgeTrack track, EdgeRange part)
    {
        var d = track.Monitor;
        int x = d.X, y = d.Y, r = x + d.Width, b = y + d.Height;
        int depth = track.Depth == 1 ? 12 : track.Depth;
        return track.Side switch
        {
            Edge.Left => new(x, y + part.First, x + depth, y + part.Last + 1),
            Edge.Right => new(r - depth, y + part.First, r, y + part.Last + 1),
            Edge.Top => new(x + part.First, y, x + part.Last + 1, y + depth),
            _ => new(x + part.First, b - depth, x + part.Last + 1, b)
        };
    }

    internal static DragAction Action(bool valid, bool escape, bool remote, bool held, bool? finish) =>
        !valid || escape || finish == false ? DragAction.Cancel :
        (remote ? finish == true : !held) ? DragAction.Drop : DragAction.Continue;
}

public partial class MainWindow
{
    private sealed class OutboundDrag(Link session, Crossing edge, int grant, EdgeTrack track)
    {
        internal readonly Link Session = session;
        internal readonly Crossing Edge = edge;
        internal readonly int Grant = grant;
        internal readonly PointerRelay Pointer = new(track.Monitor);
        internal readonly long Started = Environment.TickCount64;
        internal int Transfer;
        internal bool Ready, Dropped;
    }

    private OutboundDrag? sendingDrag;
    private Window? dropZone;
    private EdgeTrack? dropTrack;
    private int dropPart;
    private int receivingDrag;
    private bool? dragDecision;
    private static bool LeftHeld => PointerRelay.GetAsyncKeyState(1) < 0;

    private void ConnectDrag(Link session)
    {
        session.DragPrepared += id => Dispatcher.InvokeAsync(() =>
        {
            if (sendingDrag is not { } drag || drag.Session != session || drag.Transfer != id || drag.Ready) return;
            if (session.Current.Id != drag.Grant || !LeftHeld || session.Controller && !drag.Pointer.Begin())
            {
                FinishDrag(drag);
                return;
            }
            drag.Ready = true;
        });
        session.DragFinished += (id, drop) => Dispatcher.InvokeAsync(() =>
        {
            if (session == link && receivingDrag == id) dragDecision = drop;
        });
        session.DragAcknowledged += (id, accepted) => Dispatcher.InvokeAsync(() =>
        {
            if (sendingDrag is not { } drag || drag.Session != session || drag.Transfer != id) return;
            bool resume = accepted && drag.Dropped && session.Controller && session == link &&
                session.Current.Id == drag.Grant && DesktopEdge.Free;
            FinishDrag(drag, resume);
            if (resume) _ = StartControl(drag.Edge, drag.Grant);
        });
        session.Declined += id => Dispatcher.InvokeAsync(() =>
        {
            if (sendingDrag is { } drag && drag.Session == session && drag.Grant == id) FinishDrag(drag);
        });
    }

    private void CloseDropZone()
    {
        var panel = dropZone;
        dropZone = null;
        hoveredUntil = 0;
        dropTrack = null;
        // A drop or drag-leave can run inside the OLE window procedure.
        // Unregister the drop target after returning control to Windows.
        if (panel != null)
        {
            panel.Hide();
            Dispatcher.InvokeAsync(panel.Close);
        }
    }

    private void CancelDrag()
    {
        dragDecision = false;
        if (sendingDrag is { } drag) FinishDrag(drag);
        else CloseDropZone();
    }

    private void FinishDrag(OutboundDrag drag, bool resume = false)
    {
        if (sendingDrag != drag) return;
        sendingDrag = null;
        if (drag.Transfer > 0 && !drag.Dropped && drag.Session.Current.Id == drag.Grant)
            drag.Session.AbortDrag(drag.Transfer);
        if (drag.Session.Controller && !resume) drag.Session.Return();
        drag.Pointer.Restore();
        CloseDropZone();
        gate.Reset();
        otherGate.Reset();
    }

    private bool WatchDrag(Link session, EdgeState state)
    {
        if (receivingDrag != 0 || FileCard.Dragging) return true;
        if (ignoredDrag)
        {
            if (LeftHeld) return true;
            ignoredDrag = false;
        }
        if (session.SupportsFiles && dropZone != null && hoveredUntil != 0 &&
            (LeftHeld || Environment.TickCount64 < hoveredUntil)) return true;
        if (sendingDrag is { } drag)
        {
            if (session != drag.Session || Environment.TickCount64 - drag.Started > 60000 ||
                DesktopInput.UltaxDesktopReady() == 0 || !session.Controller && !session.Active)
            {
                FinishDrag(drag);
                return true;
            }
            if (!drag.Dropped && session.Controller && drag.Ready && drag.Pointer.Ready)
            {
                var (dx,dy) = drag.Pointer.Read();
                if (!drag.Pointer.Ready) { FinishDrag(drag); return true; }
                if (dx != 0 || dy != 0) session.Send(Op.PixelMove, Math.Clamp((int)Math.Round(dx * speed),-8192,8192),
                    Math.Clamp((int)Math.Round(dy * speed),-8192,8192));
            }
            return true;
        }
        if (!session.SupportsV8 || !session.Access.Send || !state.Ready || !LeftHeld ||
            controller && (session.Active || BlockedByApp()) ||
            !controller && !session.SupportsFiles && session.Current.Route == null)
        {
            if (dropZone != null) CloseDropZone();
            return false;
        }
        var cursor = DesktopEdge.CursorState();
        foreach (var track in state.Routes.Mapped ?? new[] { state.Routes.First, state.Routes.Second })
        {
            if (track == null) continue;
            var point = cursor is { } c && (session.SupportsFiles || c.Flags == 1) ? track.Point(c.X, c.Y) : default;
            if (!point.Valid || point.Distance(track.Side) > 128) continue;
            int part = track.Segment(point.Along(track.Side));
            if (part < 0) continue;
            if (dropTrack != track || dropPart != part)
            {
                if (session.SupportsFiles) OpenFileTarget(session, track, part);
                else OpenDropZone(session, track, part);
            }
            if (session.SupportsFiles) track.Gate.Reset();
            return true;
        }
        CloseDropZone();
        return false;
    }

    private void OpenDropZone(Link session, EdgeTrack track, int part)
    {
        CloseDropZone();
        var panel = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true,
            Width = 12, Height = 12, Topmost = true, Background = Paint.B("#01000000"),
            Content = new Border { Background = Paint.B("#01000000"), AllowDrop = true }, AllowDrop = true
        };
        dropTrack = track;
        dropPart = part;
        dropZone = panel;
        panel.DragEnter += (_,e) =>
        {
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if (dropZone != panel || link != session || !session.Access.Send || !LeftHeld ||
                (e.AllowedEffects & DragDropEffects.Copy) == 0 || sendingDrag != null) return;
            try
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop, false) ||
                    e.Data.GetData(DataFormats.FileDrop, false) is not string[] { Length: > 0 and <= 32 } paths) return;
                var point = DesktopEdge.Read(track);
                if (!point.Valid || track.Offset(point.Along(track.Side)) is not int offset ||
                    session.Edges.Rule is not Crossing rule || !track.IsCurrent()) return;
                var edge = rule with { Side = track.Side, Offset = offset, RouteId = track.RouteId };
                int grant = controller ? session.Request(edge) : session.Current.Id;
                if (grant == 0) return;
                var drag = new OutboundDrag(session, edge, grant, track);
                sendingDrag = drag;
                if (!ControlWindow.Fit(new WindowInteropHelper(panel).Handle, track.Monitor))
                {
                    FinishDrag(drag);
                    return;
                }
                e.Effects = DragDropEffects.Copy;
                _ = SendDrag(drag, paths);
            }
            catch (Exception error) when (TransferError(error)) { CancelDrag(); }
        };
        panel.DragOver += (_,e) =>
        {
            e.Handled = true;
            e.Effects = sendingDrag == null ? DragDropEffects.None : DragDropEffects.Copy;
        };
        panel.DragLeave += (_,_) =>
        {
            if (dropZone == panel && sendingDrag is { Dropped: false } drag) FinishDrag(drag);
        };
        panel.Drop += (_,e) =>
        {
            // Never tell Explorer to remove the original. Only the remote target
            // decides whether it can consume the staged, copy-only data object.
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if (dropZone != panel || sendingDrag is not { } drag) return;
            if (drag.Ready && session.Controller && drag.Transfer != 0)
            {
                drag.Dropped = true;
                session.DragSignal(drag.Transfer, false, true);
                CloseDropZone();
            }
            else FinishDrag(drag);
        };
        panel.Show();
        if (!ControlWindow.FitZone(panel, DragPacket.Area(track, track.Ranges[part]))) CloseDropZone();
    }

    private async Task SendDrag(OutboundDrag drag, string[] paths)
    {
        var session = drag.Session;
        var access = session.Access;
        var token = sharing?.Token ?? new CancellationToken(true);
        try
        {
            var bytes = await Task.Run(async () =>
                DragPacket.Pack(drag.Edge, await ClipboardFiles.Pack(paths, token)), token);
            while (sendingDrag == drag && !session.Active && Environment.TickCount64 - drag.Started < 2000)
                await Task.Delay(10, token);
            if (link == session && sendingDrag == drag && session.Current.Id == drag.Grant && LeftHeld)
            {
                drag.Transfer = session.Offer(Op.ClipDrag, bytes, 0, access);
                if (drag.Transfer != 0) return;
            }
        }
        catch (Exception error) when (TransferError(error)) { }
        if (sendingDrag == drag)
        {
            FinishDrag(drag);
            ClipNotice("Перетаскивание отменено. Проверьте размер файлов и доступ к ним.");
        }
    }

    // Run the actual Windows OLE drag loop on the receiving desktop. The
    // receiving application sees local CF_HDROP files, never network paths.
    private bool ReceiveDrag(Link session, Delivery item, string[] files)
    {
        if (receivingDrag != 0 || sendingDrag != null || session.Current.Route is not Crossing from ||
            !session.CanApply(item) || DesktopInput.UltaxDesktopReady() == 0) return false;
        var (side, offset) = DragPacket.Landing(item.Data!);
        bool remote = !session.Controller;
        var target = remote ? from.Reverse : side switch
        {
            Edge.Right => Edge.Left, Edge.Left => Edge.Right, Edge.Bottom => Edge.Top, _ => Edge.Bottom
        };
        int routeId = DragPacket.Route(item.Data!);
        var track = session.Edges.Routes.At(target, routeId);
        if (track == null || !track.IsCurrent() ||
            remote && (from.Side != side || from.Offset != offset || from.RouteId != routeId) ||
            !remote && (control?.RequestId != session.Current.Id || !LeftHeld)) return false;
        var data = DragPacket.FileList(files);
        CloseDropZone();
        receivingDrag = item.Id;
        dragDecision = null;
        long started = Environment.TickCount64;
        bool Valid() => session == link && session.HasDrag(item.Id) && (!remote || session.CanApply(item)) &&
            Environment.TickCount64 - started < 55000 && DesktopInput.UltaxDesktopReady() != 0;
        void Continue(object sender, QueryContinueDragEventArgs e)
        {
            e.Action = DragPacket.Action(Valid(), e.EscapePressed, remote, LeftHeld, dragDecision);
            e.Handled = true;
        }
        // The far button never clicks the target. Wake OLE for a release or
        // cancellation even when the pointer is stationary.
        var wake = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        bool ready = false;
        wake.Tick += (_,_) =>
        {
            if (dragDecision != null || !Valid()) PointerRelay.WakeDrag();
            else if (remote && !ready)
            {
                ready = true;
                session.DragSignal(item.Id, true);
            }
        };
        try
        {
            if (!remote) control!.ReturnAt(offset, target, routeId);
            QueryContinueDrag += Continue;
            wake.Start();
            return (DragDrop.DoDragDrop(this, data, DragDropEffects.Copy) & DragDropEffects.Copy) != 0;
        }
        finally
        {
            wake.Stop();
            QueryContinueDrag -= Continue;
            receivingDrag = 0;
            dragDecision = null;
        }
    }
}
