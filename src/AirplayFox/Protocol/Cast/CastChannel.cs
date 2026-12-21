using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace AirplayFox.Protocol.Cast;

/// <summary>One Cast v2 protocol message (the CastMessage protobuf), always with a UTF-8 JSON payload.</summary>
public sealed record CastMessage(string SourceId, string DestinationId, string Namespace, string Payload)
{
    // CastMessage fields: 1 protocol_version (enum, 0 = CASTV2_1_0), 2 source_id, 3 destination_id, 4 namespace,
    // 5 payload_type (enum, 0 = STRING), 6 payload_utf8, 7 payload_binary.
    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        WriteVarintField(ms, 1, 0);
        WriteStringField(ms, 2, SourceId);
        WriteStringField(ms, 3, DestinationId);
        WriteStringField(ms, 4, Namespace);
        WriteVarintField(ms, 5, 0);
        WriteStringField(ms, 6, Payload);
        return ms.ToArray();
    }

    public static CastMessage Decode(ReadOnlySpan<byte> data)
    {
        string source = "", destination = "", ns = "", payload = "";
        var pos = 0;
        while (pos < data.Length)
        {
            var key = ReadVarint(data, ref pos);
            var field = (int)(key >> 3);
            switch ((int)(key & 7))
            {
                case 0: ReadVarint(data, ref pos); break;
                case 1: pos += 8; break;
                case 5: pos += 4; break;
                case 2:
                    var length = (int)ReadVarint(data, ref pos);
                    if (length < 0 || pos + length > data.Length) throw new InvalidDataException("cast message field runs past the end");
                    var text = field is 2 or 3 or 4 or 6 ? Encoding.UTF8.GetString(data.Slice(pos, length)) : null;
                    if (field == 2) source = text!;
                    else if (field == 3) destination = text!;
                    else if (field == 4) ns = text!;
                    else if (field == 6) payload = text!;
                    pos += length;
                    break;
                default: throw new InvalidDataException($"cast message has unknown wire type {key & 7}");
            }
        }
        return new CastMessage(source, destination, ns, payload);
    }

    private static void WriteVarintField(Stream s, int field, ulong value)
    {
        WriteVarint(s, (ulong)(field << 3));
        WriteVarint(s, value);
    }

    private static void WriteStringField(Stream s, int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarint(s, (ulong)(field << 3 | 2));
        WriteVarint(s, (ulong)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (pos >= data.Length) throw new InvalidDataException("cast message ends inside a number");
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
        }
        throw new InvalidDataException("cast message number is too long");
    }
}

/// <summary>
/// The TLS connection to a Cast device (port 8009): length-prefixed CastMessages both ways. Cast devices present
/// self-signed certificates that no client can check, so the certificate is accepted as is, as every Cast sender does.
/// Answers the device's heartbeat PINGs itself.
/// </summary>
public sealed class CastChannel : IDisposable
{
    public const string HeartbeatNamespace = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const int MaxMessageBytes = 64 * 1024;

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _closed;

    /// <summary>Our address as the device sees it (as IPv4 when the dual-mode socket reports ::ffff:a.b.c.d).</summary>
    public IPAddress LocalAddress
    {
        get
        {
            var address = ((IPEndPoint)_tcp.Client.LocalEndPoint!).Address;
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }
    }
    public event Action<CastMessage>? MessageReceived;
    /// <summary>Raised once when the connection ends, with the reason.</summary>
    public event Action<string>? Closed;

    private CastChannel(TcpClient tcp, SslStream ssl)
    {
        _tcp = tcp;
        _ssl = ssl;
    }

    public static async Task<CastChannel> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await tcp.ConnectAsync(address, port, timeout.Token);
            }
            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = address.ToString() }, ct);
            var channel = new CastChannel(tcp, ssl);
            _ = Task.Run(channel.ReadLoop);
            return channel;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task SendAsync(CastMessage message)
    {
        var body = message.Encode();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        await _writeGate.WaitAsync(_cts.Token);
        try { await _ssl.WriteAsync(frame, _cts.Token); }
        finally { _writeGate.Release(); }
    }

    private async Task ReadLoop()
    {
        var header = new byte[4];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _ssl.ReadExactlyAsync(header, _cts.Token);
                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length > MaxMessageBytes) throw new InvalidDataException($"cast message of {length} bytes is too big");
                var body = new byte[length];
                await _ssl.ReadExactlyAsync(body, _cts.Token);
                var message = CastMessage.Decode(body);

                if (message.Namespace == HeartbeatNamespace && message.Payload.Contains("\"PING\""))
                {
                    await SendAsync(new CastMessage(message.DestinationId, message.SourceId, HeartbeatNamespace, "{\"type\":\"PONG\"}"));
                    continue;
                }
                MessageReceived?.Invoke(message);
            }
        }
        catch (OperationCanceledException) { Close("closed"); }
        catch (EndOfStreamException) { Close("the device closed the connection"); }
        catch (Exception ex) { Close(ex.Message); }
    }

    private void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(reason);
    }

    public void Dispose()
    {
        Close("closed");
        _cts.Cancel();
        _ssl.Dispose();
        _tcp.Dispose();
    }
}
