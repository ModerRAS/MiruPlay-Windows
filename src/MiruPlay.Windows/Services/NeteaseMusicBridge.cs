using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MiruPlay.Windows.Services;

public enum NeteaseBridgeConnectionState { Stopped, WaitingForPlugin, Connected, Ready, Faulted }

public sealed class NeteaseBridgeException : Exception
{
    public NeteaseBridgeException(string code, string message, Exception? inner = null) : base(message, inner) { Code = code; }
    public string Code { get; }
}

public sealed record NeteaseArtist(string Id, string Name);
public sealed record NeteaseAlbum(string Id, string Name, string CoverUrl);
public sealed record NeteaseTrack(string Id, string Name, IReadOnlyList<NeteaseArtist> Artists, string ArtistLine, NeteaseAlbum Album, long DurationMs, string CoverUrl);
public sealed record NeteaseProgress(long PositionMs, long SampledAt);
public sealed record NeteaseQueueSummary(int Index, int Total, bool CanGoNext, bool CanGoPrevious);
public sealed record NeteasePlaybackContext(string Id, string Title);
public sealed record NeteasePlaybackSnapshot(long Revision, long ObservedAt, string Phase, NeteaseTrack? Track, string? PlayId = null, NeteaseProgress? Progress = null, NeteaseQueueSummary? Queue = null, string? Mode = null, NeteasePlaybackContext? Context = null, bool? Liked = null, double? Volume = null);
public sealed record NeteaseLyricLine(long TimeMs, string Text, string Translation);
public sealed record NeteaseLyrics(string TrackId, IReadOnlyList<NeteaseLyricLine> Lines, bool Instrumental);
public sealed record NeteasePlaylist(string Id, string Name, string CoverUrl, string Creator, int TrackCount, bool Subscribed);
public sealed record NeteasePlaylistPage(IReadOnlyList<NeteasePlaylist> Items, int Offset, int NextOffset, bool HasMore);
public sealed record NeteaseDailyMusic(string Handle, string Title, IReadOnlyList<NeteaseTrack> Tracks, int Total);
public sealed record NeteaseHome(string RadarTitle, IReadOnlyList<NeteasePlaylist> RadarPlaylists, string PrimaryRadarId, int LikedCount, string LikedCoverUrl, IReadOnlyList<NeteasePlaylist> CreatedPlaylists, IReadOnlyList<NeteasePlaylist> SubscribedPlaylists);
public sealed record NeteaseLikedPage(string Handle, string Title, IReadOnlyList<NeteaseTrack> Tracks, int Offset, int NextOffset, int Total, bool HasMore);
public sealed record NeteaseSearchPage(string Handle, string Query, IReadOnlyList<NeteaseTrack> Tracks, int Offset, int NextOffset, int Total, bool HasMore);
public sealed record NeteasePlaylistTracks(string Handle, NeteasePlaylist Playlist, IReadOnlyList<NeteaseTrack> Tracks, int Offset, int NextOffset, int Total, bool HasMore);
public sealed record NeteaseQueuePage(IReadOnlyList<NeteaseQueueTrack> Tracks, int Offset, int NextOffset, int Total, int CurrentIndex);
public sealed record NeteaseQueueTrack(int QueueIndex, string Id, string Name, IReadOnlyList<NeteaseArtist> Artists, string ArtistLine, long DurationMs, string CoverUrl = "", string AlbumName = "");
public sealed record NeteasePlayStarted(NeteasePlaybackSnapshot Snapshot, string StartedTrackId);

/// <summary>Loopback-only WebSocket host and typed client for the BetterNCM bridge. No pairing token is used by design; only loopback binding is accepted.</summary>
public sealed class NeteaseMusicBridge : IAsyncDisposable
{
    public const int DefaultPort = 9979;
    public const int ProtocolVersion = 1;
    public const string Path = "/netease";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private readonly int _port;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private WebApplication? _app;
    private WebSocket? _socket;
    private long _lastRevision = -1;
    private NeteaseBridgeConnectionState _state = NeteaseBridgeConnectionState.Stopped;
    private string? _appVersion;
    private bool _disposed;
    private Task? _starting;

    public NeteaseMusicBridge(int port = DefaultPort) { _port = port; }
    public event EventHandler? ConnectionChanged;
    public event EventHandler<NeteasePlaybackSnapshot>? PlaybackChanged;
    public NeteaseBridgeConnectionState State { get { lock (_gate) return _state; } }
    public string? AppVersion { get { lock (_gate) return _appVersion; } }
    public NeteasePlaybackSnapshot? Snapshot { get { lock (_gate) return _snapshot; } }
    private NeteasePlaybackSnapshot? _snapshot;
    public bool IsReady => State == NeteaseBridgeConnectionState.Ready;
    public string Endpoint => $"ws://127.0.0.1:{_port}{Path}";

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_app is not null) return Task.CompletedTask;
            return _starting ??= StartCoreAsync(cancellationToken);
        }
    }
    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(_port));
            app = builder.Build();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
            app.Map(Path, AcceptAsync);
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            bool disposed; lock (_gate) { disposed = _disposed; if (!disposed) _app = app; }
            if (disposed) { await app.DisposeAsync().ConfigureAwait(false); throw new ObjectDisposedException(nameof(NeteaseMusicBridge)); }
            SetState(NeteaseBridgeConnectionState.WaitingForPlugin, version: null);
        }
        catch
        {
            if (app is not null) { try { await app.DisposeAsync().ConfigureAwait(false); } catch { } }
            if (!_disposed) SetState(NeteaseBridgeConnectionState.Faulted, version: null);
            throw;
        }
        finally { lock (_gate) _starting = null; }
    }

    private async Task AcceptAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Connection.RemoteIpAddress is not { } remote || !System.Net.IPAddress.IsLoopback(remote))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var old = Interlocked.Exchange(ref _socket, socket);
        if (old is not null && old != socket) { try { await old.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bridge reconnected", context.RequestAborted).ConfigureAwait(false); } catch { } }
        lock (_gate) { _lastRevision = -1; _appVersion = null; _snapshot = null; }
        SetState(NeteaseBridgeConnectionState.Connected, version: null);
        try { await ReceiveLoopAsync(socket, context.RequestAborted).ConfigureAwait(false); }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            bool wasCurrent = ReferenceEquals(Interlocked.CompareExchange(ref _socket, null, socket), socket);
            if (wasCurrent)
            {
                FailPending("网易云桥接连接已断开");
                SetState(_disposed ? NeteaseBridgeConnectionState.Stopped : NeteaseBridgeConnectionState.WaitingForPlugin, version: null);
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None).ConfigureAwait(false); break; }
            if (result.MessageType != WebSocketMessageType.Text) continue;
            message.Write(buffer, 0, result.Count);
            if (message.Length > 512 * 1024) { await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", CancellationToken.None).ConfigureAwait(false); break; }
            if (!result.EndOfMessage) continue;
            var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length)); message.SetLength(0);
            if (ReferenceEquals(_socket, socket)) HandleMessage(json);
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("v", out var version) || version.GetInt32() != ProtocolVersion) return;
            if (!root.TryGetProperty("type", out var type)) return;
            switch (type.GetString())
            {
                case "hello":
                    if (root.TryGetProperty("role", out var role) && role.GetString() == "netease-betterncm")
                    {
                        var appVersion = root.TryGetProperty("runtime", out var runtime) && runtime.TryGetProperty("appVersion", out var appVer) ? appVer.GetString() : null;
                        SetState(NeteaseBridgeConnectionState.Ready, appVersion);
                    }
                    break;
                case "event":
                    if (root.TryGetProperty("event", out var ev) && ev.GetString() == "playback" && root.TryGetProperty("data", out var data))
                    {
                        var snapshot = data.Deserialize<NeteasePlaybackSnapshot>(JsonOptions);
                        if (snapshot is null) return;
                        NeteasePlaybackSnapshot? accepted;
                        lock (_gate)
                        {
                            if (!_state.Equals(NeteaseBridgeConnectionState.Ready) || snapshot.Revision < _lastRevision) return;
                            _lastRevision = snapshot.Revision; _snapshot = snapshot; accepted = snapshot;
                        }
                        if (accepted is not null) PlaybackChanged?.Invoke(this, accepted);
                    }
                    break;
                case "response":
                    if (!root.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id || !_pending.TryRemove(id, out var waiter)) return;
                    if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                    {
                        var payload = root.TryGetProperty("result", out var result) ? result.Clone() : default;
                        waiter.TrySetResult(payload);
                    }
                    else
                    {
                        var code = "BRIDGE_ERROR"; var text = "网易云桥接操作失败";
                        if (root.TryGetProperty("error", out var error)) { if (error.TryGetProperty("code", out var c)) code = c.GetString() ?? code; if (error.TryGetProperty("message", out var m)) text = m.GetString() ?? text; }
                        waiter.TrySetException(new NeteaseBridgeException(code, text));
                    }
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
    }

    private void SetState(NeteaseBridgeConnectionState state, string? version)
    {
        bool changed; lock (_gate) { changed = _state != state || _appVersion != version; _state = state; _appVersion = version; }
        if (changed) ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }
    private void FailPending(string message)
    {
        foreach (var pair in _pending) if (_pending.TryRemove(pair.Key, out var waiter)) waiter.TrySetException(new NeteaseBridgeException("DISCONNECTED", message));
    }

    public async Task<NeteasePlaybackSnapshot> SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => await SendAsync<NeteasePlaybackSnapshot>("playback.setPaused", new { paused }, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
    public Task<NeteasePlaybackSnapshot> NextAsync(CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.next", new { }, TimeSpan.FromSeconds(6), cancellationToken);
    public Task<NeteasePlaybackSnapshot> PreviousAsync(CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.previous", new { }, TimeSpan.FromSeconds(6), cancellationToken);
    public Task<NeteasePlaybackSnapshot> PlayPrivateRoamAsync(CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.playRoam", new { }, TimeSpan.FromSeconds(9), cancellationToken);
    public Task<NeteasePlaybackSnapshot> SetModeAsync(string mode, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.setMode", new { mode }, TimeSpan.FromSeconds(6), cancellationToken);
    public Task<NeteasePlaybackSnapshot> SeekAsync(long positionMs, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.seek", new { positionMs }, TimeSpan.FromSeconds(6), cancellationToken);
    public Task<NeteasePlaybackSnapshot> SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.setVolume", new { volume }, TimeSpan.FromSeconds(6), cancellationToken);
    public Task<NeteasePlaybackSnapshot> SetLikedAsync(bool liked, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.setLiked", new { liked }, TimeSpan.FromSeconds(8), cancellationToken);
    public Task<NeteaseLyrics> GetLyricsAsync(CancellationToken cancellationToken = default) => SendAsync<NeteaseLyrics>("lyrics.get", new { }, TimeSpan.FromSeconds(12), cancellationToken);
    public Task<NeteasePlayStarted> PlayCollectionAsync(string handle, string startTrackId, CancellationToken cancellationToken = default) => SendAsync<NeteasePlayStarted>("playback.playCollection", new { handle, startTrackId }, TimeSpan.FromSeconds(75), cancellationToken);
    public Task<NeteasePlaybackSnapshot> PlayInQueueAsync(string trackId, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaybackSnapshot>("playback.playInQueue", new { trackId }, TimeSpan.FromSeconds(8), cancellationToken);
    public Task<NeteaseQueuePage> GetQueuePageAsync(int offset, int limit, CancellationToken cancellationToken = default) => SendAsync<NeteaseQueuePage>("queue.page", new { offset, limit }, TimeSpan.FromSeconds(8), cancellationToken);
    public Task<NeteaseDailyMusic> GetDailyAsync(CancellationToken cancellationToken = default) => SendAsync<NeteaseDailyMusic>("catalog.daily", new { }, TimeSpan.FromSeconds(15), cancellationToken);
    public Task<NeteaseHome> GetHomeAsync(CancellationToken cancellationToken = default) => SendAsync<NeteaseHome>("catalog.home", new { }, TimeSpan.FromSeconds(15), cancellationToken);
    public Task<NeteaseLikedPage> GetLikedAsync(int offset, int limit, CancellationToken cancellationToken = default) => SendAsync<NeteaseLikedPage>("catalog.liked", new { offset, limit }, TimeSpan.FromSeconds(25), cancellationToken);
    public Task<NeteasePlaylistPage> GetPlaylistsAsync(int offset, int limit, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaylistPage>("catalog.playlists", new { offset, limit }, TimeSpan.FromSeconds(15), cancellationToken);
    public Task<NeteaseSearchPage> SearchAsync(string query, int offset, int limit, CancellationToken cancellationToken = default) => SendAsync<NeteaseSearchPage>("catalog.search", new { query, offset, limit }, TimeSpan.FromSeconds(15), cancellationToken);
    public Task<NeteasePlaylistTracks> GetPlaylistTracksAsync(string playlistId, int offset, int limit, CancellationToken cancellationToken = default) => SendAsync<NeteasePlaylistTracks>("catalog.playlistTracks", new { playlistId, offset, limit }, TimeSpan.FromSeconds(15), cancellationToken);

    private async Task<T> SendAsync<T>(string method, object parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        WebSocket? socket; if (!IsReady || (socket = _socket) is null) throw new NeteaseBridgeException("NOT_CONNECTED", "等待网易云桥接插件连接");
        var id = Guid.NewGuid().ToString("N"); var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, waiter)) throw new InvalidOperationException("Could not track bridge request.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { v = ProtocolVersion, type = "request", id, method, @params = parameters }, JsonOptions);
        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
            var result = await waiter.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Undefined) throw new NeteaseBridgeException("EMPTY_RESPONSE", "网易云桥接返回了空结果");
            return result.Deserialize<T>(JsonOptions) ?? throw new NeteaseBridgeException("EMPTY_RESPONSE", "网易云桥接返回了无法识别的结果");
        }
        catch (TimeoutException) { throw new NeteaseBridgeException("TIMEOUT", "操作等待超时，请查看网易云当前状态后重试"); }
        catch (JsonException error) { throw new NeteaseBridgeException("INVALID_RESPONSE", "网易云桥接返回了无法识别的数据", error); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { throw new NeteaseBridgeException("DISCONNECTED", "与网易云的连接已断开，请稍后重试", error); }
        finally { _pending.TryRemove(id, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        _lifetime.Cancel(); FailPending("桥接已关闭");
        var ws = Interlocked.Exchange(ref _socket, null);
        if (ws is not null) { try { if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "MiruPlay closing", CancellationToken.None).ConfigureAwait(false); } catch { } try { ws.Dispose(); } catch { } }
        if (_app is not null) { try { await _app.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { } await _app.DisposeAsync().ConfigureAwait(false); _app = null; }
        lock (_gate) { _state = NeteaseBridgeConnectionState.Stopped; _snapshot = null; }
        _lifetime.Dispose(); GC.SuppressFinalize(this);
    }
}
