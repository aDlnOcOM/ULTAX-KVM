using System.IO;

namespace Ultax;

internal readonly record struct EdgeState(Crossing? Rule, EdgeRoutes Routes, EdgeStatus Peer, bool Paired)
{
    internal EdgeTrack? Track => Routes.First;
    internal bool Ready => Routes.Status == EdgeStatus.Ready && Peer == EdgeStatus.Ready;
}

internal sealed partial class Link
{
    private int edgeRevision;
    private EdgeMap edgeMap = EdgeMap.Empty;
    private Crossing? edgeRule;
    private EdgeRoutes edgeRoutes;
    private EdgeStatus edgePeer;
    private bool pairedRule;
    internal bool MappedEdges => mappedEdges;
    internal bool SupportsPairs => mappedEdges && edgePairs;
    internal event Action? EdgeChanged;
    internal EdgeState Edges
    {
        get { lock (gate) return new(edgeRule, edgeRoutes, edgePeer, pairedRule); }
    }

    // The peer only chooses the near or far exit. Both desktop paths are local.
    private bool AllowsEdge(Crossing crossing)
    {
        if (SupportsDesk)
        {
            if (edgeRule is not Crossing settings || edgePeer != EdgeStatus.Ready || !crossing.Valid ||
                edgeRoutes.At(controller ? crossing.Side : crossing.Reverse, crossing.RouteId) == null) return false;
            return (crossing with { RouteId = 0, Side = settings.Side, Offset = 0 }) == settings;
        }
        if (!mappedEdges) return edgeMap == EdgeMap.Empty ||
            (!controller || !edgeMap.HasPair) && edgeMap.Screens.Count == 1 && edgeMap.Selected != null;
        if (edgeRule is not Crossing rule || edgeRoutes.Status != EdgeStatus.Ready ||
            edgePeer != EdgeStatus.Ready) return false;
        var requested = crossing with { Offset = 0 };
        return requested == rule || pairedRule && requested == (rule with { Side = rule.Reverse });
    }

    internal bool ConfigureEdges(EdgeMap map, Crossing? rule)
    {
        lock (gate)
        {
            if (SupportsDesk || closed || route != null || !controller && rule != null ||
                rule is { } value && (!value.Valid || value.Offset != 0)) return false;
            if (!mappedEdges) { edgeMap = map; return true; }
            // Never turn an unsupported two-sided plan into a different route.
            if (controller && map.HasPair && !SupportsPairs) rule = null;
            if (edgeMap == map && (!controller || edgeRule == rule)) return true;
            edgeMap = map;
            if (controller)
            {
                edgeRule = rule;
                pairedRule = rule != null && map.HasPair;
                edgeRoutes = map.Routes(rule, false, pairedRule);
                edgePeer = rule == null ? EdgeStatus.Off : EdgeStatus.Waiting;
                int revision = ++edgeRevision;
                var frame = rule?.Request(revision) ?? new Frame(Op.EdgePlan, revision);
                Queue(frame with { Kind = pairedRule ? Op.EdgePairPlan : Op.EdgePlan });
            }
            else ReplyToPlan();
            return !closed;
        }
    }

    private void ReplyToPlan()
    {
        edgeRoutes = edgeMap.Routes(edgeRule, true, pairedRule);
        if (edgeRule != null) Queue(new(Op.EdgeReply, edgeRevision, (int)edgeRoutes.Status));
    }

    private void ReceiveEdgePlan(Frame packet)
    {
        if (SupportsDesk || !mappedEdges || packet.Kind == Op.EdgePairPlan && !SupportsPairs)
            throw new InvalidDataException("Unexpected monitor map");
        if (!controller && packet.Kind is Op.EdgePlan or Op.EdgePairPlan)
        {
            if (packet.Id <= edgeRevision) return;
            var rule = Crossing.Read(packet);
            bool paired = packet.Kind == Op.EdgePairPlan;
            if (rule is { Offset: not 0 } || paired && rule == null || route != null)
                throw new InvalidDataException("Invalid edge plan");
            edgeRevision = packet.Id;
            edgeRule = rule;
            pairedRule = paired;
            edgePeer = rule == null ? EdgeStatus.Off : EdgeStatus.Ready;
            ReplyToPlan();
        }
        else if (controller && packet.Kind == Op.EdgeReply)
        {
            if (packet.Id < edgeRevision) return;
            if (packet.Id != edgeRevision || edgeRule == null || packet.Y != 0 ||
                packet.X is < (int)EdgeStatus.Ready or > (int)EdgeStatus.Blocked)
                throw new InvalidDataException("Invalid edge status");
            edgePeer = (EdgeStatus)packet.X;
        }
        else throw new InvalidDataException("Unexpected edge direction");
        EdgeChanged?.Invoke();
    }
}
