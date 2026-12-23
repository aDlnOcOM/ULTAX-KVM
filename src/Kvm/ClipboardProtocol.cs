using System.IO;
using System.Text;

namespace Ultax;

[Flags]
internal enum Share { Off, Send, Receive, Both = Send | Receive }

internal readonly record struct ClipAccess(Share Local, Share Remote, int LocalEpoch, int RemoteEpoch)
{
    internal bool Send => (Local & Share.Send) != 0 && (Remote & Share.Receive) != 0;
    internal bool Receive => (Local & Share.Receive) != 0 && (Remote & Share.Send) != 0;
}

internal sealed record Delivery(int Id, uint Revision, string Text, Op Kind = Op.ClipOffer, byte[]? Data = null);

// The receiver requests a block at a time. Mouse and keyboard packets can
// interleave with file data, and permission changes revoke both directions.
internal sealed partial class Link
{
    internal const int ClipLimit = 65536;
    private const int TextBlockSize = 4096;
    private const int ClipBlock = 65536;
    internal const int BinaryLimit = 32 * 1024 * 1024;
    private static readonly UTF8Encoding StrictText = new(false, true);
    private sealed class Transfer(int id, uint version, byte[] bytes, Op kind)
    {
        internal readonly int Id = id;
        internal readonly byte[] Bytes = bytes;
        internal readonly uint Version = version;
        internal readonly Op Kind = kind;
        internal int BlockSize => Kind == Op.ClipOffer ? TextBlockSize : ClipBlock;
        internal long Progress = Environment.TickCount64;
        internal bool Expired(long now) => now - Progress >= (Kind == Op.ClipOffer ? 10000 : 60000);
        internal int Position;
        internal bool Queued;
    }

    private int nextClip, lastClip;
    private Transfer? incoming, outgoing;
    internal bool Transferring { get { lock (gate) return incoming != null || outgoing != null; } }
    private ClipAccess access;
    internal ClipAccess Access { get { lock (gate) return closed ? default : access; } }
    internal event Action? AccessChanged;
    internal event Action<string>? ClipStatus;
    internal event Action<Delivery>? TextArrived;
    internal event Action<int, bool>? DragFinished;
    internal event Action<int>? DragPrepared;
    internal event Action<int, bool>? DragAcknowledged;
    private uint Revision => revision?.Invoke() ?? 0;

    private void ResetClip()
    {
        if (incoming != null) Array.Clear(incoming.Bytes);
        if (outgoing != null) Array.Clear(outgoing.Bytes);
        incoming = outgoing = null;
    }

    internal void SetAccess(Share mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        lock (gate)
        {
            if (closed || access.Local == mode) return;
            ResetClip();
            access = access with { Local = mode, LocalEpoch = access.LocalEpoch + 1 };
            CheckParcelPermission();
            Queue(new(Op.ClipMode, access.LocalEpoch, (int)mode));
            AccessChanged?.Invoke();
        }
    }

    internal bool OfferText(string text, uint version, ClipAccess observed)
    {
        lock (gate)
        {
            if (closed || !access.Send || access != observed || version == 0 || version != Revision ||
                text.Length is < 1 or > ClipLimit || text.Contains('\0')) return false;
            byte[] bytes;
            try
            {
                if (StrictText.GetByteCount(text) > ClipLimit) return false;
                bytes = StrictText.GetBytes(text);
            }
            catch (EncoderFallbackException) { return false; }
            return Offer(Op.ClipOffer, bytes, version, observed) != 0;
        }
    }

    // Ownership of the array passes to the connection until acknowledgement.
    internal int Offer(Op kind, byte[] bytes, uint version, ClipAccess observed)
    {
        lock (gate)
        {
            if (closed || !access.Send || access != observed || bytes.Length == 0 ||
                incoming?.Kind == Op.ClipDrag || outgoing?.Kind == Op.ClipDrag ||
                !AcceptFormat(kind, bytes.Length) ||
                (kind == Op.ClipDrag ? route == null || active == 0 : version == 0 || version != Revision)) return 0;
            if (incoming != null) FinishReceive(false);
            if (outgoing != null) Array.Clear(outgoing.Bytes);
            outgoing = new(++nextClip, version, bytes, kind);
            Queue(new(kind, nextClip, bytes.Length, access.RemoteEpoch));
            return closed ? 0 : nextClip;
        }
    }

    private bool AcceptFormat(Op kind, int size) => kind switch
    {
        Op.ClipOffer => size is >= 1 and <= ClipLimit,
        Op.ClipImage or Op.ClipFiles or Op.ClipDrag => SupportsV8 && size is >= 1 and <= BinaryLimit,
        _ => false
    };

    internal void DragSignal(int id, bool ready, bool drop = false)
    {
        lock (gate)
        {
            var item = ready ? incoming : outgoing;
            if (closed || !SupportsV8 || active == 0 || route == null || item?.Kind != Op.ClipDrag || item.Id != id) return;
            Queue(new(ready ? Op.DragReady : Op.DragEnd, id, active, drop ? 1 : 0));
        }
    }

    internal void AbortDrag(int id)
    {
        lock (gate)
        {
            if (closed || outgoing?.Kind != Op.ClipDrag || outgoing.Id != id) return;
            Array.Clear(outgoing.Bytes);
            outgoing = null;
            Queue(new(Op.ClipAbort, id));
        }
    }

    // A reverse drop continues on A after A has returned the input grant.
    internal bool HasDrag(int id)
    {
        lock (gate) return !closed && access.Receive && incoming?.Kind == Op.ClipDrag && incoming.Id == id;
    }

    internal bool CanApply(Delivery item)
    {
        lock (gate) return !closed && access.Receive && incoming?.Id == item.Id &&
            incoming.Kind == item.Kind && incoming.Position == incoming.Bytes.Length &&
            (item.Kind == Op.ClipDrag ? active != 0 && active == item.Revision && route != null : item.Revision == Revision);
    }

    internal void Acknowledge(Delivery item, bool applied)
    {
        lock (gate)
            if (!closed && incoming?.Id == item.Id) FinishReceive(applied);
    }

    private void FinishReceive(bool applied)
    {
        var transfer = incoming!;
        Array.Clear(transfer.Bytes);
        incoming = null;
        Queue(new(Op.ClipAck, transfer.Id, applied ? 1 : 0));
    }

    private void ExpireClip(long now)
    {
        if (incoming != null && incoming.Expired(now)) FinishReceive(false);
        if (outgoing != null && outgoing.Expired(now))
        {
            if (outgoing.Kind == Op.ClipDrag) DragAcknowledged?.Invoke(outgoing.Id, false);
            Array.Clear(outgoing.Bytes);
            outgoing = null;
            ClipStatus?.Invoke("Истекло время передачи.");
        }
    }

    private int WriteClip(Frame packet, Span<byte> destination)
    {
        lock (gate)
        {
            var tx = outgoing;
            if (closed || tx == null || packet.Id != tx.Id || !access.Send) return 0;
            tx.Queued = false;
            if (tx.Kind != Op.ClipDrag && tx.Version != Revision)
            {
                Array.Clear(tx.Bytes);
                outgoing = null;
                new Frame(Op.ClipAbort, tx.Id).Write(destination);
                return Frame.Length;
            }
            packet.Write(destination);
            tx.Bytes.AsSpan(tx.Position, packet.X).CopyTo(destination[Frame.Length..]);
            tx.Position += packet.X;
            tx.Progress = Environment.TickCount64;
            return Frame.Length + packet.X;
        }
    }

    private void ReceiveClip(Frame f, byte[]? block)
    {
        switch (f.Kind)
        {
            case Op.ClipMode:
                if (f.Id <= access.RemoteEpoch || f.X is < 0 or > 3 || f.Y != 0)
                    throw new InvalidDataException("Invalid clipboard permission.");
                ResetClip();
                access = access with { Remote = (Share)f.X, RemoteEpoch = f.Id };
                CheckParcelPermission();
                AccessChanged?.Invoke();
                break;
            case Op.DragReady:
                if (SupportsV8 && f.X == active && active > 0 && outgoing?.Kind == Op.ClipDrag && outgoing.Id == f.Id)
                    DragPrepared?.Invoke(f.Id);
                break;
            case Op.DragEnd:
                if (SupportsV8 && f.X == active && active > 0 && incoming?.Kind == Op.ClipDrag && incoming.Id == f.Id)
                    DragFinished?.Invoke(f.Id, f.Y == 1);
                break;
            case Op.ClipOffer or Op.ClipFiles or Op.ClipImage or Op.ClipDrag:
                if (f.Id <= lastClip) return;
                lastClip = f.Id;
                if (!access.Receive || f.Y != access.LocalEpoch || !AcceptFormat(f.Kind, f.X) ||
                    SupportsFiles && f.Kind == Op.ClipDrag ||
                    outgoing != null || incoming?.Kind == Op.ClipDrag ||
                    f.Kind == Op.ClipDrag && (active == 0 || route == null))
                {
                    Queue(new(Op.ClipAck, f.Id, 0));
                    return;
                }
                var current = f.Kind == Op.ClipDrag ? (uint)active : Revision;
                if (current == 0) { Queue(new(Op.ClipAck, f.Id, 0)); return; }
                if (incoming != null) FinishReceive(false);
                incoming = new(f.Id, current, new byte[f.X], f.Kind);
                Queue(new(Op.ClipPull, f.Id, 0));
                break;
            case Op.ClipPull:
                var tx = outgoing;
                if (!access.Send || tx == null || f.Id != tx.Id || tx.Queued ||
                    f.X != tx.Position || tx.Position >= tx.Bytes.Length) return;
                tx.Queued = true;
                Queue(new(Op.ClipData, f.Id, Math.Min(tx.BlockSize, tx.Bytes.Length - tx.Position), tx.Position));
                break;
            case Op.ClipData:
                var rx = incoming;
                if (!access.Receive || rx == null || f.Id != rx.Id) return;
                if (block == null || f.Y != rx.Position || f.X != block.Length ||
                    f.X != Math.Min(rx.BlockSize, rx.Bytes.Length - rx.Position) ||
                    (rx.Kind == Op.ClipDrag ? rx.Version != active || route == null : rx.Version != Revision))
                {
                    FinishReceive(false);
                    return;
                }
                block.CopyTo(rx.Bytes, rx.Position);
                rx.Position += f.X;
                rx.Progress = Environment.TickCount64;
                if (rx.Position < rx.Bytes.Length)
                {
                    Queue(new(Op.ClipPull, f.Id, rx.Position));
                    return;
                }
                if (rx.Kind != Op.ClipOffer)
                {
                    TextArrived?.Invoke(new(f.Id, rx.Version, "", rx.Kind, rx.Bytes.ToArray()));
                    return;
                }
                string value;
                try { value = StrictText.GetString(rx.Bytes); }
                catch (DecoderFallbackException) { FinishReceive(false); return; }
                if (value.Contains('\0')) { FinishReceive(false); return; }
                TextArrived?.Invoke(new(f.Id, rx.Version, value));
                break;
            case Op.ClipAck:
                if (outgoing?.Id != f.Id) return;
                var sent = outgoing.Kind;
                Array.Clear(outgoing.Bytes);
                outgoing = null;
                if (sent == Op.ClipDrag) DragAcknowledged?.Invoke(f.Id, f.X == 1);
                ClipStatus?.Invoke(f.X != 1 ? "Передача отклонена. Повторите попытку." : sent switch
                {
                    Op.ClipImage => "Изображение доставлено.",
                    Op.ClipFiles => "Файлы доставлены.",
                    Op.ClipDrag => "Файлы переданы.",
                    _ => "Текст доставлен."
                });
                break;
            case Op.ClipAbort:
                if (incoming?.Id != f.Id) return;
                bool drag = incoming.Kind == Op.ClipDrag;
                FinishReceive(false);
                ClipStatus?.Invoke(drag ? "Перетаскивание отменено." : "Отправитель изменил буфер. Передача отменена.");
                break;
        }
    }
}
