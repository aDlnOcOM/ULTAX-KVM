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

internal sealed record Delivery(int Id, uint Revision, string Text);

// A single pending object per direction. The receiver requests one 4 KiB block
// at a time so that input never waits behind an entire clipboard transfer.
internal sealed partial class Link
{
    internal const int ClipLimit = 65536;
    private const int ClipBlock = 4096;
    private static readonly UTF8Encoding StrictText = new(false, true);
    private sealed class Transfer(int id, uint version, byte[] bytes)
    {
        internal readonly int Id = id;
        internal readonly byte[] Bytes = bytes;
        internal readonly uint Version = version;
        internal readonly long Created = Environment.TickCount64;
        internal int Position;
        internal bool Queued;
    }

    private int nextClip, lastClip;
    private Transfer? incoming, outgoing;
    private ClipAccess access;
    internal ClipAccess Access { get { lock (gate) return closed ? default : access; } }
    internal event Action? AccessChanged;
    internal event Action<string>? ClipStatus;
    internal event Action<Delivery>? TextArrived;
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
            if (incoming != null) FinishReceive(false);
            if (outgoing != null) Array.Clear(outgoing.Bytes);
            outgoing = new(++nextClip, version, bytes);
            Queue(new(Op.ClipOffer, nextClip, bytes.Length, access.RemoteEpoch));
            return !closed;
        }
    }

    internal bool CanApply(Delivery item)
    {
        lock (gate) return !closed && access.Receive && incoming?.Id == item.Id &&
            incoming.Position == incoming.Bytes.Length && item.Revision == Revision;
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
        if (incoming != null && now - incoming.Created >= 10000) FinishReceive(false);
        if (outgoing != null && now - outgoing.Created >= 10000)
        {
            Array.Clear(outgoing.Bytes);
            outgoing = null;
            ClipStatus?.Invoke("Истекло время передачи текста.");
        }
    }

    private int WriteClip(Frame packet, Span<byte> destination)
    {
        lock (gate)
        {
            var tx = outgoing;
            if (closed || tx == null || packet.Id != tx.Id || !access.Send) return 0;
            tx.Queued = false;
            if (tx.Version != Revision)
            {
                Array.Clear(tx.Bytes);
                outgoing = null;
                new Frame(Op.ClipAbort, tx.Id).Write(destination);
                return Frame.Length;
            }
            packet.Write(destination);
            tx.Bytes.AsSpan(tx.Position, packet.X).CopyTo(destination[Frame.Length..]);
            tx.Position += packet.X;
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
                AccessChanged?.Invoke();
                break;
            case Op.ClipOffer:
                if (f.Id <= lastClip) return;
                lastClip = f.Id;
                if (!access.Receive || f.Y != access.LocalEpoch || f.X is < 1 or > ClipLimit || outgoing != null)
                {
                    Queue(new(Op.ClipAck, f.Id, 0));
                    return;
                }
                var current = Revision;
                if (current == 0) { Queue(new(Op.ClipAck, f.Id, 0)); return; }
                if (incoming != null) FinishReceive(false);
                incoming = new(f.Id, current, new byte[f.X]);
                Queue(new(Op.ClipPull, f.Id, 0));
                break;
            case Op.ClipPull:
                var tx = outgoing;
                if (!access.Send || tx == null || f.Id != tx.Id || tx.Queued ||
                    f.X != tx.Position || tx.Position >= tx.Bytes.Length) return;
                tx.Queued = true;
                Queue(new(Op.ClipData, f.Id, Math.Min(ClipBlock, tx.Bytes.Length - tx.Position), tx.Position));
                break;
            case Op.ClipData:
                var rx = incoming;
                if (!access.Receive || rx == null || f.Id != rx.Id) return;
                if (block == null || f.Y != rx.Position || f.X != block.Length ||
                    f.X != Math.Min(ClipBlock, rx.Bytes.Length - rx.Position) || rx.Version != Revision)
                {
                    FinishReceive(false);
                    return;
                }
                block.CopyTo(rx.Bytes, rx.Position);
                rx.Position += f.X;
                if (rx.Position < rx.Bytes.Length)
                {
                    Queue(new(Op.ClipPull, f.Id, rx.Position));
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
                Array.Clear(outgoing.Bytes);
                outgoing = null;
                ClipStatus?.Invoke(f.X == 1 ? "Текст доставлен." : "Второй ПК отклонил текст. Повторите копирование.");
                break;
            case Op.ClipAbort:
                if (incoming?.Id != f.Id) return;
                FinishReceive(false);
                ClipStatus?.Invoke("Отправитель изменил буфер. Передача отменена.");
                break;
        }
    }
}
