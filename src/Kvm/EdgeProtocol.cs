using System.IO;

namespace Ultax;

internal readonly record struct EdgeState(Crossing? Rule, EdgeTrack? Track, EdgeStatus Local, EdgeStatus Peer)
{
    internal bool Ready => Local == EdgeStatus.Ready && Peer == EdgeStatus.Ready;
}

internal sealed partial class Link
{
    private int edgeRevision;
    private EdgeMap edgeMap = EdgeMap.Empty;
    private Crossing? edgeRule;
    private EdgeTrack? edgeTrack;
    private EdgeStatus edgeLocal, edgePeer;
    internal bool MappedEdges => mappedEdges;
    internal event Action? EdgeChanged;
    internal EdgeState Edges
    {
        get { lock (gate) return new(edgeRule, edgeTrack, edgeLocal, edgePeer); }
    }

    // Called under gate. A manual grant is independent of monitor selection.
    private bool AllowsEdge(Crossing crossing) => mappedEdges ? edgeTrack != null &&
        (crossing with { Offset = 0 }) == edgeRule && (!controller || edgePeer == EdgeStatus.Ready) :
        edgeMap == EdgeMap.Empty || edgeMap.Screens.Count == 1 && edgeMap.Selected != null;

    internal bool ConfigureEdges(EdgeMap map, Crossing? rule)
    {
        lock (gate)
        {
            if (closed || route != null || !controller && rule != null ||
                rule is { } value && (!value.Valid || value.Offset != 0)) return false;
            if (!mappedEdges) { edgeMap = map; return true; }
            if (edgeMap == map && (!controller || edgeRule == rule)) return true;
            edgeMap = map;
            if (controller)
            {
                edgeRule = rule;
                (edgeLocal, edgeTrack) = map.Resolve(rule, false);
                edgePeer = rule == null ? EdgeStatus.Off : EdgeStatus.Waiting;
                int revision = ++edgeRevision;
                var frame = rule?.Request(revision) ?? new Frame(Op.EdgePlan, revision);
                Queue(frame with { Kind = Op.EdgePlan });
            }
            else ReplyToPlan();
            return !closed;
        }
    }

    private void ReplyToPlan()
    {
        (edgeLocal, edgeTrack) = edgeMap.Resolve(edgeRule, true);
        if (edgeRule != null) Queue(new(Op.EdgeReply, edgeRevision, (int)edgeLocal));
    }

    private void ReceiveEdgePlan(Frame packet)
    {
        if (!mappedEdges) throw new InvalidDataException("Unexpected monitor map");
        if (!controller && packet.Kind == Op.EdgePlan)
        {
            if (packet.Id <= edgeRevision) return;
            var rule = Crossing.Read(packet);
            if (rule is { Offset: not 0 } || route != null) throw new InvalidDataException("Invalid edge plan");
            edgeRevision = packet.Id;
            edgeRule = rule;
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
