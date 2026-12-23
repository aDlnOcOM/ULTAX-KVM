using System.IO;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckMediaConsent()
    {
        Verify(MediaConsent.IsLocal(1, 1) && MediaConsent.IsLocal(2, 1) &&
            !MediaConsent.IsLocal(2, 2) && !MediaConsent.IsLocal(1, 2) && !MediaConsent.IsLocal(0, 1) &&
            !MediaConsent.IsLocal(1, 0) && !MediaConsent.IsLocal(2, 4),
            "media consent rejects injected, system and unknown input origins");
        using var b = new Link(false, new FakeInput()) { SupportsParallelMedia = true };
        b.EnableVideo(true);
        b.EnableAudio(true);
        b.Receive(new(Op.VideoOffer, 1, 1280, 720));
        var stale = b.Video;
        b.Receive(new(Op.Request, 1));
        Verify(b.Active && !b.VideoBlocksInput && !b.AcceptVideo(stale), "a pending offer permits input but grants no video consent");
        b.Receive(new(Op.Release, 1));
        Verify(!b.AcceptVideo(stale) && !b.ChooseAudio(AudioMode.Send), "queued remote clicks cannot approve media after release");
        b.StopVideo(stale.Id);
        b.Receive(new(Op.Request, 2));
        b.Receive(new(Op.VideoOffer, 2, 1280, 720));
        Verify(!b.AcceptVideo(stale, true) && b.AcceptVideo(b.Video, true), "local approval is bound to one video offer");
        b.Receive(new(Op.AudioChoice, 1, (int)AudioMode.Send));
        Verify(b.ChooseAudio(AudioMode.Listen, true) && b.Audio.Live && !b.PermitAudioRepeat(b.Audio, false) &&
            b.PermitAudioRepeat(b.Audio, true), "only local consent can allow a repeat for one direction");
        b.Receive(new(Op.AudioChoice, 2, 0));
        b.Receive(new(Op.AudioChoice, 3, (int)AudioMode.Listen));
        var request = b.Audio;
        Verify(!b.ResumeAudio(request) && b.Audio.Local == AudioMode.Off, "listening permission never authorizes capture");
        b.Receive(new(Op.AudioChoice, 4, (int)AudioMode.Send));
        Verify(!b.ChooseAudio(AudioMode.Listen, localApproval: true, expected: request),
            "a late local click cannot confirm a replacement sound request");
        Verify(!b.ResumeAudio(request) && b.ResumeAudio(b.Audio) && b.Audio.Live && b.Active && b.Video.Accepted,
            "a matching fresh request resumes sound without disturbing video or input");
        b.ChooseAudio(AudioMode.Off);
        b.Receive(new(Op.AudioChoice, 5, (int)AudioMode.Send));
        Verify(!b.ResumeAudio(b.Audio) && b.RepeatAudio == AudioMode.Off && b.Active && b.Video.Accepted,
            "local stop revokes repeat permission immediately without ending other channels");
        b.StopVideo(b.Video.Id);
        Verify(b.Active, "stopping video does not return the cursor");
    }

    private static async Task CheckParallelVideo(Link a, Link b, FakeInput sink, Stream tx, Stream rx,
        Stream listen, Stream send, CancellationToken ct)
    {
        var route = a.Video;
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = workers.Token;
        int frames = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = VideoStream.Receive(rx, route, async frame =>
        {
            if (frame.PixelWidth != route.Width || frame.PixelHeight != route.Height) throw new InvalidDataException();
            if (Interlocked.Increment(ref frames) == 1)
            {
                waiting.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        }, token, allowH264: false);
        var write = VideoStream.Send(tx, Display.Pattern, route, () => { }, token, mbps: 0);
        var audio = new AudioStream();
        var output = new AudioStream();
        var push = audio.Send(send, token);
        var play = output.Receive(listen, token);
        try
        {
            await await Task.WhenAny(waiting.Task, read, write).WaitAsync(ct);
            short[] signal = Enumerable.Repeat((short)4000, 480).ToArray();
            for (int i = 0; i < 6; ++i) audio.Enqueue(signal, AudioStream.Now);
            a.Send(Op.Button, 0, 1);
            await Until(() => sink.Down && output.BufferMs >= 20, ct);
            a.Return();
            await Until(() => !b.Active && !sink.Down, ct);
            int grant = a.Request();
            await Until(() => b.Active && a.Active, ct);
            int count = sink.Count;
            a.Send(Op.PixelMove, 3, 4);
            await Until(() => sink.Count > count, ct);
            Verify(frames == 1 && grant == b.Current.Id && grant > 0 && sink.LastMotion.Id == grant &&
                a.Audio.Live && b.Audio.Live && !play.IsCompleted && !push.IsCompleted,
                "stalled first JPEG frame permits PCM, button release, fresh grant and pixel motion over parallel TLS channels");
            release.TrySetResult();
            await Until(() => Volatile.Read(ref frames) >= 3, ct);
            Verify(a.Current.Id == grant && b.Current.Id == grant, "viewer recovery preserves the current input grant");
        }
        finally
        {
            workers.Cancel();
            try { await Task.WhenAll(read, write, push, play); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }
}
