using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace AirplayFox.Protocol;

/// <summary>
/// A minimal PTP (IEEE 1588) master clock for AirPlay 2 speakers that only sync to PTP, such as Samsung soundbars:
/// they accept an NTP session but then stall on the audio SETUP for ~32 s and answer 400. The speaker locks its
/// clock to ours from unicast Announce, Sync and Follow_Up messages, and may send Delay_Req, which we answer.
/// Message layouts and rates copy OwnTone's libairptp, which in turn copies what iOS sends.
/// The clock is the monotonic Stopwatch, the same clock <see cref="Audio.PacketPump"/> paces packets with.
/// </summary>
public sealed class PtpMaster : IDisposable
{
    public const int EventPort = 319;
    public const int GeneralPort = 320;

    private const byte MsgSync = 0x0, MsgDelayReq = 0x1, MsgFollowUp = 0x8, MsgDelayResp = 0x9, MsgAnnounce = 0xB, MsgSignaling = 0xC;
    private const ushort FlagTimescale = 1 << 3, FlagTwoStep = 1 << 9, FlagUnicast = 1 << 10;
    private const int HeaderLength = 34;
    private static readonly TimeSpan SyncInterval = TimeSpan.FromMilliseconds(125);
    private const int SyncsPerAnnounce = 8; // Announce and Signaling once a second

    /// <summary>"Non EUI-64" clock identity: 0xFFFF followed by 6 random bytes, fixed for this run of the app.</summary>
    public static readonly ulong ClockId = 0xFFFF_0000_0000_0000UL | (ulong)Random.Shared.NextInt64(1L << 48);

    /// <summary>Our PTP time in nanoseconds (monotonic, arbitrary origin).</summary>
    public static long NowNs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

    private readonly UdpClient _event;
    private readonly UdpClient _general;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<byte> _seenTypes = new();
    private readonly Dictionary<byte, int> _received = new(); // guarded by _seenTypes
    private IPAddress? _peer;
    private ushort _syncSeq, _announceSeq, _signalingSeq;

    public long DelayRequestsAnswered;

    private PtpMaster(UdpClient eventSocket, UdpClient generalSocket)
    {
        _event = eventSocket;
        _general = generalSocket;
    }

    /// <summary>Takes UDP ports 319 and 320 (PTP's fixed ports, which the speaker sends to) on the local address.</summary>
    public static PtpMaster Bind(string localIp)
    {
        var ip = IPAddress.Parse(localIp);
        UdpClient? ev = null;
        try
        {
            ev = new UdpClient(new IPEndPoint(ip, EventPort));
            var gen = new UdpClient(new IPEndPoint(ip, GeneralPort));
            return new PtpMaster(ev, gen);
        }
        catch (SocketException ex)
        {
            ev?.Dispose();
            throw new InvalidOperationException($"this speaker needs PTP timing, which uses UDP ports {EventPort} and {GeneralPort}, but they can't be opened (another PTP program running?): {ex.Message}", ex);
        }
    }

    /// <summary>Starts sending to the speaker and answering it.</summary>
    public void Start(IPAddress peer)
    {
        _peer = peer;
        var ct = _cts.Token;
        _ = Task.Run(() => SendLoop(ct));
        _ = Task.Run(() => ReceiveLoop(_event, ct));
        _ = Task.Run(() => ReceiveLoop(_general, ct));
        Log.Debug($"ptp: master clock {ClockId:X16} sending to {peer}");
    }

    private async Task SendLoop(CancellationToken ct)
    {
        var peerEvent = new IPEndPoint(_peer!, EventPort);
        var peerGeneral = new IPEndPoint(_peer!, GeneralPort);
        for (var i = 0; !ct.IsCancellationRequested; i++)
        {
            try
            {
                if (i % SyncsPerAnnounce == 0)
                {
                    await _general.SendAsync(BuildAnnounce(_announceSeq++), peerGeneral, ct);
                    await _general.SendAsync(BuildSignaling(_signalingSeq++), peerGeneral, ct);
                }
                // Two-step: Sync carries no time; the Follow_Up says when the Sync actually left.
                var seq = _syncSeq++;
                await _event.SendAsync(BuildSync(seq), peerEvent, ct);
                var sentAt = NowNs();
                await _general.SendAsync(BuildFollowUp(seq, sentAt), peerGeneral, ct);
                await Task.Delay(SyncInterval, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) { Log.Debug($"ptp: send failed: {ex.Message}"); await Task.Delay(SyncInterval, ct).ContinueWith(_ => { }); }
        }
    }

    private async Task ReceiveLoop(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try { result = await socket.ReceiveAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; } // e.g. ICMP port unreachable surfacing as WSAECONNRESET

            var data = result.Buffer;
            if (data.Length < HeaderLength) continue;
            var receivedAt = NowNs();
            var type = (byte)(data[0] & 0x0F);
            bool first;
            lock (_seenTypes)
            {
                first = _seenTypes.Add(type);
                _received[type] = _received.GetValueOrDefault(type) + 1;
            }
            if (first) Log.Debug($"ptp: first message type 0x{type:X} from {result.RemoteEndPoint}");
            if (type == MsgAnnounce && data.Length >= HeaderLength + 30) LogAnnounce(data);
            if (type == MsgFollowUp && first && data.Length >= HeaderLength + 10)
                Log.Debug($"ptp: speaker's clock {ReadTimestampNs(data.AsSpan(HeaderLength)) / 1e9:F3} s, ours {receivedAt / 1e9:F3} s");
            if (type != MsgDelayReq) continue;

            try
            {
                await _general.SendAsync(BuildDelayResp(data, receivedAt), new IPEndPoint(result.RemoteEndPoint.Address, GeneralPort), ct);
                DelayRequestsAnswered++;
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    private string? _lastAnnounce;

    /// <summary>Logs who the speaker thinks the best clock is, whenever that changes.</summary>
    private void LogAnnounce(byte[] data)
    {
        var body = data.AsSpan(HeaderLength + 10);
        var source = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(20));
        var gm = BinaryPrimitives.ReadUInt64BigEndian(body[9..]);
        var text = $"source {source:X16} gm {gm:X16}{(gm == ClockId ? " (us)" : "")} priority1 {body[3]} class {body[4]} " +
                   $"accuracy 0x{body[5]:X2} variance 0x{BinaryPrimitives.ReadUInt16BigEndian(body[6..]):X4} priority2 {body[8]} " +
                   $"steps {BinaryPrimitives.ReadUInt16BigEndian(body[17..])} timeSource 0x{body[19]:X2} flags 0x{BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6)):X4}";
        if (text == _lastAnnounce) return;
        _lastAnnounce = text;
        Log.Debug($"ptp: speaker announces {text}");
    }

    private static long ReadTimestampNs(ReadOnlySpan<byte> b) =>
        (long)(((ulong)BinaryPrimitives.ReadUInt16BigEndian(b) << 32 | BinaryPrimitives.ReadUInt32BigEndian(b[2..])) * 1_000_000_000UL)
        + BinaryPrimitives.ReadUInt32BigEndian(b[6..]);

    public static byte[] BuildSync(ushort seq)
    {
        var b = new byte[HeaderLength + 10]; // originTimestamp stays zero
        WriteHeader(b, MsgSync, FlagUnicast | FlagTimescale | FlagTwoStep, seq, 0, -3);
        return b;
    }

    public static byte[] BuildFollowUp(ushort seq, long preciseOriginNs)
    {
        var b = new byte[HeaderLength + 10 + 32 + 20];
        WriteHeader(b, MsgFollowUp, FlagUnicast | FlagTimescale, seq, 0, -3);
        WriteTimestamp(b.AsSpan(HeaderLength), preciseOriginNs);
        var tlv = b.AsSpan(HeaderLength + 10);
        WriteOrgTlv(tlv, 28, [0x00, 0x80, 0xC2], [0x00, 0x00, 0x01]); // IEEE 802.1 Follow_Up information, all zero
        var apple = tlv[32..];
        WriteOrgTlv(apple, 16, [0x00, 0x0D, 0x93], [0x00, 0x00, 0x04]); // Apple: clock ID
        BinaryPrimitives.WriteUInt64BigEndian(apple[10..], ClockId);
        return b;
    }

    public static byte[] BuildAnnounce(ushort seq)
    {
        var b = new byte[HeaderLength + 42];
        WriteHeader(b, MsgAnnounce, FlagUnicast | FlagTimescale, seq, 0, 0);
        var body = b.AsSpan(HeaderLength + 10);           // after the zero originTimestamp
        // currentUtcOffset (2) and reserved (1) stay zero
        body[3] = 128;                                     // grandmasterPriority1
        BinaryPrimitives.WriteUInt32BigEndian(body[4..], 0x0621_436A); // clock class 6, accuracy 0x21, variance 0x436A
        body[8] = 128;                                     // grandmasterPriority2
        BinaryPrimitives.WriteUInt64BigEndian(body[9..], ClockId); // grandmasterIdentity
        // stepsRemoved (2) stays zero
        body[19] = 0x20;                                   // timeSource: GPS, as iOS says
        BinaryPrimitives.WriteUInt16BigEndian(body[20..], 0x0008); // path trace TLV: our clock ID
        BinaryPrimitives.WriteUInt16BigEndian(body[22..], 8);
        BinaryPrimitives.WriteUInt64BigEndian(body[24..], ClockId);
        return b;
    }

    public static byte[] BuildSignaling(ushort seq)
    {
        var b = new byte[HeaderLength + 10 + 26 + 36];
        WriteHeader(b, MsgSignaling, FlagUnicast | FlagTimescale, seq, 0x05, -128);
        var tlv = b.AsSpan(HeaderLength + 10);             // after the zero targetPortIdentity
        WriteOrgTlv(tlv, 22, [0x00, 0x0D, 0x93], [0x00, 0x00, 0x01]);
        tlv[12] = 0x03; tlv[13] = 0x01;                    // value 00 00 03 01, meaning unknown (copied from iOS)
        var second = tlv[26..];
        WriteOrgTlv(second, 32, [0x00, 0x0D, 0x93], [0x00, 0x00, 0x05]);
        second[12] = 0x03; second[13] = 0x01;
        return b;
    }

    /// <summary>Answer to a Delay_Req: when we got it, echoing its sequence number and sender.</summary>
    public static byte[] BuildDelayResp(ReadOnlySpan<byte> request, long receivedNs)
    {
        var b = new byte[HeaderLength + 10 + 10];
        var seq = BinaryPrimitives.ReadUInt16BigEndian(request[30..]);
        WriteHeader(b, MsgDelayResp, FlagUnicast | FlagTimescale | FlagTwoStep, seq, 0, -3);
        WriteTimestamp(b.AsSpan(HeaderLength), receivedNs);
        request.Slice(20, 10).CopyTo(b.AsSpan(HeaderLength + 10)); // requestingPortIdentity
        return b;
    }

    private static void WriteHeader(Span<byte> b, byte type, int flags, ushort seq, byte control, sbyte logInterval)
    {
        b[0] = (byte)(type | 0x10);                        // transportSpecific 1, which nqptp expects
        b[1] = 0x02;                                       // PTP version 2
        BinaryPrimitives.WriteUInt16BigEndian(b[2..], (ushort)b.Length);
        // domainNumber 0, reserved, correctionField and reserved stay zero
        BinaryPrimitives.WriteUInt16BigEndian(b[6..], (ushort)flags);
        BinaryPrimitives.WriteUInt64BigEndian(b[20..], ClockId); // sourcePortIdentity: clock ID + port 0x8005 as iOS
        b[28] = 0x80;
        b[29] = 0x05;
        BinaryPrimitives.WriteUInt16BigEndian(b[30..], seq);
        b[32] = control;
        b[33] = (byte)logInterval;
    }

    private static void WriteTimestamp(Span<byte> b, long ns)
    {
        var seconds = (ulong)(ns / 1_000_000_000);
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)(seconds >> 32));
        BinaryPrimitives.WriteUInt32BigEndian(b[2..], (uint)seconds);
        BinaryPrimitives.WriteUInt32BigEndian(b[6..], (uint)(ns % 1_000_000_000));
    }

    /// <summary>Organization extension TLV (type 3): org code and subtype, rest of the value zero.</summary>
    private static void WriteOrgTlv(Span<byte> b, int valueLength, ReadOnlySpan<byte> org, ReadOnlySpan<byte> subtype)
    {
        BinaryPrimitives.WriteUInt16BigEndian(b, 0x0003);
        BinaryPrimitives.WriteUInt16BigEndian(b[2..], (ushort)valueLength);
        org.CopyTo(b[4..]);
        subtype.CopyTo(b[7..]);
    }

    public void Dispose()
    {
        lock (_seenTypes)
            if (_received.Count > 0)
                Log.Debug($"ptp: received {string.Join(", ", _received.OrderBy(kv => kv.Key).Select(kv => $"0x{kv.Key:X}={kv.Value}"))}; answered {DelayRequestsAnswered} Delay_Req");
        _cts.Cancel();
        _event.Dispose();
        _general.Dispose();
        _cts.Dispose();
    }
}
