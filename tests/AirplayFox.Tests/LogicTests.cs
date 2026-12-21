using AirplayFox;
using AirplayFox.Audio;
using AirplayFox.Protocol;
using Makaretu.Dns;
using Xunit;

public class RingTests
{
    [Fact]
    public void Preserves_order_across_wraparound()
    {
        var ring = new PcmRing(8);
        var next = 0f;
        var expect = 0f;
        for (var round = 0; round < 20; round++)
        {
            var w = new float[5 * 2];
            for (var i = 0; i < w.Length; i++) w[i] = next++;
            ring.Write(w);
            var r = new float[5 * 2];
            Assert.Equal(5, ring.Read(r));
            foreach (var v in r) Assert.Equal(expect++, v);
        }
    }

    [Fact]
    public void Overflow_drops_oldest_and_counts()
    {
        var ring = new PcmRing(4);
        ring.Write(new float[] { 1, 1, 2, 2, 3, 3 });
        ring.Write(new float[] { 4, 4, 5, 5, 6, 6 });          // 6 frames into capacity 4
        Assert.Equal(4, ring.FramesAvailable);
        Assert.Equal(2, ring.FramesOverwritten);
        var r = new float[8];
        ring.Read(r);
        Assert.Equal(new float[] { 3, 3, 4, 4, 5, 5, 6, 6 }, r);
    }

    [Fact]
    public void Read_never_returns_more_than_stored()
    {
        var ring = new PcmRing(16);
        ring.Write(new float[6]);
        Assert.Equal(3, ring.Read(new float[20]));
        Assert.Equal(0, ring.Read(new float[20]));
    }
}

public class DriftTests
{
    [Theory]
    [InlineData(5000, 5000, 1000, 0)]    // on target
    [InlineData(5900, 5000, 1000, 0)]    // inside deadband
    [InlineData(6100, 5000, 1000, +1)]   // too full: drop
    [InlineData(3900, 5000, 1000, -1)]   // too empty: repeat
    public void Holds_inside_deadband_and_corrects_outside(int fill, int target, int band, int expected) =>
        Assert.Equal(expected, DriftRegulator.Adjust(fill, target, band));
}

public class TunerTests
{
    [Fact]
    public void Calm_link_gets_the_floor_and_worse_links_get_more()
    {
        var calm = LatencyTuner.Decide(Enumerable.Repeat(5.0, 40).ToArray(), 500, 0, 0);
        var jittery = LatencyTuner.Decide(Enumerable.Repeat(5.0, 39).Append(300.0).ToArray(), 500, 0, 0);
        var lossy = LatencyTuner.Decide(Enumerable.Repeat(5.0, 40).ToArray(), 500, 100, 8);
        Assert.Equal(LatencyTuner.MinLatencyMs, calm.LatencyMs);
        Assert.True(jittery.LatencyMs > calm.LatencyMs);
        Assert.True(lossy.LatencyMs > calm.LatencyMs);
    }

    [Fact]
    public void Real_world_probe_of_5_percent_loss_stays_above_the_old_failing_650ms()
    {
        // Measured on the target HomePod: rtt p50 33 ms / max 83 ms / loss 5.2% / run 1 produced scratching at 650 ms.
        var r = LatencyTuner.Decide(new double[] { 33, 33, 33, 40, 83 }, 501, 26, 1);
        Assert.True(r.LatencyMs > 650, r.ToString());
    }

    [Fact]
    public void No_data_or_absurd_data_is_safe()
    {
        Assert.Equal(1500, LatencyTuner.Decide(Array.Empty<double>(), 500, 0, 0).LatencyMs);
        Assert.Equal(LatencyTuner.MaxLatencyMs, LatencyTuner.Decide(new[] { 60000.0 }, 500, 500, 500).LatencyMs);
    }
}

public class ConverterTests
{
    /// <summary>A pure tone at 48 kHz, delivered in uneven bursts like WASAPI does, must come out as one continuous tone
    /// at 44.1 kHz: no zeros spliced in, no steps. Measured with a linear-recurrence predictor (exact for a sine).</summary>
    [Fact]
    public void Bursty_48k_tone_stays_continuous_after_resampling()
    {
        const int srcRate = 48000;
        const double w48 = 2 * Math.PI * 1000 / srcRate;
        var ring = new PcmRing(44100 * 5);
        var conv = new RateConverter(srcRate, ring);
        var rng = new Random(7);
        long pos = 0;
        while (pos < srcRate * 3)
        {
            var frames = rng.Next(60, 900);                 // uneven delivery
            var buf = new float[frames * 2];
            for (var i = 0; i < frames; i++) { var v = (float)(0.5 * Math.Sin(w48 * (pos + i))); buf[i * 2] = v; buf[i * 2 + 1] = v; }
            pos += frames;
            conv.Push(buf);
        }

        var all = new float[ring.FramesAvailable * 2];
        var n = ring.Read(all);
        Assert.True(n > 44100 * 2, $"only {n} frames came out");
        var x = Enumerable.Range(2000, n - 4000).Select(i => (double)all[i * 2]).ToArray(); // skip filter warm-up/tail
        var w44 = 2 * Math.PI * 1000 / 44100;
        double worst = 0;
        for (var i = 2; i < x.Length; i++) worst = Math.Max(worst, Math.Abs(x[i] - (2 * Math.Cos(w44) * x[i - 1] - x[i - 2])));
        Assert.True(worst < 0.01, $"discontinuity of {worst:F4} (full scale 0.5)");
    }
}

public class WireFormatTests
{
    [Fact]
    public void Samples_go_out_big_endian_like_pyatv()
    {
        // 0x1234 as a little-endian WAV sample is 34 12; RAOP wants 12 34.
        var le = new byte[] { 0x34, 0x12, 0xFF, 0x7F, 0x00, 0x80, 0x01, 0x00 };
        var wire = new byte[le.Length];
        PacketPump.ToWire(le, wire);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x7F, 0xFF, 0x80, 0x00, 0x00, 0x01 }, wire);
    }

    [Fact]
    public void A_small_negative_sample_does_not_become_a_huge_one()
    {
        // -2 LE = FE FF. Read back as big-endian it must still be -2 (the old bug read it as -257).
        var wire = new byte[2];
        PacketPump.ToWire(new byte[] { 0xFE, 0xFF }, wire);
        Assert.Equal(-2, (short)((wire[0] << 8) | wire[1]));
    }
}

public class AirPlay1Tests
{
    [Theory]
    [InlineData(true, "cn=1", "et=0,1", "vs=115.2")]                   // AirPlay 1 speaker: no features at all
    [InlineData(true, "cn=0,1", "ft=0x445F8A00")]                      // only the low half
    [InlineData(true, "ft=0x445F8A00,0x0")]
    [InlineData(false, "ft=0x4A7FCFD5,0x38174FDE")]                    // Apple AirPlay 2 device
    [InlineData(false, "ft=0xC05F8A00,0x1C340")]                       // third-party AirPlay 2 speaker
    [InlineData(false, "ft=0x0,not-hex")]                              // unreadable: keep the AirPlay 2 default
    public void Features_decide_the_protocol(bool airPlay1, params string[] txt) =>
        Assert.Equal(airPlay1, AirPlay1.IsAirPlay1Only(txt));

    [Theory]
    [InlineData(true, "cn=1", "et=0,1")]
    [InlineData(false, "cn=1", "et=0")]
    [InlineData(false, "et=0,3,5")]
    [InlineData(false, "cn=1")]
    public void Encryption_is_used_only_when_offered(bool rsa, params string[] txt) =>
        Assert.Equal(rsa, AirPlay1.SupportsRsa(txt));

    [Fact]
    public void Sdp_carries_the_key_only_when_encrypted()
    {
        using var cipher = new AirPlay1Cipher();
        var plain = AirPlay1.BuildSdp(1, "10.0.0.1", "10.0.0.2", null);
        var encrypted = AirPlay1.BuildSdp(1, "10.0.0.1", "10.0.0.2", cipher);
        Assert.EndsWith("a=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\n", plain);
        Assert.Equal($"{plain}a=rsaaeskey:{cipher.WrappedKey}\r\na=aesiv:{cipher.Iv}\r\n", encrypted);
        Assert.Equal(256, Convert.FromBase64String(cipher.WrappedKey + "==").Length); // RSA-2048 block
        Assert.Equal(16, Convert.FromBase64String(cipher.Iv + "==").Length);
    }

    [Fact]
    public void Encryption_restarts_per_packet_and_leaves_the_tail_alone()
    {
        using var cipher = new AirPlay1Cipher();
        var original = new byte[AirPlay1.AlacPacketSize];
        new Random(5).NextBytes(original);
        byte[] first = original.ToArray(), second = original.ToArray();
        cipher.Encrypt(first);
        cipher.Encrypt(second);
        Assert.Equal(first, second);
        var whole = original.Length / 16 * 16;
        Assert.NotEqual(original[..16], first[..16]);
        Assert.Equal(original[whole..], first[whole..]);
    }

    [Fact]
    public void Transport_ports_are_read_and_a_missing_one_is_reported()
    {
        Assert.Equal((6000, 6001), AirPlay1.ParseTransport("RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;control_port=6001;timing_port=6002;server_port=6000"));
        var ex = Assert.Throws<InvalidOperationException>(() => AirPlay1.ParseTransport("RTP/AVP/UDP;unicast;control_port=6001"));
        Assert.Contains("server_port", ex.Message);
    }

    /// <summary>Reads the frame back bit by bit, the way an ALAC decoder does.</summary>
    [Fact]
    public void Alac_frame_decodes_to_the_same_samples()
    {
        var pcm = new byte[RaopAudioContext.PacketSize];
        new Random(3).NextBytes(pcm);
        var frame = new byte[AirPlay1.AlacPacketSize];
        AirPlay1.WriteAlacFrame(pcm, frame);

        var pos = 0;
        int Bits(int count)
        {
            var v = 0;
            for (; count > 0; count--, pos++) v = v << 1 | frame[pos / 8] >> (7 - pos % 8) & 1;
            return v;
        }
        Assert.Equal(1, Bits(3));   // stereo
        Assert.Equal(0, Bits(16));
        Assert.Equal(0, Bits(1));   // standard frame length, as given in the SDP
        Assert.Equal(0, Bits(2));
        Assert.Equal(1, Bits(1));   // not compressed
        for (var i = 0; i < pcm.Length; i += 2) Assert.Equal(pcm[i] << 8 | pcm[i + 1], Bits(16));
        Assert.Equal(7, Bits(3));   // end of frame
        Assert.True(frame.Length * 8 - pos < 8, "only padding may follow");
    }
}

public class PtpTests
{
    private const string Samsung = "cn=0,1 da=true et=0 ft=0xC05F8A00,0x1C340 md=0,1,2 am=HW-Q990D sf=0x4 tp=UDP vn=65537 vs=366.0";
    private const string AppleTv = "cn=0,1,2,3 da=true et=0,3,5 ft=0x4A7FDFD5,0x3C177FDE sf=0x644 md=0,1,2 am=AppleTV14,1 tp=UDP";
    private const string Triangle = "txtvers=1 ch=2 cn=1 et=0,1 md=0,1,2 sr=44100 ss=16 tp=UDP vn=65537 vs=115.2";

    [Fact]
    public void Features_parse_both_halves()
    {
        Assert.Equal(0x0001C340_C05F8A00UL, Features.Parse(Samsung.Split(' ')));
        Assert.Equal(0xC05F8A00UL, Features.Parse(["ft=0xC05F8A00"]));
        Assert.Null(Features.Parse(Triangle.Split(' ')));
    }

    [Theory]
    [InlineData(Samsung, true, false, false)]
    [InlineData(AppleTv, true, true, true)]
    [InlineData(Triangle, false, false, false)]
    public void Ptp_support_and_apple_models(string txt, bool ptp, bool setPeersX, bool apple)
    {
        var strings = txt.Split(' ');
        Assert.Equal(ptp, Features.Has(strings, Features.SupportsPtp));
        Assert.Equal(setPeersX, Features.Has(strings, Features.SupportsSetPeersExtendedMessage));
        Assert.Equal(apple, Features.IsAppleModel(strings));
    }

    [Fact]
    public void Only_non_apple_ptp_speakers_use_ptp()
    {
        var any = new AirplayDevice("x", "x.local", 7000, System.Net.IPAddress.Loopback);
        Assert.True((any with { SupportsPtp = true }).UsePtp);
        Assert.False((any with { SupportsPtp = true, IsApple = true }).UsePtp);
        Assert.False(any.UsePtp);
    }

    [Fact]
    public void Messages_have_libairptp_sizes_and_headers()
    {
        var sync = PtpMaster.BuildSync(7);
        var follow = PtpMaster.BuildFollowUp(7, 5_000_000_123);
        var announce = PtpMaster.BuildAnnounce(1);
        var signaling = PtpMaster.BuildSignaling(1);
        Assert.Equal([44, 96, 76, 106], new[] { sync.Length, follow.Length, announce.Length, signaling.Length });

        Assert.Equal(0x10, sync[0]);                      // Sync, transportSpecific 1
        Assert.Equal(0x18, follow[0]);                    // Follow_Up
        Assert.Equal(0x1B, announce[0]);
        Assert.Equal(0x1C, signaling[0]);
        Assert.Equal(2, sync[1]);
        Assert.Equal(new byte[] { 0x06, 0x08 }, sync[6..8]);   // unicast, two-step, PTP timescale
        Assert.Equal(new byte[] { 0x04, 0x08 }, follow[6..8]);
        Assert.Equal(new byte[] { 0x00, 0x2C }, sync[2..4]);   // messageLength
        Assert.Equal(sync[30..32], follow[30..32]);            // Follow_Up repeats the Sync's sequence id
        Assert.Equal(unchecked((byte)-3), sync[33]);
        Assert.Equal(0x05, signaling[32]);
        Assert.Equal(unchecked((byte)-128), signaling[33]);

        var clock = BitConverter.GetBytes(PtpMaster.ClockId); Array.Reverse(clock);
        Assert.Equal(clock, sync[20..28]);
        Assert.Equal(new byte[] { 0x80, 0x05 }, sync[28..30]);
        Assert.Equal(0xFF, clock[0]);
        Assert.Equal(0xFF, clock[1]);

        // 5.000000123 s: seconds 0x0000_00000005, nanoseconds 123
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 5, 0, 0, 0, 123 }, follow[34..44]);
        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0x1C, 0x00, 0x80, 0xC2, 0x00, 0x00, 0x01 }, follow[44..54]);
        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0x10, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x04 }, follow[76..86]);
        Assert.Equal(clock, follow[86..94]);

        Assert.Equal(new byte[] { 128, 0x06, 0x21, 0x43, 0x6A, 128 }, announce[47..53]);
        Assert.Equal(clock, announce[53..61]);
        Assert.Equal(0x20, announce[63]);
        Assert.Equal(new byte[] { 0x00, 0x08, 0x00, 0x08 }, announce[64..68]);

        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0x16, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x01, 0, 0, 3, 1 }, signaling[44..58]);
        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0x20, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x05, 0, 0, 3, 1 }, signaling[70..84]);
    }

    [Fact]
    public void Delay_resp_echoes_the_request()
    {
        var req = new byte[44];
        req[0] = 0x11;
        for (var i = 20; i < 30; i++) req[i] = (byte)i;  // the speaker's port identity
        req[30] = 0x12; req[31] = 0x34;
        var resp = PtpMaster.BuildDelayResp(req, 2_500_000_000);
        Assert.Equal(54, resp.Length);
        Assert.Equal(0x19, resp[0]);
        Assert.Equal(new byte[] { 0x12, 0x34 }, resp[30..32]);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 2, 0x1D, 0xCD, 0x65, 0x00 }, resp[34..44]);
        Assert.Equal(req[20..30], resp[44..54]);
    }

    [Fact]
    public void Sync_packet_ties_rtp_time_to_network_time()
    {
        var p = RaopControlClient.BuildPtpSync(true, 1000, 0x0102030405060708, 11025, 0xFFFF0A0B0C0D0E0F);
        Assert.Equal(28, p.Length);
        Assert.Equal(new byte[] { 0x90, 0xD7, 0x00, 0x06 }, p[..4]);
        Assert.Equal(new byte[] { 0, 0, 0x03, 0xE8 }, p[4..8]);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, p[8..16]);
        Assert.Equal(new byte[] { 0, 0, 0x2E, 0xF9 }, p[16..20]);   // 1000 + 11025
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F }, p[20..28]);
        Assert.Equal(0x80, RaopControlClient.BuildPtpSync(false, 0, 0, 0, 0)[0]);
    }

    [Fact]
    public void Ptp_peer_is_first_ipv4_in_setup_reply()
    {
        var reply = new Dictionary<string, object>
        {
            ["timingPeerInfo"] = new Dictionary<string, object>
            {
                ["Addresses"] = new List<object> { "fe80::1", "192.168.1.50", "10.0.0.2" },
            },
        };
        Assert.Equal(System.Net.IPAddress.Parse("192.168.1.50"), AirplaySession.PtpPeerAddress(reply));
        Assert.Null(AirplaySession.PtpPeerAddress(new Dictionary<string, object>()));
    }

    [Fact]
    public void Setpeers_body_is_a_plist_array()
    {
        var body = Plist.EncodeArray(["192.168.1.50", "192.168.1.215"]);
        var parsed = (Claunia.PropertyList.NSArray)Claunia.PropertyList.PropertyListParser.Parse(body);
        Assert.Equal(new[] { "192.168.1.50", "192.168.1.215" }, parsed.Select(o => o.ToString()!).ToArray());
    }
}

public class CastTests
{
    [Fact]
    public void Cast_message_round_trips_and_matches_protobuf_layout()
    {
        var m = new AirplayFox.Protocol.Cast.CastMessage("sender-0", "receiver-0", "urn:x-cast:com.google.cast.tp.connection", "{\"type\":\"CONNECT\"}");
        var bytes = m.Encode();
        Assert.Equal(new byte[] { 0x08, 0x00, 0x12, 8 }, bytes[..4]);          // protocol_version 0, source_id length 8
        Assert.Equal(m, AirplayFox.Protocol.Cast.CastMessage.Decode(bytes));
    }

    [Fact]
    public void Cast_message_decodes_long_payloads_and_skips_unknown_fields()
    {
        var payload = new string('x', 300);                                    // length needs a two-byte varint
        var m = new AirplayFox.Protocol.Cast.CastMessage("a", "b", "ns", payload);
        var withExtra = m.Encode().Concat(new byte[] { 0x38, 0x01 }).ToArray();  // unknown varint field 7
        Assert.Equal(m, AirplayFox.Protocol.Cast.CastMessage.Decode(withExtra));
        Assert.Throws<InvalidDataException>(() => AirplayFox.Protocol.Cast.CastMessage.Decode(m.Encode()[..^10]));
    }

    [Fact]
    public void Wav_header_describes_endless_cd_audio()
    {
        var h = WavStreamServer.WavHeader();
        Assert.Equal(44, h.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(h, 0, 4));
        Assert.Equal("WAVEfmt ", System.Text.Encoding.ASCII.GetString(h, 8, 8));
        Assert.Equal(1, BitConverter.ToInt16(h, 20));
        Assert.Equal(2, BitConverter.ToInt16(h, 22));
        Assert.Equal(44100, BitConverter.ToInt32(h, 24));
        Assert.Equal(176400, BitConverter.ToInt32(h, 28));
        Assert.Equal(16, BitConverter.ToInt16(h, 34));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(h, 36, 4));
        Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(h, 40));
    }

    [Theory]
    [InlineData("GET /a.wav HTTP/1.1", "GET", "/a.wav")]
    [InlineData("HEAD /a.wav?x=1 HTTP/1.0", "HEAD", "/a.wav")]
    public void Request_line_parses(string line, string method, string path) =>
        Assert.Equal((method, path), WavStreamServer.ParseRequestLine(line));

    [Fact]
    public void Bad_request_line_is_rejected() => Assert.Null(WavStreamServer.ParseRequestLine("GET /a.wav"));

    [Fact]
    public void Cast_names_come_from_fn_and_dns_escapes_are_undone()
    {
        Assert.Equal("Living Room speaker (Cast)", Discovery.CastName(["md=Google Nest Mini", "fn=Living Room speaker"]));
        Assert.Null(Discovery.CastName(["md=Google Nest Mini"]));
        Assert.Equal("TRIANGLE AIO TWIN_D291", Discovery.Unescape(@"TRIANGLE\032AIO\032TWIN_D291"));
        Assert.Equal("Plain", Discovery.Unescape("Plain"));
    }

    [Fact]
    public async Task Stream_server_serves_wav_on_its_path_only()
    {
        using var server = new WavStreamServer(0);
        var url = server.UrlFor(System.Net.IPAddress.Loopback);
        using var http = new HttpClient();
        var missing = await http.GetAsync(url.Replace(".wav", "x.wav"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);

        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("audio/wav", resp.Content.Headers.ContentType?.MediaType);
        await using var body = await resp.Content.ReadAsStreamAsync();
        var header = new byte[44];
        await body.ReadExactlyAsync(header);
        Assert.Equal(WavStreamServer.WavHeader(), header);

        var bigEndian = new byte[] { 0x12, 0x34, 0x56, 0x78 };
        for (var i = 0; i < 50 && server.ClientCount == 0; i++) await Task.Delay(20);
        server.WriteWire(bigEndian);
        var audio = new byte[4];
        await body.ReadExactlyAsync(audio).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 0x34, 0x12, 0x78, 0x56 }, audio); // little-endian on the way out
    }
}

public class CastPortTests
{
    [Fact]
    public void Stream_server_uses_the_chosen_port()
    {
        var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        free.Start();
        var port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        using var server = new WavStreamServer(port);
        Assert.Equal(port, server.Port);
        Assert.StartsWith($"http://192.168.1.2:{port}/", server.UrlFor(System.Net.IPAddress.Parse("192.168.1.2")));
    }

    [Fact]
    public void Stream_server_falls_back_when_the_port_is_taken()
    {
        using var taken = new WavStreamServer(0);
        using var server = new WavStreamServer(taken.Port);
        Assert.NotEqual(taken.Port, server.Port);
        Assert.NotEqual(0, server.Port);
    }

    [Fact]
    public void Settings_default_to_a_fixed_cast_port() => Assert.Equal(50080, new Settings().CastStreamPort);
}

public class DiscoveryTests
{
    private const string Soundbar = "6C70CB3B8FF2@Soundbar._raop._tcp.local";
    private const string Hub = "Google-Nest-Hub-39c5._googlecast._tcp.local";

    private readonly Discovery _discovery = new();
    private readonly List<string> _lost = new();

    public DiscoveryTests() => _discovery.DeviceLost += _lost.Add;

    private void Announce(string instance, string address, ushort port, params string[] txt) => _discovery.Handle(
    [
        new SRVRecord { Name = instance, Target = "host.local", Port = port },
        new TXTRecord { Name = instance, Strings = txt.ToList() },
        new ARecord { Name = "host.local", Address = System.Net.IPAddress.Parse(address) },
    ]);

    private void Goodbye(string instance) => _discovery.Handle(
    [
        new SRVRecord { Name = instance, Target = "host.local", Port = 1, TTL = TimeSpan.Zero },
        new TXTRecord { Name = instance, Strings = [""], TTL = TimeSpan.Zero },
    ]);

    [Fact]
    public void Speaker_that_changes_address_and_port_stays_one_entry()
    {
        Announce(Soundbar, "192.168.2.144", 36461, "am=HW-Q990D");
        Announce(Soundbar, "192.168.2.150", 33035, "am=HW-Q990D");
        var d = Assert.Single(_discovery.Devices);
        Assert.Equal(33035, d.Port);
        Assert.Equal("192.168.2.150", d.Address.ToString());
        Assert.Empty(_lost);
    }

    [Fact]
    public void Cast_device_that_changes_instance_and_friendly_name_stays_one_entry()
    {
        Announce(Hub, "192.168.2.233", 8009, "id=39c5", "fn=Kitchen");
        Announce(Hub.Replace("39c5.", "39c5-1."), "192.168.2.233", 8009, "id=39c5", "fn=Kitchen display");
        Assert.Equal("Kitchen display (Cast)", Assert.Single(_discovery.Devices).Name);

        Goodbye(Hub); // still announced under the other name
        Assert.Single(_discovery.Devices);
        Assert.Empty(_lost);
    }

    [Fact]
    public void Different_speakers_with_the_same_name_stay_separate()
    {
        Announce(Soundbar, "192.168.2.144", 7000);
        Announce(Soundbar.Replace("6C70", "AAAA"), "192.168.2.144", 7000);
        Announce("Q990D-9552._googlecast._tcp.local", "192.168.2.144", 8009, "id=9552", "fn=Soundbar");
        Assert.Equal(3, _discovery.Devices.Count);
    }

    [Fact]
    public void Goodbye_removes_the_speaker_until_it_returns()
    {
        Announce(Soundbar, "192.168.2.144", 7000);
        Goodbye(Soundbar);
        Assert.Empty(_discovery.Devices);
        Assert.Single(_lost);
        Announce(Soundbar, "192.168.2.144", 7000);
        Assert.Single(_discovery.Devices);
    }

    [Fact]
    public void Speaker_that_stops_answering_is_dropped()
    {
        Announce(Soundbar, "192.168.2.144", 7000);
        for (var i = 0; i < Discovery.MissedQueriesUntilGone; i++) _discovery.DropSilent();
        Assert.Single(_discovery.Devices);
        // Just being listed in an answer counts as still being there.
        _discovery.Handle([new PTRRecord { Name = "_raop._tcp.local", DomainName = Soundbar }]);
        for (var i = 0; i < Discovery.MissedQueriesUntilGone; i++) _discovery.DropSilent();
        Assert.Single(_discovery.Devices);
        _discovery.DropSilent();
        Assert.Empty(_discovery.Devices);
        Assert.Single(_lost);
    }
}

public class ReconnectTests
{
    [Fact]
    public async Task Reconnecting_follows_the_speaker_to_its_new_port()
    {
        var speaker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        speaker.Start();
        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        var oldPort = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var before = new AirplayDevice("Speaker", "s.local", oldPort, System.Net.IPAddress.Loopback) { Id = "airplay:1" };
        var after = before with { Port = ((System.Net.IPEndPoint)speaker.LocalEndpoint).Port };
        var lookups = 0;
        using var supervisor = new Supervisor(new Settings { FixedLatencyMs = 100 })
        {
            // Not seen at first, then found at the new port.
            Locate = id => id == "airplay:1" && ++lookups > 1 ? after : null,
        };
        supervisor.Start(before);

        using (await speaker.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(15)))
            Assert.Equal(after, supervisor.Device);
        speaker.Stop();
    }
}
