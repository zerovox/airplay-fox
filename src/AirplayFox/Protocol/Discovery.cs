using System.Net;
using Makaretu.Dns;

namespace AirplayFox.Protocol;

public sealed record AirplayDevice(string Name, string Host, int Port, IPAddress Address)
{
    /// <summary>The speaker can't do AirPlay 2, so use the original protocol (see <see cref="AirPlay1"/>).</summary>
    public bool IsAirPlay1 { get; init; }
    /// <summary>AirPlay 1 only: the speaker accepts RSA/AES-encrypted audio.</summary>
    public bool SupportsRsa { get; init; }
    /// <summary>AirPlay 2: the speaker syncs to a PTP clock (feature bit 41). Some (Samsung) accept nothing else.</summary>
    public bool SupportsPtp { get; init; }
    /// <summary>PTP: the speaker wants SETPEERSX rather than SETPEERS (feature bit 52).</summary>
    public bool SupportsSetPeersX { get; init; }
    /// <summary>Made by Apple (HomePod, Apple TV, Mac): these also take NTP timing, the path this app was validated on.</summary>
    public bool IsApple { get; init; }

    /// <summary>A Cast device (Chromecast, Google/Nest speaker, or a TV/soundbar with Cast built in), not AirPlay.</summary>
    public bool IsCast { get; init; }

    /// <summary>Use our PTP clock: only for non-Apple speakers that advertise it, since Apple ones work with NTP.</summary>
    public bool UsePtp => SupportsPtp && !IsApple;

    /// <summary>Identifies the speaker itself (see <see cref="Discovery.DeviceId"/>), so it stays one tray menu entry
    /// when its address, port or name changes.</summary>
    public string Id { get; init; } = $"{Name}|{Address}|{Port}";
}

/// <summary>
/// Bonjour/mDNS discovery of _raop._tcp AirPlay speakers (mirrors pyatv's raop_service_handler: instance name is
/// "&lt;hex-id&gt;@Device Name._raop._tcp.local.") and _googlecast._tcp Cast devices (friendly name in TXT "fn").
/// </summary>
public sealed class Discovery : IDisposable
{
    private const string ServiceType = "_raop._tcp";
    private const string CastServiceType = "_googlecast._tcp";
    private const string RaopSuffix = "." + ServiceType + ".local";
    private const string CastSuffix = "." + CastServiceType + ".local";

    private readonly MulticastService _mdns = new();
    private readonly ServiceDiscovery _sd;
    private readonly Dictionary<string, AirplayDevice> _found = new();
    private readonly Dictionary<string, string[]> _txt = new(StringComparer.OrdinalIgnoreCase); // by instance name; guarded by _found
    private readonly Dictionary<string, (string Target, ushort Port)> _srv = new(StringComparer.OrdinalIgnoreCase); // by instance name
    private readonly Dictionary<string, IPAddress> _addresses = new(StringComparer.OrdinalIgnoreCase); // by host name
    private readonly Dictionary<string, int> _lastSeen = new(StringComparer.OrdinalIgnoreCase); // by instance name: value of _queries
    private readonly Dictionary<string, string> _ids = new(StringComparer.OrdinalIgnoreCase); // instance name to device Id
    private int _queries;
    private readonly System.Threading.Timer _requery;

    /// <summary>A speaker that has ignored this many queries in a row (one every 10 s, so about 10 minutes) is dropped.
    /// Counted in queries rather than time so that the PC sleeping doesn't empty the list.</summary>
    public const int MissedQueriesUntilGone = 60;

    /// <summary>A speaker appeared, or something about it (address, port, name...) may have changed.</summary>
    public event Action<AirplayDevice>? DeviceFound;
    /// <summary>The speaker with this Id said goodbye or stopped answering.</summary>
    public event Action<string>? DeviceLost;

    public IReadOnlyCollection<AirplayDevice> Devices
    {
        get { lock (_found) { return _found.Values.ToList(); } }
    }

    /// <summary>The latest details of the speaker with this Id, or null if it isn't on the network right now.</summary>
    public AirplayDevice? Find(string id)
    {
        lock (_found) { return _found.GetValueOrDefault(id); }
    }

    public Discovery()
    {
        _sd = new ServiceDiscovery(_mdns);
        _mdns.AnswerReceived += OnAnswer;
        // mDNS responses to a query only arrive once per burst; re-query
        // periodically to catch devices that power on/join later.
        _requery = new System.Threading.Timer(_ => { DropSilent(); Query(); }, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        _mdns.Start();
        Query();
        _requery.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
    }

    private void Query()
    {
        _sd.QueryServiceInstances(ServiceType);
        _sd.QueryServiceInstances(CastServiceType);
    }

    private static bool IsCastInstance(string name) => name.EndsWith(CastSuffix, StringComparison.OrdinalIgnoreCase);
    private static bool IsSpeakerInstance(string name) =>
        name.EndsWith(RaopSuffix, StringComparison.OrdinalIgnoreCase) || IsCastInstance(name);

    private void OnAnswer(object? sender, MessageEventArgs e) =>
        Handle(e.Message.Answers.Concat(e.Message.AdditionalRecords));

    /// <summary>Counts one more query, and drops the speakers that haven't answered for too many of them.</summary>
    public void DropSilent()
    {
        List<string> silent;
        lock (_found)
        {
            _queries++;
            silent = _lastSeen.Where(x => _queries - x.Value > MissedQueriesUntilGone).Select(x => x.Key).ToList();
        }
        foreach (var instance in silent) Forget(instance, "stopped answering");
    }

    /// <summary>Drops one service instance, and its device unless that is also announced under another instance name.</summary>
    private void Forget(string instance, string why)
    {
        string? id;
        lock (_found)
        {
            _srv.Remove(instance);
            _txt.Remove(instance);
            _lastSeen.Remove(instance);
            if (!_ids.Remove(instance, out id) || _ids.ContainsValue(id) || !_found.Remove(id)) return;
        }
        Log.Debug($"mdns: {instance} {why}");
        DeviceLost?.Invoke(id);
    }

    /// <summary>Processes the records of one mDNS answer.</summary>
    public void Handle(IEnumerable<ResourceRecord> answer)
    {
        // A TTL of zero is a goodbye: the record is being withdrawn, and its contents may be blank.
        var all = answer.ToList();
        var records = all.Where(r => r.TTL > TimeSpan.Zero).ToList();
        foreach (var instance in all.Except(records).Select(InstanceOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            Forget(instance, "said goodbye");
        lock (_found)
            foreach (var instance in records.Select(InstanceOf).OfType<string>()) _lastSeen[instance] = _queries;

        // A response to our _raop._tcp query commonly bundles SRV/A records
        // for *other* services HomePod advertises on the same host
        // (_companion-link._tcp, _airplay._tcp [video/mirroring, not RAOP
        // audio], _hap._tcp, quic) as additional records in the same
        // packet - a normal mDNS optimization, not something specific to
        // our query. Without this filter every one of those showed up in
        // the Devices menu as if it were a real AirPlay-audio target;
        // selecting one would tear down a working session to "connect" to
        // a service that was never a RAOP endpoint at all.
        foreach (var txt in records.OfType<TXTRecord>())
        {
            var name = txt.Name.ToString().TrimEnd('.');
            if (!IsSpeakerInstance(name)) continue;

            // ft/features, sf, pw, et, cn, vs and am say which pairing, encryption and codecs the speaker supports.
            // We re-query every 10 s, so only log a record when it is new or has changed.
            var strings = txt.Strings.ToArray();
            bool changed;
            lock (_found)
            {
                changed = !_txt.TryGetValue(name, out var known) || !known.SequenceEqual(strings);
                _txt[name] = strings;
            }
            if (changed) Log.Debug($"mdns TXT {name}: {string.Join(" ", strings)}");
        }

        // SRV, TXT and A records are remembered across messages: a router relaying mDNS between subnets (as some
        // mesh and VLAN setups do) can send a speaker's address in a different message from its SRV record.
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_found)
        {
            foreach (var a in records.OfType<ARecord>())
            {
                var host = a.Name.ToString().TrimEnd('.');
                _addresses[host] = a.Address;
                foreach (var (instance, srv) in _srv)
                    if (string.Equals(srv.Target, host, StringComparison.OrdinalIgnoreCase)) touched.Add(instance);
            }
            foreach (var srv in records.OfType<SRVRecord>())
            {
                var instance = srv.Name.ToString().TrimEnd('.');
                if (!IsSpeakerInstance(instance)) continue;
                _srv[instance] = (srv.Target.ToString().TrimEnd('.'), srv.Port);
                touched.Add(instance);
            }
            foreach (var txt in records.OfType<TXTRecord>())
            {
                var instance = txt.Name.ToString().TrimEnd('.');
                if (_srv.ContainsKey(instance)) touched.Add(instance);
            }
        }

        foreach (var instance in touched)
        {
            AirplayDevice? device;
            lock (_found)
            {
                var (target, port) = _srv[instance];
                if (!_addresses.TryGetValue(target, out var addr)) continue;
                _txt.TryGetValue(instance, out var strings);
                device = BuildDevice(instance, target, port, addr, strings);
                if (device is null) continue;
                device = device with { Id = DeviceId(instance, strings) };
                _ids[instance] = device.Id;
                _found[device.Id] = device;
            }
            DeviceFound?.Invoke(device);
        }
    }

    /// <summary>The speaker service instance a record is about, or null.</summary>
    private static string? InstanceOf(ResourceRecord record)
    {
        var name = record switch
        {
            PTRRecord ptr => ptr.DomainName.ToString(),
            SRVRecord or TXTRecord => record.Name.ToString(),
            _ => "",
        };
        name = name.TrimEnd('.');
        return IsSpeakerInstance(name) ? name : null;
    }

    /// <summary>What stays the same about a speaker while its address, port and name change: for Cast the TXT "id" (its
    /// instance name can gain a "-1"), for AirPlay the hex ID before the "@". Otherwise the whole instance name.</summary>
    public static string DeviceId(string instance, IEnumerable<string>? txt)
    {
        if (IsCastInstance(instance))
            return "cast:" + (txt?.FirstOrDefault(s => s.StartsWith("id=", StringComparison.OrdinalIgnoreCase)) is { Length: > 3 } id
                ? id[3..] : instance).ToLowerInvariant();
        var at = instance.IndexOf('@');
        return "airplay:" + (at > 0 ? instance[..at] : instance).ToLowerInvariant();
    }

    private static AirplayDevice? BuildDevice(string instance, string target, int port, IPAddress addr, string[]? txt)
    {
        if (IsCastInstance(instance))
            // The friendly name is only in the TXT record; wait for it.
            return txt != null && CastName(txt) is { } castName ? new AirplayDevice(castName, target, port, addr) { IsCast = true } : null;

        // No TXT record yet: assume AirPlay 2. A later answer that includes it replaces this entry.
        return new AirplayDevice(DisplayName(instance), target, port, addr)
        {
            IsAirPlay1 = txt != null && AirPlay1.IsAirPlay1Only(txt),
            SupportsRsa = txt != null && AirPlay1.SupportsRsa(txt),
            SupportsPtp = txt != null && Features.Has(txt, Features.SupportsPtp),
            SupportsSetPeersX = txt != null && Features.Has(txt, Features.SupportsSetPeersExtendedMessage),
            IsApple = txt != null && Features.IsAppleModel(txt),
        };
    }

    /// <summary>Appended to Cast device names, since a soundbar or TV can offer AirPlay and Cast under the same name.</summary>
    public const string CastTag = " (Cast)";

    /// <summary>A Cast device's name: its friendly name (TXT "fn") plus <see cref="CastTag"/>.</summary>
    public static string? CastName(IEnumerable<string> txt) =>
        txt.FirstOrDefault(s => s.StartsWith("fn=", StringComparison.OrdinalIgnoreCase)) is { Length: > 3 } fn ? fn[3..] + CastTag : null;

    /// <summary>DNS names escape special characters as \DDD (decimal), e.g. a space as \032; undo that for display.</summary>
    public static string Unescape(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"\\(\d{3})", m => ((char)int.Parse(m.Groups[1].Value)).ToString());

    private static string DisplayName(string instanceName)
    {
        var name = Unescape(instanceName.TrimEnd('.'));
        var at = name.IndexOf('@');
        if (at >= 0) name = name[(at + 1)..];
        const string suffix = "._raop._tcp.local";
        if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            name = name[..^suffix.Length];
        return name;
    }

    public void Dispose()
    {
        _requery.Dispose();
        _mdns.Stop();
        _mdns.Dispose();
    }
}
