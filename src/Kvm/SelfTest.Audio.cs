using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckAudio()
    {
        var speakers = new SoundDevice("a", "Speakers", true);
        var headset = new SoundDevice("b", "Headset", false);
        SoundDevice[] after = [speakers with { Default = false }, headset with { Default = true }];
        Verify(SoundDevice.Resolve([headset, speakers], null) == speakers && SoundDevice.Resolve(after, null)?.Id == "b",
            "follow the actual Windows default even if enumeration order changes");
        Verify(SoundDevice.Resolve(after, "a")?.Id == "a" && SoundDevice.Resolve([headset], "a") == null &&
            SoundDevice.Resolve([headset], null) == null, "unplugged or unassigned output never selects an arbitrary device");
        short[] tone = new short[(Wasapi.ToneFrames + 480) * 2];
        Wasapi.Tone(tone, 0);
        Verify(tone.Max() == 2600 && tone.Min() == -2600 && tone[0] == 0 &&
            tone.Skip(2 * Wasapi.ToneFrames).All(s => s == 0) &&
            Enumerable.Range(0, Wasapi.ToneFrames).All(i => tone[2 * i] == tone[2 * i + 1]),
            "300 ms stereo output check fades into silence without playing on the test host");
        var muted = new AudioStream { Muted = true };
        var meterHeader = new byte[16];
        for (int i = 1; i <= 5; ++i)
        {
            BinaryPrimitives.WriteInt32BigEndian(meterHeader, i);
            muted.Accept(meterHeader, Enumerable.Repeat((byte)64, 960).ToArray(), AudioStream.Now);
        }
        short[] silent = new short[480];
        muted.Fill(silent);
        Verify(muted.Peak == 50 && silent.All(s => s == 0), "incoming level is independent of local mute and volume");
        Verify(Wasapi.UltaxAudioCheck() == 1, "native mono float 44.1 kHz, stereo PCM24 and silence to stereo PCM16");
        Verify(Wasapi.UltaxAudioOpen("", 1, out _) < 0, "no implicit capture endpoint");
        short[] empty = new short[480];
        Verify(Wasapi.UltaxAudioRead(0, empty, 240) < 0 && Wasapi.UltaxAudioSpace(0) < 0 &&
            Wasapi.UltaxAudioWrite(0, empty, 240) < 0 && Wasapi.UltaxAudioClose(0) == 0,
            "native WASAPI entry points reject closed devices");
        try
        {
            var outputs = Wasapi.List();
            Verify(outputs.All(item => item.Id.Length > 0 && item.Name.Length > 0), "render endpoint discovery without starting playback");
            if (outputs.Length == 0) Console.WriteLine("SKIP no render endpoint available");
            else
            {
                int probe = Wasapi.UltaxAudioProbe(outputs[0].Id);
                if (probe > 0) Verify(true, "device mix and shared output initialized without starting audio");
                else Console.WriteLine($"SKIP endpoint busy or unsupported (probe {probe})");
            }
        }
        catch (AudioFailure) { Console.WriteLine("SKIP audio device list unavailable on this machine"); }

        var queue = new Playout();
        short[] signal = Enumerable.Repeat((short)10000, 480).ToArray();
        short[] output = new short[480];
        for (int i = 0; i < 3; ++i) queue.Push(signal);
        queue.Render(output, 100);
        Verify(output.All(s => s == 0) && queue.Buffered == 720, "no playback before 20 ms");
        queue.Push(signal);
        queue.Render(output, 50);
        Verify(output[^1] == 5000, "remote volume scaling");
        queue.Render(output, 0);
        Verify(output[^1] == 0, "smooth mute");
        for (int i = 0; i < 50; ++i) queue.Push(signal);
        Verify(queue.Missed > 0 && queue.Buffered <= Playout.Capacity, "bounded 60 ms ring drops old audio");
        queue.Reset();
        queue.Render(output, 100);
        Verify(output.All(s => s == 0) && queue.Buffered == 0, "no queued content after reset");

        // Simulate independent audio clocks in both directions, without hardware.
        foreach (int drift in new[] { -1, 1 })
        {
            var paced = new Playout();
            for (int i = 0; i < 4; ++i) paced.Push(signal);
            short[] render = new short[482];
            for (int i = 0; i < 20000; ++i)
            {
                paced.Push(signal);
                paced.Render(render.AsSpan(0, (i % 10 == 0 ? 240 + drift : 240) * 2), 75);
            }
            Verify(paced.Missed == 0 && paced.Buffered is > 480 and < 1800, $"synthetic clock drift {drift * 417} ppm");
        }

        var stream = new AudioStream();
        byte[] pcm = new byte[960], header = new byte[16];
        void FrameAt(int id, long stamp, long arrival)
        {
            BinaryPrimitives.WriteInt32BigEndian(header, id);
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(8), stamp);
            stream.Accept(header, pcm, arrival);
        }
        FrameAt(1, 1000, 80);
        FrameAt(2, 1005, 220);
        Verify(stream.Drops == 1 && stream.BufferMs == 0, "late packet after transport stall discarded");
        FrameAt(3, 1150, 230);
        Verify(stream.BufferMs == 5, "fresh audio resumes after stall");
        bool rejected = false;
        try { FrameAt(3, 1150, 230); }
        catch (InvalidDataException) { rejected = true; }
        Verify(rejected, "duplicate audio frame rejected");
        FrameAt(4, 1160, 420);
        FrameAt(5, 1660, 920);
        FrameAt(6, 1665, 925);
        Verify(stream.BufferMs == 5, "latency baseline recovers after a sustained route change");

        using var member = new Link(false, new FakeInput());
        Verify(!member.ChooseAudio(AudioMode.Send), "no audio on unsupported protocol");
        member.EnableAudio(true);
        member.Receive(new(Op.Request, 1));
        Verify(!member.ChooseAudio(AudioMode.Send), "remote input cannot grant capture");
        member.Receive(new(Op.Release, 1));
        member.Receive(new(Op.AudioChoice, 1, (int)AudioMode.Send));
        Verify(!member.Audio.Live && member.ChooseAudio(AudioMode.Send) && !member.Audio.Live,
            "one-sided and matching send choices never form a loop");
        member.ChooseAudio(AudioMode.Listen);
        var grant = member.AudioToken(member.Audio);
        Verify(!grant.IsCancellationRequested && member.Audio.Live, "complementary endpoints permitted");
        member.Receive(new(Op.AudioChoice, 2, (int)AudioMode.Off));
        member.Receive(new(Op.AudioChoice, 3, (int)AudioMode.Send));
        Verify(grant.IsCancellationRequested && !member.Audio.Live && member.Audio.Local == AudioMode.Off,
            "new peer request cannot restore revoked permission");
        member.ChooseAudio(AudioMode.Listen);
        var live = member.AudioToken(member.Audio);
        member.Dispose();
        Verify(live.IsCancellationRequested, "control disconnect stops audio");
    }

    private static int TestPort()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        return ((IPEndPoint)server.LocalEndpoint).Port;
    }

    private static async Task CheckAudioNetwork(Link a, Link b, PairedConnection left, PairedConnection right, CancellationToken ct)
    {
        a.EnableAudio(true);
        b.EnableAudio(true);
        var local = IPAddress.Loopback;
        int port = TestPort();
        foreach (var sendFromA in new[] { false, true })
        {
            var sender = sendFromA ? a : b;
            var listener = sendFromA ? b : a;
            sender.ChooseAudio(AudioMode.Send);
            listener.ChooseAudio(AudioMode.Listen);
            await Until(() => a.Audio.Live && b.Audio.Live, ct);
            var sendToken = sender.AudioToken(sender.Audio);
            var receiveToken = listener.AudioToken(listener.Audio);
            var server = Pairing.OpenAudio(right, false, b.Audio, local, local, ct, port);
            var client = Pairing.OpenAudio(left, true, a.Audio, local, local, ct, port);
            await Task.WhenAll(server, client);
            using var ctl = client.Result;
            using var peer = server.Result;
            Verify(ctl.IsMutuallyAuthenticated && peer.IsMutuallyAuthenticated, "independent pinned audio TLS");
            var tx = new AudioStream();
            var rx = new AudioStream { Volume = 80 };
            var write = tx.Send(sendFromA ? ctl : peer, sendToken);
            var read = rx.Receive(sendFromA ? peer : ctl, receiveToken);
            short[] signal = Enumerable.Repeat((short)-10000, 480).ToArray();
            for (int i = 0; i < 6; ++i) tx.Enqueue(signal, AudioStream.Now);
            await Until(() => rx.BufferMs >= 20, ct);
            short[] output = new short[480];
            rx.Fill(output);
            Verify(output[^1] == -8000, sendFromA ? "synthetic audio A to B" : "synthetic audio B to A");
            if (sendFromA)
            {
                var video = CheckVideoNetwork(a, b, left, right, ct);
                while (!video.IsCompleted)
                {
                    tx.Enqueue(signal, AudioStream.Now);
                    await Task.Delay(10, ct);
                }
                await video;
                Verify(!sendToken.IsCancellationRequested && !receiveToken.IsCancellationRequested &&
                    !write.IsCompleted && !read.IsCompleted, "video start and stop preserve both audio workers");
            }
            a.Request();
            await Until(() => a.Active, ct);
            a.Return();
            await Until(() => !b.Active, ct);
            Verify(a.Audio.Live && b.Audio.Live && !sendToken.IsCancellationRequested, "KVM handoff preserves sound");
            listener.ChooseAudio(AudioMode.Off);
            await Until(() => !a.Audio.Live && !b.Audio.Live, ct);
            try { await Task.WhenAll(write, read).WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Verify(sendToken.IsCancellationRequested && receiveToken.IsCancellationRequested, "stop on either PC cancels stream");
            await Until(() => a.Audio.Peer == AudioMode.Off && b.Audio.Peer == AudioMode.Off, ct);
        }
        int mismatchPort = TestPort();
        a.Request();
        await Until(() => a.Active, ct);
        var role = new AudioRoute(AudioMode.Send, AudioMode.Listen, 1, 1);
        var other = new AudioRoute(AudioMode.Listen, AudioMode.Send, 1, 1);
        var trusted = Pairing.OpenAudio(right, false, role, local, local, ct, mismatchPort);
        var wrong = Pairing.OpenAudio(left with { PeerPin = new byte[32] }, true, other, local, local, ct, mismatchPort);
        try { await Task.WhenAll(wrong, trusted); }
        catch (Exception e) when (e is AuthenticationException or IOException) { }
        finally
        {
            if (wrong.IsCompletedSuccessfully) wrong.Result.Dispose();
            if (trusted.IsCompletedSuccessfully) trusted.Result.Dispose();
        }
        Verify(wrong.IsFaulted && trusted.IsFaulted && a.Active && b.Active, "wrong media certificate rejected independently of KVM");
        a.Return();
        await Until(() => !b.Active, ct);
    }
}
