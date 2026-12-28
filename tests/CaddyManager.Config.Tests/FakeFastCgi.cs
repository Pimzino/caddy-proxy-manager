using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CaddyManager.Config.Tests;

/// <summary>
/// A FastCGI server (responder role) that "runs" every script it is asked for: it reports the CGI variables and the request
/// body, one "NAME=value" per line. Enough of https://fastcgi-archives.github.io/FastCGI_Specification.html for Caddy.
/// </summary>
public sealed class FakeFastCgi : IDisposable
{
    public sealed record Request(Dictionary<string, string> Params, string Body);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public string Address => $"127.0.0.1:{Port}";
    public ConcurrentQueue<Request> Seen { get; } = new();
    /// <summary>Response headers and body; default: the variables.</summary>
    public Func<Request, string>? Respond { get; set; }
    public string? Stderr { get; set; }
    public TimeSpan Delay { get; set; }

    public FakeFastCgi(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var c = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(async () =>
                {
                    using (c)
                        try { await ServeAsync(c.GetStream()); }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
                });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(NetworkStream s)
    {
        using var parameters = new MemoryStream();
        using var stdin = new MemoryStream();
        var header = new byte[8];
        while (true)
        {
            await s.ReadExactlyAsync(header, _stop.Token);
            var content = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4))];
            await s.ReadExactlyAsync(content, _stop.Token);
            await s.ReadExactlyAsync(new byte[header[6]], _stop.Token);
            switch (header[1])
            {
                case 9: // FCGI_GET_VALUES
                    await WriteAsync(s, 10, 0, "\x0f\x01FCGI_MPXS_CONNS0"u8.ToArray());
                    return;
                case 4: parameters.Write(content); break;
                case 5 when content.Length > 0: stdin.Write(content); break;
                case 5:
                    var request = new Request(Parse(parameters.ToArray()), Encoding.UTF8.GetString(stdin.ToArray()));
                    Seen.Enqueue(request);
                    if (Delay > TimeSpan.Zero) await Task.Delay(Delay, _stop.Token);
                    if (Stderr is not null) await WriteAsync(s, 7, header[3], Encoding.UTF8.GetBytes(Stderr));
                    var body = Respond?.Invoke(request) ?? "Content-Type: text/plain\r\n\r\n" + string.Join("\n", request.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}")) + "\nBODY=" + request.Body;
                    foreach (var chunk in Encoding.UTF8.GetBytes(body).Chunk(60000)) await WriteAsync(s, 6, header[3], chunk);
                    await WriteAsync(s, 6, header[3], []);
                    await WriteAsync(s, 3, header[3], new byte[8]);
                    return;
            }
        }
    }

    private static async Task WriteAsync(NetworkStream s, byte type, byte id, byte[] content)
    {
        var record = new byte[8 + content.Length];
        (record[0], record[1], record[3]) = (1, type, id);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(4), (ushort)content.Length);
        content.CopyTo(record, 8);
        await s.WriteAsync(record);
    }

    private static Dictionary<string, string> Parse(byte[] data)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        int Length() => data[i] < 128 ? data[i++] : (int)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((i += 4) - 4)) & 0x7fffffff);
        while (i < data.Length)
        {
            var (n, v) = (Length(), Length());
            map[Encoding.UTF8.GetString(data, i, n)] = Encoding.UTF8.GetString(data, i + n, v);
            i += n + v;
        }
        return map;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
