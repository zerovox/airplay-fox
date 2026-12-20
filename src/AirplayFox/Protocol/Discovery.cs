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

    /// <summary>Use our PTP clock: only for non-Apple speakers that advertise it, since Apple ones work with NTP.</summary>
    public bool UsePtp => SupportsPtp && !IsApple;

    // Used as a stable dictionary key / tray menu identity.
    public string Id => $"{Name}|{Address}|{Port}";
}

/// <summary>
/// Bonjour/mDNS discovery of _raop._tcp AirPlay speakers. Mirrors pyatv's
/// raop_service_handler: instance name is "&lt;hex-id&gt;@Device Name._raop._tcp.local.".
/// </summary>
public sealed class Discovery : IDisposable
{
    private const string ServiceType = "_raop._tcp";

    private readonly MulticastService _mdns = new();
    private readonly ServiceDiscovery _sd;
    private readonly Dictionary<string, AirplayDevice> _found = new();
    private readonly Dictionary<string, string[]> _txt = new(StringComparer.OrdinalIgnoreCase); // by instance name; guarded by _found
    private readonly Dictionary<string, (string Target, ushort Port)> _srv = new(StringComparer.OrdinalIgnoreCase); // by instance name
    private readonly Dictionary<string, IPAddress> _addresses = new(StringComparer.OrdinalIgnoreCase); // by host name
    private readonly System.Threading.Timer _requery;

    public event Action<AirplayDevice>? DeviceFound;

    public IReadOnlyCollection<AirplayDevice> Devices
    {
        get { lock (_found) { return _found.Values.ToList(); } }
    }

    public Discovery()
    {
        _sd = new ServiceDiscovery(_mdns);
        _mdns.AnswerReceived += OnAnswer;
        // mDNS responses to a query only arrive once per burst; re-query
        // periodically to catch devices that power on/join later.
        _requery = new System.Threading.Timer(_ => Query(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        _mdns.Start();
        Query();
        _requery.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
    }

    private void Query() => _sd.QueryServiceInstances(ServiceType);

    private void OnAnswer(object? sender, MessageEventArgs e)
    {
        var records = e.Message.Answers.Concat(e.Message.AdditionalRecords).ToList();

        // A response to our _raop._tcp query commonly bundles SRV/A records
        // for *other* services HomePod advertises on the same host
        // (_companion-link._tcp, _airplay._tcp [video/mirroring, not RAOP
        // audio], _hap._tcp, quic) as additional records in the same
        // packet - a normal mDNS optimization, not something specific to
        // our query. Without this filter every one of those showed up in
        // the Devices menu as if it were a real AirPlay-audio target;
        // selecting one would tear down a working session to "connect" to
        // a service that was never a RAOP endpoint at all.
        const string suffix = "." + ServiceType + ".local";
        foreach (var txt in records.OfType<TXTRecord>())
        {
            var name = txt.Name.ToString().TrimEnd('.');
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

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
                if (!instance.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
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
            AirplayDevice device;
            lock (_found)
            {
                var (target, port) = _srv[instance];
                if (!_addresses.TryGetValue(target, out var addr)) continue;
                // No TXT record yet: assume AirPlay 2. A later answer that includes it replaces this entry.
                _txt.TryGetValue(instance, out var strings);
                device = new AirplayDevice(DisplayName(instance), target, port, addr)
                {
                    IsAirPlay1 = strings != null && AirPlay1.IsAirPlay1Only(strings),
                    SupportsRsa = strings != null && AirPlay1.SupportsRsa(strings),
                    SupportsPtp = strings != null && Features.Has(strings, Features.SupportsPtp),
                    SupportsSetPeersX = strings != null && Features.Has(strings, Features.SupportsSetPeersExtendedMessage),
                    IsApple = strings != null && Features.IsAppleModel(strings),
                };
                _found[device.Id] = device;
            }
            DeviceFound?.Invoke(device);
        }
    }

    private static string DisplayName(string instanceName)
    {
        var name = instanceName.TrimEnd('.');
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
