using System.Buffers.Binary;
using System.Net.Sockets;

namespace CaddyManager.Core;

/// <summary>
/// Asks a FastCGI server whether it is there: an FCGI_GET_VALUES request, which runs no script and which php-cgi and PHP-FPM
/// answer at once (FastCGI specification, section 4.1: management records).
/// </summary>
public static class FastCgiProbe
{
    private const byte Version = 1, GetValues = 9, GetValuesResult = 10, UnknownType = 11;

    /// <summary>Null when the server answered; otherwise what is wrong, as the end of a sentence ("PHP at x …").</summary>
    public static async Task<string?> CheckAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var connected = false;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token);
            connected = true;
            await using var stream = tcp.GetStream();
            byte[] name = "FCGI_MPXS_CONNS"u8.ToArray();
            var record = new byte[8 + 2 + name.Length];
            (record[0], record[1]) = (Version, GetValues);
            BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(4), (ushort)(2 + name.Length));
            record[8] = (byte)name.Length; // value length 0 follows
            name.CopyTo(record, 10);
            await stream.WriteAsync(record, cts.Token);
            var header = new byte[8];
            await stream.ReadExactlyAsync(header, cts.Token);
            return header[0] == Version && header[1] is GetValuesResult or UnknownType ? null : "answers, but not with the FastCGI protocol. Check the port";
        }
        catch (EndOfStreamException)
        {
            return "closed the connection without an answer. Check that it is a FastCGI server (php-cgi -b)";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // php-cgi serves one connection at a time: while it runs a script, others wait.
            return connected ? "accepted the connection but did not answer in time. It may be busy, or not a FastCGI server" : "did not answer in time";
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return "cannot be reached: " + ex.Message.TrimEnd('.');
        }
    }

    /// <summary>"host:port" or "[v6]:port" → parts.</summary>
    public static bool TryParseAddress(string? address, out string host, out int port)
    {
        (host, port) = ("", 0);
        var a = (address ?? "").Trim();
        var i = a.LastIndexOf(':');
        if (i <= 0 || !int.TryParse(a[(i + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) return false;
        host = a[..i];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        else if (host.Contains(':')) return false;
        return host.Length > 0;
    }
}
