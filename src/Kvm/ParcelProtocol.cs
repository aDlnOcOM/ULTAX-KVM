using System.IO;
using System.Net;
using System.Net.Security;

namespace Ultax;

internal sealed class ParcelJob(Frame hello, EdgeTrack track, bool sending, int limit)
{
    internal readonly Frame Hello = hello;
    internal readonly EdgeTrack Track = track;
    internal readonly bool Sending = sending;
    internal readonly int Limit = limit;
    internal long Started { get; init; } = Environment.TickCount64;
    internal readonly CancellationTokenSource Stop = new();
    internal volatile ParcelError Error;
    internal int Offset => Hello.Y & 65535;
    internal volatile ParcelMeter? Meter;
}

internal sealed partial class Link
{
    internal bool SupportsFiles { get; init; }
    internal event Action<ParcelJob>? ParcelOffered;
    private int parcelSerial, peerParcel, inboxLimit;
    private ParcelJob? parcel;
    private TaskCompletionSource<int>? parcelEndpoint;
    internal int ActiveFilePort { get { lock (gate) return PortOf(parcelEndpoint); } }
    internal bool TransferringFiles { get { lock (gate) return parcel != null; } }

    internal void SetInboxLimit(int limit)
    {
        if (!FileInbox.ValidLimit(limit)) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (gate)
        {
            if (inboxLimit == limit) return;
            inboxLimit = limit;
            if (parcel is { Sending: false } job) EndParcel(job, ParcelError.Denied);
        }
    }

    private void CheckParcelPermission()
    {
        if (parcel is { } job && !(job.Sending ? access.Send : access.Receive)) EndParcel(job, ParcelError.Denied);
    }

    internal ParcelJob? BeginParcel(EdgeTrack track, int revision, int offset, ClipAccess observed)
    {
        lock (gate)
        {
            if (closed || !SupportsFiles || MediaPorts == null || !access.Send || access != observed ||
                parcel != null || offset is < 0 or > 65535 || edgeRevision != revision ||
                !Edges.Ready || edgeRoutes.ById(track.RouteId) != track) return null;
            // The two directions never reuse the same operation number.
            int id = 2 * ++parcelSerial + (controller ? 0 : 1);
            var hello = new Frame(Op.ParcelOffer, id, revision, (track.RouteId << 16) | offset);
            var job = new ParcelJob(hello, track, true, 0);
            parcel = job;
            Trace?.Record(HandoffStep.FileStarted, this, active, track.Side, operation: id);
            RenewEndpoint(ref parcelEndpoint, true);
            Queue(hello);
            return job;
        }
    }

    internal void EndParcel(ParcelJob job, ParcelError reason, bool notify = true)
    {
        lock (gate)
        {
            if (parcel != job) return;
            Trace?.Record(reason == ParcelError.None ? HandoffStep.FileEnded :
                reason == ParcelError.Cancelled ? HandoffStep.FileCancelled : HandoffStep.FileFailed,
                this, active, job.Track.Side, operation: job.Hello.Id);
            parcel = null;
            RenewEndpoint(ref parcelEndpoint, false);
            if (reason == ParcelError.None) return;
            job.Error = reason;
            _ = job.Stop.CancelAsync();
            if (!closed && notify) Queue(new(Op.ParcelStop, job.Hello.Id, (int)reason));
        }
    }

    private void ReceiveParcel(Frame frame)
    {
        if (!SupportsFiles || MediaPorts == null) throw new InvalidDataException("Unexpected file operation.");
        if (frame.Kind == Op.ParcelStop)
        {
            if (!Enum.IsDefined((ParcelError)frame.X) || frame.X == 0 || frame.Y != 0) throw new InvalidDataException();
            if (parcel?.Hello.Id == frame.Id) EndParcel(parcel, (ParcelError)frame.X, false);
            return;
        }
        if (frame.Id <= peerParcel || frame.Id % 2 != (controller ? 1 : 0)) throw new InvalidDataException();
        peerParcel = frame.Id;
        var track = edgeRoutes.ById(frame.Y >> 16);
        var error = !access.Receive || inboxLimit == 0 || ParcelOffered == null ? ParcelError.Denied :
            parcel != null ? ParcelError.Busy :
            !Edges.Ready || frame.X != edgeRevision || track == null ? ParcelError.Layout : ParcelError.None;
        if (error != ParcelError.None)
        {
            Queue(new(Op.ParcelStop, frame.Id, (int)error));
            return;
        }
        parcel = new(frame, track!, false, inboxLimit);
        Trace?.Record(HandoffStep.FileStarted, this, active, track!.Side, operation: frame.Id);
        RenewEndpoint(ref parcelEndpoint, true);
        ParcelOffered!.Invoke(parcel);
    }
}

internal static partial class Pairing
{
    internal const int FilePort = 24837;
    private static readonly SslApplicationProtocol FileProtocol = new("ultax-files/1");

    internal static Task<SslStream> OpenFiles(PairedConnection pair, Link session, ParcelJob job,
        IPAddress local, IPAddress peer, CancellationToken ct, int port = FilePort)
    {
        if (!pair.SupportsFiles || !session.SupportsFiles || session.MediaPorts == null)
            throw new InvalidOperationException();
        return OpenMedia(pair, session.Controller, local, peer, ct, port, FileProtocol, job.Hello,
            actual => actual == job.Hello, session: session);
    }
}
