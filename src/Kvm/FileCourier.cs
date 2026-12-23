using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Ultax;

internal sealed record ParcelResult(ParcelError Error, FileBatch? Batch = null);

internal sealed class FileCourier(PairedConnection pair, Link session, IPAddress local, IPAddress peer, FileInbox inbox)
{
    internal async Task<ParcelResult> Run(ParcelJob job, FileSource[]? sources,
        Action<ParcelMeter>? observe = null, int port = Pairing.FilePort)
    {
        var error = ParcelError.Connection;
        FileBatch? batch = null;
        void Update(ParcelMeter value)
        {
            job.Meter = value;
            observe?.Invoke(value);
        }

        try
        {
            var ct = job.Stop.Token;
            ct.ThrowIfCancellationRequested();
            await using var channel = await Pairing.OpenFiles(pair, session, job, local, peer, ct, port);
            if (job.Sending)
                await FilePipe.Send(channel, sources ?? throw new InvalidDataException(), Update, ct);
            else
                batch = await FilePipe.Receive(channel, inbox, job.Limit, Update, ct);
            error = ParcelError.None;
        }
        catch (ParcelException ex) { error = ex.Reason; }
        catch (OperationCanceledException) { error = ParcelError.Timeout; }
        catch (Exception ex) when (ex is ChannelPortError or SocketException) { error = ParcelError.Port; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        { error = job.Sending ? ParcelError.Changed : ParcelError.Storage; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 112 or 39) { error = ParcelError.Space; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or NotSupportedException or ArgumentException ||
            ex is IOException and not EndOfStreamException && ex.InnerException is not SocketException)
        { error = ParcelError.Storage; }
        catch (Exception ex) when (ex is IOException or AuthenticationException or CryptographicException or InvalidOperationException)
        { error = ParcelError.Connection; }
        finally { session.EndParcel(job, error); }
        return new(batch == null && job.Error != ParcelError.None ? job.Error : error, batch);
    }
}
