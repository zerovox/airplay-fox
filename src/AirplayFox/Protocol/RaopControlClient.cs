using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AirplayFox.Protocol;

/// <summary>
/// Sends the periodic SyncPacket that lets the receiver lock its playback
/// clock to ours (~1/sec), and services the receiver's retransmit requests
/// for RTP audio packets lost in transit. Mirrors pyatv's ControlClient.
/// </summary>
public sealed class RaopControlClient : IDisposable
{
    private readonly UdpClient _udp;
    private RaopAudioContext? _context;
    private RaopAudioSender? _sender;
    private IPEndPoint? _remote;
    private readonly CancellationTokenSource _cts = new();

    public long RetransmitRequests;
    public long RetransmitPacketsRequested;
    public long RetransmitPacketsSent;
    public long RetransmitPacketsMissed;
    /// <summary>Longest single request for consecutive lost packets (a burst of loss, not scattered drops).</summary>
    public int MaxRetransmitRun;

    /// <summary>Binds the local control socket immediately so its port can be
    /// included in the audio-stream SETUP request; call Start() once the
    /// receiver's control port is known from the SETUP response.</summary>
    public RaopControlClient(string localIp) => _udp = new UdpClient(new IPEndPoint(IPAddress.Parse(localIp), 0));

    /// <summary>Set for speakers on PTP timing (see <see cref="PtpMaster"/>): sync packets then tie RTP time to
    /// that clock (type 0xD7) instead of NTP time (0xD4).</summary>
    public ulong? PtpClockId { get; init; }

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public void Start(string remoteIp, int remoteControlPort, RaopAudioContext context, RaopAudioSender sender)
    {
        _context = context;
        _sender = sender;
        _remote = new IPEndPoint(IPAddress.Parse(remoteIp), remoteControlPort);
        _ = Task.Run(() => PtpClockId is { } clockId ? PtpSyncLoop(clockId, _cts.Token) : SyncLoop(_cts.Token));
        _ = Task.Run(() => ReceiveLoop(_cts.Token));
    }

    /// <summary>Handles retransmit requests (marker 0x55): the receiver asks for a
    /// run of RTP audio seqnos it never got (real Wi-Fi packet loss - without this,
    /// every lost packet is a permanent click with no recovery). Mirrors pyatv's
    /// ControlClient.datagram_received / _retransmit_lost_packets exactly, including
    /// its from-scratch response framing (0x80 0xD6 + original seqno + original packet).</summary>
    private async Task ReceiveLoop(CancellationToken ct)
    {
        var sender = _sender!;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try { result = await _udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            var data = result.Buffer;
            if (data.Length < 8) continue;
            var actualType = (byte)(data[1] & 0x7F);
            if (actualType != 0x55) continue;

            var lostSeqno = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
            var lostPackets = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6, 2));
            RetransmitRequests++;
            RetransmitPacketsRequested += lostPackets;
            if (lostPackets > MaxRetransmitRun) MaxRetransmitRun = lostPackets;

            for (var i = 0; i < lostPackets; i++)
            {
                var seqno = (ushort)(lostSeqno + i);
                if (!sender.TryGetBacklogPacket(seqno, out var packet)) { RetransmitPacketsMissed++; continue; }

                var resp = new byte[4 + packet.Length];
                resp[0] = 0x80;
                resp[1] = 0xD6;
                resp[2] = packet[2]; // original seqno, copied straight from the packet header
                resp[3] = packet[3];
                Buffer.BlockCopy(packet, 0, resp, 4, packet.Length);

                try { await _udp.SendAsync(resp, result.RemoteEndPoint, ct); RetransmitPacketsSent++; }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task SyncLoop(CancellationToken ct)
    {
        var context = _context!;
        var remote = _remote!;
        var firstPacket = true;

        // "last sync" time is deliberately a stale snapshot taken before the
        // previous iteration's sleep - NOT recomputed fresh each time. It
        // represents when the last sync happened, distinct from "now" (the
        // fresh rtptime below). Collapsing the two to the same instant (an
        // earlier bug here) gave the receiver two timestamps ~0 apart every
        // packet, which it apparently read as a clock-rate anomaly and
        // audibly corrected for - a click roughly once per second, matching
        // this loop's cadence exactly. Mirrors pyatv's ControlClient._sync_task.
        var lastSyncTime = Ntp.FromTimestamp(context.HeadTs, RaopAudioContext.SampleRate);

        while (!ct.IsCancellationRequested)
        {
            var (sec, frac) = Ntp.ToParts(lastSyncTime);

            var packet = new byte[20];
            packet[0] = (byte)(firstPacket ? 0x90 : 0x80);
            packet[1] = 0xD4;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0007);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), (uint)(context.RtpTime - context.Latency));
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), sec);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), frac);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), (uint)context.RtpTime);
            firstPacket = false;

            try { await _udp.SendAsync(packet, remote, ct); }
            catch (OperationCanceledException) { break; }

            try { await Task.Delay(1000, ct); }
            catch (OperationCanceledException) { break; }

            lastSyncTime = Ntp.FromTimestamp(context.HeadTs, RaopAudioContext.SampleRate);
        }
    }

    private const long PtpRebaseNs = 50_000_000;

    /// <summary>PTP flavour of the sync loop. Packet n of the stream (RTP time n + latency) leaves at t0 + n/rate on
    /// the pump's Stopwatch schedule and should play at t0 + (n + latency)/rate, so "RTP time r plays at t0 + r/rate"
    /// and each sync packet says exactly that. t0 is measured once the pump is running and only moved if the pump
    /// falls behind its schedule (a stall), so the speaker sees one steady timeline instead of 8 ms of jitter.</summary>
    private async Task PtpSyncLoop(ulong clockId, CancellationToken ct)
    {
        var context = _context!;
        var remote = _remote!;
        long? t0 = null;
        var pumpRunning = false;
        var first = true;
        var nextPeriodic = 0L;
        var lastSent = -1L;

        while (!ct.IsCancellationRequested)
        {
            var sent = context.HeadTs - context.StartTs;
            var now = PtpMaster.NowNs();
            var estimate = now - FramesToNs(sent);
            var send = false;
            if (t0 is null) { t0 = estimate; send = true; }
            else if (sent > 0 && !pumpRunning) { pumpRunning = true; t0 = estimate; send = true; }
            // Only while packets are flowing: when the pump stops (shutdown) the estimate drifts, and that's not a stall.
            else if (sent != lastSent && Math.Abs(estimate - t0.Value) > PtpRebaseNs)
            {
                Log.Debug($"ptp sync: timeline moved {(estimate - t0.Value) / 1e6:F0} ms, re-anchoring");
                t0 = estimate;
                send = true;
            }
            else if (now >= nextPeriodic) send = true;
            lastSent = sent;

            if (send)
            {
                var packet = BuildPtpSync(first, sent, t0.Value + FramesToNs(sent), context.Latency, clockId);
                first = false;
                nextPeriodic = now + 1_000_000_000;
                try { await _udp.SendAsync(packet, remote, ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
            }

            try { await Task.Delay(50, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static long FramesToNs(long frames) => frames * 1_000_000_000 / RaopAudioContext.SampleRate;

    /// <summary>The 28-byte type 0xD7 sync packet (layout from OwnTone and shairport-sync): RTP time
    /// <paramref name="rtpNow"/> is due at network time <paramref name="networkTimeNs"/>; the second RTP field is that
    /// plus the latency, as in the NTP packet and as iOS sends it.</summary>
    public static byte[] BuildPtpSync(bool first, long rtpNow, long networkTimeNs, long latency, ulong clockId)
    {
        var packet = new byte[28];
        packet[0] = (byte)(first ? 0x90 : 0x80);
        packet[1] = 0xD7;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0006);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), (uint)rtpNow);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(8, 8), (ulong)networkTimeNs);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), (uint)(rtpNow + latency));
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(20, 8), clockId);
        return packet;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
        _cts.Dispose();
    }
}
