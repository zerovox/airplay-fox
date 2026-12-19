using System.Globalization;
using System.Security.Cryptography;

namespace AirplayFox.Protocol;

/// <summary>
/// The parts of the original AirPlay (RAOP) protocol that differ from AirPlay 2: no pairing, an SDP ANNOUNCE plus a
/// Transport header instead of plist SETUPs, and ALAC (optionally RSA/AES encrypted) instead of raw PCM packets.
/// </summary>
public static class AirPlay1
{
    // Bits of the 64-bit "ft" value; a speaker with either one speaks AirPlay 2 (same rule as pyatv).
    private const int SupportsUnifiedMediaControl = 38;
    private const int SupportsCoreUtilsPairingAndEncryption = 48;

    private const int AlacHeaderBits = 23;
    private const int AlacEndTagBits = 3;
    /// <summary>One packet of uncompressed ALAC: header, samples and end tag, rounded up to whole bytes.</summary>
    public const int AlacPacketSize = RaopAudioContext.PacketSize + (AlacHeaderBits + AlacEndTagBits + 7) / 8;

    /// <summary>True when a speaker's _raop._tcp TXT record shows it can't do AirPlay 2.</summary>
    public static bool IsAirPlay1Only(IEnumerable<string> txt)
    {
        var ft = txt.FirstOrDefault(s => s.StartsWith("ft=", StringComparison.OrdinalIgnoreCase));
        if (ft is null) return true; // AirPlay 2 speakers always publish their features

        // "0xLOW,0xHIGH": two 32-bit halves, low half first. Old devices publish only the low half.
        var halves = ft[3..].Split(',');
        if (halves.Length < 2) return true;
        var hex = halves[1].Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var high)) return false;
        return (high & (1u << (SupportsUnifiedMediaControl - 32) | 1u << (SupportsCoreUtilsPairingAndEncryption - 32))) == 0;
    }

    /// <summary>True when the TXT record's "et" list (encryption types) includes 1, RSA/AES.</summary>
    public static bool SupportsRsa(IEnumerable<string> txt) =>
        txt.Any(s => s.StartsWith("et=", StringComparison.OrdinalIgnoreCase) && s[3..].Split(',').Any(t => t.Trim() == "1"));

    /// <summary>The ANNOUNCE body: one ALAC stream, 44.1 kHz 16-bit stereo, plus the audio key when encrypted.</summary>
    public static string BuildSdp(int sessionId, string localIp, string remoteIp, AirPlay1Cipher? cipher) => string.Join("\r\n",
        "v=0",
        $"o=AirplayFox {sessionId} 0 IN IP4 {localIp}",
        "s=AirplayFox",
        $"c=IN IP4 {remoteIp}",
        "t=0 0",
        "m=audio 0 RTP/AVP 96",
        "a=rtpmap:96 AppleLossless",
        $"a=fmtp:96 {RaopAudioContext.FramesPerPacket} 0 {RaopAudioContext.BytesPerChannel * 8} 40 10 14 {RaopAudioContext.Channels} 255 0 0 {RaopAudioContext.SampleRate}",
        cipher is null ? "" : $"a=rsaaeskey:{cipher.WrappedKey}\r\na=aesiv:{cipher.Iv}\r\n");

    /// <summary>Reads the speaker's UDP ports from its SETUP reply, e.g.
    /// "RTP/AVP/UDP;unicast;mode=record;control_port=6001;timing_port=6002;server_port=6000".</summary>
    public static (int DataPort, int ControlPort) ParseTransport(string transport)
    {
        int Port(string key)
        {
            foreach (var part in transport.Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq > 0 && part[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(part[(eq + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                    return port;
            }
            throw new InvalidOperationException($"speaker's SETUP reply has no {key}: {transport}");
        }
        return (Port("server_port"), Port("control_port"));
    }

    /// <summary>
    /// Wraps one packet of big-endian 16-bit stereo PCM as an uncompressed ("verbatim") ALAC frame. AirPlay 1 speakers
    /// often accept only ALAC, and the format allows raw samples, so there is nothing to compress. The header is 23
    /// bits long, which leaves every sample one bit out of line with the bytes.
    /// </summary>
    public static void WriteAlacFrame(ReadOnlySpan<byte> pcm, Span<byte> output)
    {
        if (pcm.Length != RaopAudioContext.PacketSize) throw new ArgumentException($"expected {RaopAudioContext.PacketSize} bytes, got {pcm.Length}");
        if (output.Length < AlacPacketSize) throw new ArgumentException($"need {AlacPacketSize} bytes, got {output.Length}");

        // Bits: 001 = stereo, 16 unused, 0 = standard frame length, 00 = no shifted bytes, 1 = not compressed.
        output[0] = 0x20;
        output[1] = 0x00;
        output[2] = 0x02;
        for (var i = 0; i < pcm.Length; i++)
        {
            output[2 + i] |= (byte)(pcm[i] >> 7);
            output[3 + i] = (byte)(pcm[i] << 1);
        }
        // 111 = end of frame: one bit finishes the last sample byte, two start the final byte.
        output[2 + pcm.Length] |= 0x01;
        output[3 + pcm.Length] = 0xC0;
    }
}

/// <summary>
/// AirPlay 1's audio encryption: a random AES-128 key per session, sent to the speaker wrapped with the RSA public key
/// that every RSA-capable AirPlay 1 speaker holds the private half of (the same key PulseAudio and others use).
/// Worth using even though the audio isn't secret: the Triangle AIO Twin only syncs its clock and asks for lost
/// packets when the stream is encrypted.
/// </summary>
public sealed class AirPlay1Cipher : IDisposable
{
    private const string Modulus =
        "59dE8qLieItsH1WgjrcFRKj6eUWqi+bGLOX1HL3U3GhC/j0Qg90u3sG/1CUtwC5vOYvfDmFI6oSFXi5ELabWJmT2dKHzBJKa3k9ok+8t9ucRqMd6" +
        "DZHJ2YCCLlDRKSKv6kDqnw4UwPdpOMXziC/AMj3Z/lUVX1G7WSHCAWKf1zNS1eLvqr+boEjXuBOitnZ/bDzPHrTOZz0Dew0uowxf/+sG+NCK3eQJ" +
        "VxqcaJ/vEHKIVd2M+5qL71yJQ+87X6oV3eaYvt3zWZYD6z5vYTcrtij2VZ9Zmni/UAaHqn9JdsBWLUEpVviYnhimNVvYFZeCXg/IdTQ+x4IRdiXN" +
        "v5hEew==";

    private readonly Aes _aes = Aes.Create();

    /// <summary>The AES key, RSA-wrapped, in the unpadded base64 the SDP uses.</summary>
    public string WrappedKey { get; }
    /// <summary>The AES start value, in unpadded base64.</summary>
    public string Iv { get; }

    public AirPlay1Cipher()
    {
        _aes.KeySize = 128;
        _aes.GenerateKey();
        _aes.GenerateIV();
        using var rsa = RSA.Create(new RSAParameters { Modulus = Convert.FromBase64String(Modulus), Exponent = new byte[] { 1, 0, 1 } });
        WrappedKey = Convert.ToBase64String(rsa.Encrypt(_aes.Key, RSAEncryptionPadding.OaepSHA1)).TrimEnd('=');
        Iv = Convert.ToBase64String(_aes.IV).TrimEnd('=');
    }

    /// <summary>Encrypts one packet's payload in place. Every packet restarts from the same IV, so any of them can be
    /// lost or resent; bytes past the last whole 16-byte block stay as they are.</summary>
    public void Encrypt(Span<byte> payload)
    {
        var whole = payload[..(payload.Length & ~15)];
        _aes.EncryptCbc(whole, _aes.IV, PaddingMode.None).CopyTo(whole);
    }

    public void Dispose() => _aes.Dispose();
}
