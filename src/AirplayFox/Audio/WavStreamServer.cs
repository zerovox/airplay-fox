using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using AirplayFox.Protocol;

namespace AirplayFox.Audio;

/// <summary>
/// A tiny HTTP server that hands out the live capture as an endless WAV file (44.1 kHz, 16-bit stereo), for Cast
/// devices, which pull their audio from a URL rather than taking it pushed. Each client gets a WAV header and then
/// audio from the moment it connected. A client that reads slower than real time loses its oldest audio rather than
/// growing a backlog. The URL carries a random path so other devices on the network can't guess it.
/// </summary>
public sealed class WavStreamServer : IDisposable
{
    private const int ClientBacklogPackets = 256; // ~2 s
    private const int MaxRequestBytes = 8192;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Channel<byte[]>> _clients = new();
    private readonly string _path = $"/airplayfox-{Guid.NewGuid():N}.wav";

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int ClientCount { get { lock (_clients) return _clients.Count; } }
    /// <summary>Whether any client has started streaming since the server started.</summary>
    public bool EverStreamed { get; private set; }

    public const int DefaultPort = 50080;

    /// <param name="port">TCP port to serve on, fixed so a firewall or router rule can allow just it; 0 = any free
    /// port. If the port is taken (after a short retry, in case our previous session is still letting go of it) the
    /// server falls back to a free port and logs a warning, so audio can still work where nothing filters ports.</param>
    public WavStreamServer(int port = DefaultPort)
    {
        _listener = Listen(port);
        _ = Task.Run(AcceptLoop);
    }

    private static TcpListener Listen(int port)
    {
        for (var attempt = 1; ; attempt++)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException ex) when (port != 0 && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                if (attempt < 5) { Thread.Sleep(300); continue; }
                Log.Warn($"cast stream: TCP port {port} is in use by another program, using a random port instead " +
                         "(a firewall rule for that port won't match; change CastStreamPort in settings.json)");
                port = 0;
            }
        }
    }

    public string UrlFor(IPAddress local) => $"http://{local}:{Port}{_path}";

    /// <summary>One packet from <see cref="PacketPump"/> (big-endian on its wire), sent on as WAV's little-endian.</summary>
    public void WriteWire(ReadOnlySpan<byte> bigEndianPcm)
    {
        lock (_clients)
        {
            if (_clients.Count == 0) return;
            var le = new byte[bigEndianPcm.Length];
            PacketPump.ToWire(bigEndianPcm, le); // the byte swap is its own inverse
            foreach (var c in _clients) c.Writer.TryWrite(le);
        }
    }

    /// <summary>The 44-byte header of a WAV file with no known end: both sizes are set to the maximum.</summary>
    public static byte[] WavHeader()
    {
        var h = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), uint.MaxValue);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), RaopAudioContext.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), RaopAudioContext.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), RaopAudioContext.SampleRate * RaopAudioContext.FrameSize);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), RaopAudioContext.FrameSize);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), RaopAudioContext.BytesPerChannel * 8);
        Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), uint.MaxValue);
        return h;
    }

    /// <summary>"GET /path HTTP/1.1" -> (GET, /path); null if the request line is malformed.</summary>
    public static (string Method, string Path)? ParseRequestLine(string line)
    {
        var parts = line.Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal)) return null;
        var path = parts[1];
        var query = path.IndexOf('?');
        return (parts[0], query >= 0 ? path[..query] : path);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        var remote = client.Client.RemoteEndPoint;
        Channel<byte[]>? channel = null;
        try
        {
            using var _ = client;
            client.NoDelay = true;
            var stream = client.GetStream();
            var request = await ReadRequestHead(stream);
            var parsed = request is null ? null : ParseRequestLine(request.Split("\r\n")[0]);
            Log.Debug($"cast stream: {remote} asked {(request is null ? "(nothing)" : request.Split("\r\n")[0].Replace(_path, "/<stream>"))}");
            if (parsed is not { } p || p.Path != _path || p.Method is not ("GET" or "HEAD"))
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _cts.Token);
                return;
            }

            var head = "HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nCache-Control: no-cache, no-store\r\n" +
                       "Access-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
            if (p.Method == "HEAD") return;

            channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ClientBacklogPackets)
                { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            lock (_clients) _clients.Add(channel);
            EverStreamed = true;
            Log.Debug($"cast stream: {remote} connected");
            await stream.WriteAsync(WavHeader(), _cts.Token);
            await foreach (var packet in channel.Reader.ReadAllAsync(_cts.Token))
                await stream.WriteAsync(packet, _cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
        finally
        {
            if (channel != null)
            {
                lock (_clients) _clients.Remove(channel);
                Log.Debug($"cast stream: {remote} disconnected");
            }
        }
    }

    private async Task<string?> ReadRequestHead(NetworkStream stream)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[MaxRequestBytes];
        var count = 0;
        while (count < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(count), timeout.Token);
            if (n == 0) return null;
            count += n;
            var text = Encoding.ASCII.GetString(buffer, 0, count);
            if (text.Contains("\r\n\r\n")) return text;
        }
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_clients)
            foreach (var c in _clients) c.Writer.TryComplete();
        _cts.Dispose();
    }
}
