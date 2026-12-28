using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SendAlerts.Services;

/// <summary>
/// Reads one complete message from a pipe stream
/// </summary>
public static class PipeMessageReader
{
    private const int BufferSize = 4096;

    /// <summary>
    /// Read until the client closes its end, then decode the bytes as UTF-8.
    /// Returns an empty string when the message exceeds maxBytes. If no data arrives within
    /// idleTimeout, the bytes received so far are used.
    /// </summary>
    public static async Task<string> ReadAsync(Stream stream, int maxBytes, TimeSpan idleTimeout, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        using var received = new MemoryStream();
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            while (true)
            {
                idleCts.CancelAfter(idleTimeout);
                var bytesRead = await stream.ReadAsync(buffer, idleCts.Token);
                if (bytesRead == 0) break;

                if (received.Length + bytesRead > maxBytes)
                {
                    Log.Warning("[PipeMessageReader] Message exceeds maximum size of {MaxSize} bytes, discarding", maxBytes);
                    return string.Empty;
                }

                received.Write(buffer, 0, bytesRead);
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                Log.Warning("[PipeMessageReader] Client sent no data for {Seconds} seconds without closing the pipe, processing {Bytes} bytes received",
                    idleTimeout.TotalSeconds, received.Length);
            }
        }

        // Decode once at the end: a multi-byte character can be split across two reads.
        return Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length).TrimStart('\uFEFF').Trim();
    }
}
