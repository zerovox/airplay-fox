using AirplayFox.Audio;
using AirplayFox.Protocol;
using AirplayFox.Protocol.Cast;

namespace AirplayFox;

public enum LinkState { Idle, Tuning, Connecting, Streaming, Reconnecting }

/// <summary>
/// Owns one speaker connection for its whole life: tune, connect, stream, and when the speaker stops answering
/// (Wi-Fi blip, speaker reboot) tear down, back off and reconnect on its own, re-tuning latency each time.
/// </summary>
public sealed class Supervisor : IDisposable
{
    private readonly Settings _settings;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile AirplaySession? _session;
    private volatile CastSession? _cast;
    private static readonly TimeSpan CastFetchTimeout = TimeSpan.FromSeconds(20);

    public LinkState State { get; private set; } = LinkState.Idle;
    public string Detail { get; private set; } = "";
    public AirplayDevice? Device { get; private set; }
    public PumpStats? Stats { get; private set; }
    public int CurrentLatencyMs { get; private set; }
    /// <summary>Retransmit counters of the most recent session (kept after it ends, for diagnostics).</summary>
    public RaopControlClient? LastControl { get; private set; }
    /// <summary>Set before Start to record every packet sent (tests).</summary>
    public Action<byte[]>? Tap { get; set; }
    /// <summary>Looks up a speaker's latest details by Id (null = not seen), so that reconnecting follows it to a new
    /// address or port, e.g. after it restarts.</summary>
    public Func<string, AirplayDevice?>? Locate { get; set; }
    public event Action? Changed;

    public Supervisor(Settings settings) => _settings = settings;

    public void Start(AirplayDevice device)
    {
        Stop();
        Device = device;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(device, _cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(6)); } catch { /* cancelled */ }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
        if (State != LinkState.Idle) Set(LinkState.Idle, "");
        Device = null;
    }

    public async Task SetVolumeAsync(double percent)
    {
        var s = _session;
        if (s != null) try { await s.SetVolumeAsync(percent); } catch (Exception ex) { Log.Warn($"volume: {ex.Message}"); }
        var c = _cast;
        if (c != null) try { await c.SetVolumeAsync(percent); } catch (Exception ex) { Log.Warn($"volume: {ex.Message}"); }
    }

    /// <summary>One Cast connection, from connect until the device stops playing or we're cancelled. Cast devices
    /// fetch the audio themselves from our WAV stream and buffer it their own way, so there's no latency to tune.</summary>
    /// <returns>Whether audio got going, and a reason to stop for good rather than reconnect (null = reconnect).</returns>
    private async Task<(bool Streamed, string? StopReason)> RunCastAsync(AirplayDevice device, CancellationToken ct)
    {
        using var server = new WavStreamServer(Math.Clamp(_settings.CastStreamPort, 0, 65535));
        Log.Debug($"cast stream: serving on TCP port {server.Port}");
        var ring = new PcmRing(RaopAudioContext.SampleRate / 2);
        using var capture = new LoopbackCapture(ring);
        using var pump = new PacketPump(ring, wire => server.WriteWire(wire), 100) { Tap = Tap };
        using var cast = new CastSession();
        var died = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        cast.Died += reason => died.TrySetResult(reason);
        var muted = false;
        var streamed = false;
        try
        {
            Set(LinkState.Connecting, device.Name);
            CurrentLatencyMs = 0;
            Stats = pump.Stats;
            capture.Start();
            pump.Start(); // audio is ready the moment the device asks for the stream
            await cast.StartAsync(device, server.UrlFor, _settings.VolumePercent, ct);
            _cast = cast;
            streamed = true;
            if (_settings.MuteLocal) { LocalMute.Engage(); muted = true; }
            Set(LinkState.Streaming, device.Name);

            // The device fetches the stream itself. If it never does, it can't reach this PC (typically a router or
            // firewall between its network and ours); retrying would only make it chime again, so stop and say so.
            var fetchDeadline = Task.Delay(CastFetchTimeout, ct);
            var finished = await Task.WhenAny(died.Task, fetchDeadline);
            if (finished == fetchDeadline && !ct.IsCancellationRequested && !server.EverStreamed)
            {
                Log.Warn($"cast: {device.Name} accepted the stream but never fetched it from this PC (TCP port {server.Port}) in {CastFetchTimeout.TotalSeconds:0} s. " +
                         $"Something between {device.Address} and this PC (a router, guest/IoT network isolation, or a firewall) " +
                         "is blocking connections from the speaker to the PC.");
                return (false, "the speaker can't reach this PC (see log)");
            }
            if (finished != died.Task) finished = await Task.WhenAny(died.Task, Task.Delay(Timeout.Infinite, ct));
            if (finished == died.Task) Log.Warn($"cast session ended: {await died.Task}");
            return (streamed, cast.TakenOver ? "another app is using the speaker" : null);
        }
        finally
        {
            _cast = null;
            if (muted) LocalMute.Restore();
            await cast.StopAsync();
            Log.Info($"pump: {pump.Stats}; stream clients at end: {server.ClientCount}");
        }
    }

    private void Set(LinkState state, string detail)
    {
        State = state;
        Detail = detail;
        Log.Info($"state: {state} {detail}");
        Changed?.Invoke();
    }

    private async Task RunAsync(AirplayDevice device, CancellationToken ct)
    {
        var backoffS = 1;
        while (!ct.IsCancellationRequested)
        {
            if (Locate?.Invoke(device.Id) is { } latest && latest != device)
            {
                if (!latest.Address.Equals(device.Address) || latest.Port != device.Port)
                    Log.Info($"{device.Name} moved from {device.Address}:{device.Port} to {latest.Address}:{latest.Port}");
                Device = device = latest;
            }

            if (device.IsCast)
            {
                try
                {
                    var (streamed, stopReason) = await RunCastAsync(device, ct);
                    if (streamed) backoffS = 1;
                    if (stopReason != null)
                    {
                        Device = null;
                        Set(LinkState.Idle, stopReason);
                        return;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn($"connection failed: {ex.Message}"); }
                if (ct.IsCancellationRequested) break;
                Set(LinkState.Reconnecting, $"retrying in {backoffS}s");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffS), ct); } catch (OperationCanceledException) { break; }
                backoffS = Math.Min(backoffS * 2, 15);
                continue;
            }

            AirplaySession? session = null;
            LoopbackCapture? capture = null;
            PacketPump? pump = null;
            var muted = false;
            try
            {
                var (fixedMs, fillMs) = _settings.Resolve();
                int latencyMs;
                if (fixedMs is { } f) latencyMs = f;
                else
                {
                    Set(LinkState.Tuning, "measuring the network");
                    latencyMs = await LatencyTuner.TuneOrDefaultAsync(device);
                }
                ct.ThrowIfCancellationRequested();
                CurrentLatencyMs = latencyMs;

                Set(LinkState.Connecting, $"{device.Name}, {latencyMs} ms");
                session = new AirplaySession();
                var sender = await session.StartAsync(device, new SessionOptions(latencyMs, _settings.VolumePercent));
                var died = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Died += reason => died.TrySetResult(reason);
                _session = session;
                LastControl = session.ControlClient;

                var ring = new PcmRing(RaopAudioContext.SampleRate / 2);
                capture = new LoopbackCapture(ring);
                pump = new PacketPump(ring, pcm => sender.SendPacket(pcm), fillMs) { Tap = Tap };
                pump.Failed += ex => session.RaiseDied(ex.Message);
                Stats = pump.Stats;
                capture.Start();
                pump.Start();
                if (_settings.MuteLocal) { LocalMute.Engage(); muted = true; }

                backoffS = 1;
                Set(LinkState.Streaming, $"{device.Name}, {latencyMs} ms");
                var finished = await Task.WhenAny(died.Task, Task.Delay(Timeout.Infinite, ct));
                if (finished == died.Task) Log.Warn($"session died: {await died.Task}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Warn($"connection failed: {ex.Message}"); }
            finally
            {
                _session = null;
                pump?.Dispose();
                capture?.Dispose();
                if (muted) LocalMute.Restore();
                if (session != null)
                {
                    await session.StopAsync();
                    session.Dispose();
                }
                if (pump != null) Log.Info($"pump: {pump.Stats}");
            }

            if (ct.IsCancellationRequested) break;
            Set(LinkState.Reconnecting, $"retrying in {backoffS}s");
            try { await Task.Delay(TimeSpan.FromSeconds(backoffS), ct); } catch (OperationCanceledException) { break; }
            backoffS = Math.Min(backoffS * 2, 15);
        }
    }

    public void Dispose() => Stop();
}
