using System.Collections.Concurrent;
using System.Text.Json;

namespace AirplayFox.Protocol.Cast;

/// <summary>
/// Plays a live audio URL on a Cast device (Chromecast, Google Home/Nest speaker, TV or soundbar with Cast built in):
/// connect, launch Google's Default Media Receiver, LOAD the URL as a live stream, then watch for the device ending
/// it. The device fetches the audio from us over HTTP (see <see cref="Audio.WavStreamServer"/>), buffering a couple
/// of seconds on its own terms, which is why Cast has a fixed delay that the latency setting doesn't change.
/// </summary>
public sealed class CastSession : IDisposable
{
    public const string DefaultMediaReceiver = "CC1AD845";
    private const string ConnectionNs = "urn:x-cast:com.google.cast.tp.connection";
    private const string ReceiverNs = "urn:x-cast:com.google.cast.receiver";
    private const string MediaNs = "urn:x-cast:com.google.cast.media";
    private const string SenderId = "sender-0";
    private const string ReceiverId = "receiver-0";
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private CastChannel? _channel;
    private string? _transportId;
    private string? _sessionId;
    private int _requestId;
    private int _died;
    private bool _loaded;
    private string? _lastPlayerState;
    private volatile bool _stopping;

    /// <summary>Raised once when the device stops playing our stream, with the reason.</summary>
    public event Action<string>? Died;
    /// <summary>True when the device was taken over by someone else (another app or cast), so don't reconnect.</summary>
    public bool TakenOver { get; private set; }

    /// <param name="urlFor">Builds the stream URL from the local address the device can reach us on.</param>
    public async Task StartAsync(AirplayDevice device, Func<System.Net.IPAddress, string> urlFor, double? volumePercent, CancellationToken ct)
    {
        _channel = await CastChannel.ConnectAsync(device.Address, device.Port, ct);
        _channel.MessageReceived += OnMessage;
        _channel.Closed += reason => RaiseDied($"connection closed: {reason}");

        await Send(ReceiverId, ConnectionNs, new { type = "CONNECT" });
        _ = Task.Run(HeartbeatLoop);

        var launch = await Request(ReceiverId, ReceiverNs, id => new { type = "LAUNCH", appId = DefaultMediaReceiver, requestId = id }, ct);
        var app = FindApp(launch) ?? throw new InvalidOperationException($"the device did not start the media receiver: {Short(launch)}");
        _transportId = app.GetProperty("transportId").GetString();
        _sessionId = app.GetProperty("sessionId").GetString();
        await Send(_transportId!, ConnectionNs, new { type = "CONNECT" });

        var url = urlFor(_channel.LocalAddress);
        Log.Debug($"cast: {device.Name} loading {url}");
        var load = await Request(_transportId!, MediaNs, id => new
        {
            type = "LOAD",
            requestId = id,
            sessionId = _sessionId,
            autoplay = true,
            media = new
            {
                contentId = url,
                streamType = "LIVE",
                contentType = "audio/wav",
                metadata = new { metadataType = 0, title = "AirplayFox", subtitle = Environment.MachineName },
            },
        }, ct);
        var type = load.GetProperty("type").GetString();
        Log.Debug($"cast: load reply {Short(load)}");
        if (type != "MEDIA_STATUS") throw new InvalidOperationException($"the device refused the stream: {Short(load)}");
        _loaded = true;

        if (volumePercent is { } v) await SetVolumeAsync(v);
    }

    /// <summary>Device volume, 0-100.</summary>
    public Task SetVolumeAsync(double percent) =>
        Send(ReceiverId, ReceiverNs, new { type = "SET_VOLUME", requestId = Interlocked.Increment(ref _requestId), volume = new { level = Math.Clamp(percent, 0, 100) / 100.0 } });

    /// <summary>Stops our receiver app on the device (it goes back to idle), unless someone else has taken it over.</summary>
    public async Task StopAsync()
    {
        _stopping = true;
        if (_channel is null || _sessionId is null || TakenOver) return;
        try
        {
            await Send(ReceiverId, ReceiverNs, new { type = "STOP", sessionId = _sessionId, requestId = Interlocked.Increment(ref _requestId) })
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { /* best effort */ }
    }

    private async Task HeartbeatLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, _cts.Token);
                await Send(ReceiverId, CastChannel.HeartbeatNamespace, new { type = "PING" });
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { RaiseDied($"heartbeat failed: {ex.Message}"); return; }
        }
    }

    private void OnMessage(CastMessage message)
    {
        JsonElement json;
        try { json = JsonDocument.Parse(message.Payload).RootElement.Clone(); }
        catch (JsonException) { return; }
        var type = json.TryGetProperty("type", out var t) ? t.GetString() : null;

        if (json.TryGetProperty("requestId", out var rid) && rid.TryGetInt32(out var id) && id != 0 && _pending.TryRemove(id, out var waiter))
            waiter.TrySetResult(json);

        switch (type)
        {
            case "CLOSE" when message.SourceId == _transportId:
                RaiseDied("the device closed the media receiver");
                break;
            case "RECEIVER_STATUS" when _sessionId != null:
                var ours = FindApp(json);
                if (ours is null || ours.Value.GetProperty("sessionId").GetString() != _sessionId)
                {
                    TakenOver = true;
                    RaiseDied("another app took over the device");
                }
                break;
            case "MEDIA_STATUS" when _loaded && json.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Array:
                foreach (var status in s.EnumerateArray())
                {
                    var state = status.TryGetProperty("playerState", out var ps) ? ps.GetString() : null;
                    if (state != _lastPlayerState)
                    {
                        _lastPlayerState = state;
                        Log.Debug($"cast: player {state}{(status.TryGetProperty("idleReason", out var r) ? $" ({r.GetString()})" : "")}");
                    }
                    if (state != "IDLE" || !status.TryGetProperty("idleReason", out var reason)) continue;
                    var why = reason.GetString();
                    if (why is "INTERRUPTED" or "CANCELLED") TakenOver = true;
                    RaiseDied($"playback ended ({why})");
                }
                break;
        }
    }

    private static JsonElement? FindApp(JsonElement receiverStatus)
    {
        if (!receiverStatus.TryGetProperty("status", out var status) || !status.TryGetProperty("applications", out var apps)) return null;
        foreach (var app in apps.EnumerateArray())
            if (app.TryGetProperty("appId", out var id) && id.GetString() == DefaultMediaReceiver && app.TryGetProperty("transportId", out _))
                return app;
        return null;
    }

    private Task Send(string destination, string ns, object payload) =>
        _channel!.SendAsync(new CastMessage(SenderId, destination, ns, JsonSerializer.Serialize(payload)));

    /// <summary>Sends a request and waits for the reply with the same requestId.</summary>
    private async Task<JsonElement> Request(string destination, string ns, Func<int, object> build, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _requestId);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await Send(destination, ns, build(id));
            return await waiter.Task.WaitAsync(ReplyTimeout, ct);
        }
        catch (TimeoutException) { throw new TimeoutException($"the device did not answer {ns.Split('.').Last()} request {id}"); }
        finally { _pending.TryRemove(id, out _); }
    }

    private static string Short(JsonElement json)
    {
        var text = json.GetRawText();
        return text.Length > 300 ? text[..300] + "..." : text;
    }

    private void RaiseDied(string reason)
    {
        if (_stopping) return;
        if (Interlocked.Exchange(ref _died, 1) == 0) Died?.Invoke(reason);
    }

    public void Dispose()
    {
        _stopping = true;
        _cts.Cancel();
        _channel?.Dispose();
        _cts.Dispose();
    }
}
