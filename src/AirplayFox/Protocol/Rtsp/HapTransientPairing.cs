using AirplayFox.Protocol.Crypto;

namespace AirplayFox.Protocol.Rtsp;

/// <summary>
/// AirPlay2 HAP "transient" pairing (pyatv's AirPlayHapTransientPairVerifyProcedure):
/// an SRP-6a exchange with the well-known PIN 3939 over two /pair-setup POSTs.
/// No PIN entry, no long-term identity - the shared secret is derived fresh
/// every connection. After this, EncryptionKeys() derives session keys for
/// the main RTSP connection and for side channels (event channel, RTP audio).
/// </summary>
public sealed class HapTransientPairing
{
    private static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string>
    {
        ["User-Agent"] = "AirPlay/320.20",
        ["Connection"] = "keep-alive",
        ["X-Apple-HKP"] = "4",
    };

    private readonly RtspConnection _rtsp;
    private readonly SrpTransientClient _srp = new();

    public HapTransientPairing(RtspConnection rtsp) => _rtsp = rtsp;

    public async Task PairAsync()
    {
        var pinResp = await _rtsp.SendAsync("POST", "/pair-pin-start", headers: Headers);
        LogResponse("/pair-pin-start", pinResp);

        var m1 = Tlv8.Write(new Dictionary<int, byte[]>
        {
            [TlvValue.Method] = new byte[] { 0x00 },
            [TlvValue.SeqNo] = new byte[] { 0x01 },
            [TlvValue.Flags] = new byte[] { 0x10 }, // TransientPairing
        });
        var m2Resp = await _rtsp.SendAsync("POST", "/pair-setup", contentType: "application/octet-stream", headers: Headers, body: m1);
        LogResponse("/pair-setup M2", m2Resp);
        var m2 = Tlv8.Read(m2Resp.Body);
        Log.Debug("pairing M2 TLVs: " + (m2.Count == 0
            ? "(none)"
            : string.Join(", ", m2.Select(t => $"0x{t.Key:X2} ({t.Value.Length} bytes)"))));

        if (m2.TryGetValue(TlvValue.Error, out var error))
            throw new InvalidOperationException($"speaker refused pairing: {DescribeError(error)}");
        if (m2Resp.Body.Length == 0)
            throw new InvalidOperationException(
                $"speaker sent an empty pair-setup reply ({m2Resp.Code} {m2Resp.Message}); it probably doesn't support AirPlay 2 pairing (AirPlay 1 only)");
        if (!m2.TryGetValue(TlvValue.Salt, out var salt) || !m2.TryGetValue(TlvValue.PublicKey, out var serverPublic))
            throw new InvalidOperationException(
                $"speaker's pair-setup reply has no {(m2.ContainsKey(TlvValue.Salt) ? "public key" : "salt")} ({m2Resp.Code} {m2Resp.Message}, {m2Resp.Body.Length} bytes)");

        var (clientPublic, proof) = _srp.ComputeProof(serverPublic, salt);

        var m3 = Tlv8.Write(new Dictionary<int, byte[]>
        {
            [TlvValue.SeqNo] = new byte[] { 0x03 },
            [TlvValue.PublicKey] = clientPublic,
            [TlvValue.Proof] = proof,
        });
        var m4Resp = await _rtsp.SendAsync("POST", "/pair-setup", contentType: "application/octet-stream", headers: Headers, body: m3);
        LogResponse("/pair-setup reply to M3", m4Resp);
    }

    private static void LogResponse(string step, RtspResponse resp) =>
        Log.Debug($"pairing {step} -> {resp.Code} {resp.Message}; " +
            $"headers [{string.Join(", ", resp.Headers.Select(h => $"{h.Key}: {h.Value}"))}]; " +
            $"body {resp.Body.Length} bytes {Convert.ToHexString(resp.Body)}");

    private static string DescribeError(byte[] value)
    {
        if (value.Length == 0) return "error TLV with no code";
        var name = value[0] switch
        {
            1 => "Unknown",
            2 => "Authentication",
            3 => "Backoff",
            4 => "MaxPeers",
            5 => "MaxTries",
            6 => "Unavailable",
            7 => "Busy",
            _ => "unrecognised code",
        };
        return $"{name} (error {value[0]})";
    }

    /// <summary>Derives (outputKey, inputKey) for a given channel salt/info, matching
    /// pyatv's PairVerifyProcedure.encryption_keys().</summary>
    public (byte[] OutputKey, byte[] InputKey) EncryptionKeys(string salt, string outputInfo, string inputInfo) =>
        (_srp.DeriveKey(salt, outputInfo), _srp.DeriveKey(salt, inputInfo));
}
