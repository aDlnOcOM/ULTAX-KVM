using System.IO;
using System.Text.Json;

namespace Ultax;

internal sealed record DeskProposal(int A, int B, DeskLayout? Map, bool Enabled, int Delay, int Guard, int From, int To)
{
    internal Crossing Rule(int revision) => new(Edge.Right, Delay, 0, Guard, From, To, Revision: revision);
}

internal readonly record struct DeskState(ScreenSpec[]? A, ScreenSpec[]? B, DeskProposal? Plan, int Revision)
{
    internal bool Complete => A is { Length: > 0 } && B is { Length: > 0 };
}

internal sealed partial class Link
{
    private const int DeskBlock = 24576;
    internal bool SupportsDesk { get; init; }
    private int localVersion, peerVersion;
    private ScreenSpec[]? localScreens, peerScreens;
    private Display[] localDisplays = [];
    private DeskProposal? proposal;
    private int revokedByDisplayChange;

    internal DeskState Desk
    {
        get
        {
            lock (gate) return controller ? new(localScreens, peerScreens, proposal, edgeRevision) :
                new(peerScreens, localScreens, proposal, edgeRevision);
        }
    }

    internal static Frame DeskFrame<T>(Op kind, int revision, T value)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value);
        if (body.Length > DeskBlock) throw new InvalidDataException("Oversized display message");
        return new(kind, revision, body.Length, Body: body);
    }

    // A changed inventory is an ordered barrier on protocol 13. Release input
    // immediately. Keep TLS and independent file/audio channels alive.
    private bool StopForInventory()
    {
        if (!SupportsMappedReturn)
        {
            if (route != null) Dispose();
            return !closed;
        }
        if (controller) Return();
        else if (active != 0)
        {
            revokedByDisplayChange = active;
            active = manualRevision = 0;
            route = null;
            input.Release();
            Changed?.Invoke(false);
        }
        return !closed;
    }

    private void InvalidateDesk()
    {
        proposal = null;
        edgeRoutes = new(EdgeStatus.Waiting);
        edgeRule = null;
        edgePeer = EdgeStatus.Waiting;
    }

    internal void PublishScreens(Display[] displays, ScreenSpec[] screens)
    {
        lock (gate)
        {
            if (!SupportsDesk || closed) return;
            if (screens.Length > 0 && (screens.Length != displays.Length || !ScreenSpec.ValidSet(screens)))
                throw new InvalidDataException("Invalid local inventory");
            if (localScreens != null && localScreens.SequenceEqual(screens) && localDisplays.SequenceEqual(displays)) return;
            Trace?.Record(HandoffStep.InventoryChanged, this, active, route?.Side ?? Edge.Off);
            if (!StopForInventory()) return;
            localDisplays = displays;
            localScreens = screens;
            receivedSpeeds.Clear();
            motion.Reset();
            InvalidateDesk();
            Queue(DeskFrame(Op.Screens, ++localVersion, screens));
        }
    }

    internal void ConfigureDesk(DeskLayout? preset, Crossing settings, bool enabled)
    {
        lock (gate)
        {
            if (!controller || !SupportsDesk || closed || route != null || localScreens == null || peerScreens == null) return;
            var map = preset?.Restore(localScreens, peerScreens, SupportsMappedReturn);
            if (map != null && proposal?.Map is { } current && current.Panels.SequenceEqual(map.Panels))
                map = current;
            var plan = new DeskProposal(localVersion, peerVersion, map, map != null && enabled,
                settings.Delay, settings.Guard, settings.From, settings.To);
            if (plan == proposal) return;
            ApplyDesk(plan, ++edgeRevision);
            edgePeer = EdgeStatus.Waiting;
            Queue(DeskFrame(Op.DeskPlan, edgeRevision, plan));
        }
    }

    private void ApplyDesk(DeskProposal plan, int revision)
    {
        proposal = plan;
        edgeRule = plan.Enabled ? plan.Rule(revision) : null;
        edgeRoutes = plan.Map != null && edgeRule is Crossing rule
            ? plan.Map.Routes(localDisplays, !controller, rule) : new(EdgeStatus.Off);
    }

    private void ReceiveDesk(Frame packet, byte[]? block)
    {
        if (!SupportsDesk || packet.Y != 0) throw new InvalidDataException("Unexpected display message");
        if (packet.Kind == Op.DeskAck)
        {
            if (!controller || packet.Id > edgeRevision) throw new InvalidDataException("Unexpected map revision");
            if (packet.Id != edgeRevision || proposal == null || edgePeer != EdgeStatus.Waiting) return;
            if (packet.X != (int)edgeRoutes.Status) throw new InvalidDataException("Inconsistent map");
            edgePeer = edgeRoutes.Status;
        }
        else
        {
            if (block == null || block.Length != packet.X || packet.X is < 1 or > DeskBlock)
                throw new InvalidDataException("Invalid display message");
            if (packet.Kind == Op.Screens)
            {
                if (packet.Id <= peerVersion) return;
                var screens = JsonSerializer.Deserialize<ScreenSpec[]>(block);
                if (screens == null || screens.Length != 0 && !ScreenSpec.ValidSet(screens))
                    throw new InvalidDataException("Invalid display inventory");
                Trace?.Record(HandoffStep.InventoryChanged, this, active, route?.Side ?? Edge.Off);
                if (!StopForInventory()) return;
                peerVersion = packet.Id;
                peerScreens = screens;
                InvalidateDesk();
            }
            else
            {
                if (controller || packet.Kind != Op.DeskPlan || route != null)
                    throw new InvalidDataException("Unexpected display layout");
                if (packet.Id <= edgeRevision) return;
                var plan = JsonSerializer.Deserialize<DeskProposal>(block) ?? throw new InvalidDataException();
                if (plan.B < localVersion || plan.A < peerVersion) return;
                if (plan.A != peerVersion || plan.B != localVersion || localScreens == null || peerScreens == null ||
                    !plan.Rule(packet.Id).Valid || plan.Enabled && plan.Map == null ||
                    plan.Map != null && (!plan.Map.Valid || !plan.Map.Matches(peerScreens, localScreens, SupportsMappedReturn)))
                    throw new InvalidDataException("Layout does not match inventory");
                edgeRevision = packet.Id;
                ApplyDesk(plan, packet.Id);
                edgePeer = edgeRoutes.Status;
                Queue(new(Op.DeskAck, edgeRevision, (int)edgeRoutes.Status));
            }
        }
        EdgeChanged?.Invoke();
    }

    private Crossing? ReadDeskRequest(Frame packet)
    {
        int id = packet.Y >> 16;
        if (packet.X != edgeRevision || edgeRule is not Crossing rule || edgeRoutes.ById(id) is not { } track)
            return null;
        return rule with { Side = (rule with { Side = track.Side }).Reverse, RouteId = id, Offset = packet.Y & 65535 };
    }
}
