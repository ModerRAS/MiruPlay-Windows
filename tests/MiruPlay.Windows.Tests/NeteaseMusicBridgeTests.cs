using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class NeteaseMusicBridgeTests
{
    private const string SnapshotJson = "{\"revision\":5,\"observedAt\":1700000000000,\"phase\":\"playing\",\"track\":{\"id\":\"123\",\"name\":\"Example\",\"artists\":[{\"id\":\"7\",\"name\":\"Artist\"}],\"artistLine\":\"Artist\",\"album\":{\"id\":\"8\",\"name\":\"Record\",\"coverUrl\":\"https://p1.music.126.net/fixture.jpg\"},\"durationMs\":200000,\"coverUrl\":\"https://p1.music.126.net/fixture.jpg\"},\"playId\":\"play-1\",\"progress\":{\"positionMs\":12000,\"sampledAt\":1700000000000},\"queue\":{\"index\":2,\"total\":31,\"canGoNext\":true,\"canGoPrevious\":true},\"mode\":\"0\",\"context\":{\"id\":\"daily\",\"title\":\"每日推荐\"}}";

    [Fact]
    public async Task LoopbackHostHandlesHandshakeEventsVersionOrderingAndTypedCommands()
    {
        var port = FreeLoopbackPort();
        await using var bridge = new NeteaseMusicBridge(port);
        Assert.Equal(NeteaseBridgeConnectionState.Stopped, bridge.State);
        await bridge.StartAsync();
        Assert.Equal(NeteaseBridgeConnectionState.WaitingForPlugin, bridge.State);
        Assert.Equal($"ws://127.0.0.1:{port}/netease", bridge.Endpoint);

        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(new Uri(bridge.Endpoint), timeout.Token);
        await WaitUntilAsync(() => bridge.State == NeteaseBridgeConnectionState.Connected, timeout.Token);
        Assert.Equal(NeteaseBridgeConnectionState.Connected, bridge.State);

        await SendTextAsync(socket, "{\"v\":1,\"type\":\"hello\",\"role\":\"netease-betterncm\",\"runtime\":{\"adapter\":\"fixture\",\"appVersion\":\"3.1.41.205564\"}}", timeout.Token);
        await WaitUntilAsync(() => bridge.State == NeteaseBridgeConnectionState.Ready, timeout.Token);
        Assert.True(bridge.IsReady);
        Assert.Equal("3.1.41.205564", bridge.AppVersion);

        var received = new List<NeteasePlaybackSnapshot>();
        var firstEvent = new TaskCompletionSource<NeteasePlaybackSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PlaybackChanged += (_, snapshot) => { lock (received) received.Add(snapshot); firstEvent.TrySetResult(snapshot); };

        // Malformed frames and wrong protocol versions must not take down the session.
        await SendTextAsync(socket, "not json", timeout.Token);
        await SendTextAsync(socket, "{\"v\":\"wrong\",\"type\":\"event\"}", timeout.Token);
        await SendTextAsync(socket, "{\"v\":1,\"type\":\"event\",\"event\":\"playback\",\"data\":" + SnapshotJson + "}", timeout.Token);
        var accepted = await firstEvent.Task.WaitAsync(timeout.Token);
        Assert.Equal(5, accepted.Revision);
        Assert.Equal("playing", accepted.Phase);
        Assert.Equal("123", accepted.Track?.Id);
        Assert.Equal("Artist", accepted.Track?.ArtistLine);
        Assert.Equal("Record", accepted.Track?.Album.Name);
        Assert.Equal(200000, accepted.Track?.DurationMs);
        Assert.Equal(12000, accepted.Progress?.PositionMs);
        Assert.Equal(new NeteaseQueueSummary(2, 31, true, true), accepted.Queue);
        Assert.Equal("每日推荐", accepted.Context?.Title);
        Assert.Same(accepted, bridge.Snapshot);

        await SendTextAsync(socket, "{\"v\":1,\"type\":\"event\",\"event\":\"playback\",\"data\":" + SnapshotJson.Replace("\"revision\":5", "\"revision\":4").Replace("\"phase\":\"playing\"", "\"phase\":\"paused\"") + "}", timeout.Token);
        await Task.Delay(120, timeout.Token);
        lock (received) Assert.Single(received);
        Assert.Equal("playing", bridge.Snapshot?.Phase);

        var request = bridge.NextAsync();
        using var requestDocument = await ReceiveJsonAsync(socket, timeout.Token);
        var root = requestDocument.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("request", root.GetProperty("type").GetString());
        Assert.Equal("playback.next", root.GetProperty("method").GetString());
        var id = root.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        var responseSnapshot = SnapshotJson.Replace("\"revision\":5", "\"revision\":7").Replace("\"phase\":\"playing\"", "\"phase\":\"paused\"");
        await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + id + "\",\"ok\":true,\"result\":" + responseSnapshot + "}", timeout.Token);
        var next = await request.WaitAsync(timeout.Token);
        Assert.Equal(7, next.Revision);
        Assert.Equal("paused", next.Phase);

        var rejected = bridge.SetPausedAsync(false);
        using var secondDocument = await ReceiveJsonAsync(socket, timeout.Token);
        var errorId = secondDocument.RootElement.GetProperty("id").GetString();
        await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + errorId + "\",\"ok\":false,\"error\":{\"code\":\"NOT_PAUSED\",\"message\":\"网易云当前不处于暂停状态\",\"retryable\":false}}", timeout.Token);
        var failure = await Assert.ThrowsAsync<NeteaseBridgeException>(() => rejected.WaitAsync(timeout.Token));
        Assert.Equal("NOT_PAUSED", failure.Code);
        Assert.Contains("暂停", failure.Message);

        // Extended controller intents stay explicit, typed and round-trip the authoritative result.
        var modeTask = bridge.SetModeAsync("playRandom");
        using (var modeRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var modeRoot = modeRequest.RootElement; Assert.Equal("playback.setMode", modeRoot.GetProperty("method").GetString()); Assert.Equal("playRandom", modeRoot.GetProperty("params").GetProperty("mode").GetString());
            var response = SnapshotJson.Replace("\"revision\":5", "\"revision\":8").Replace("\"mode\":\"0\"", "\"mode\":\"playRandom\",\"liked\":true,\"volume\":0.65");
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + modeRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + response + "}", timeout.Token);
        }
        var changed = await modeTask.WaitAsync(timeout.Token);
        Assert.Equal("playRandom", changed.Mode); Assert.True(changed.Liked); Assert.Equal(0.65, changed.Volume);

        var seekTask = bridge.SeekAsync(45000);
        using (var seekRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var seekRoot = seekRequest.RootElement; Assert.Equal("playback.seek", seekRoot.GetProperty("method").GetString()); Assert.Equal(45000, seekRoot.GetProperty("params").GetProperty("positionMs").GetInt64());
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + seekRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + SnapshotJson + "}", timeout.Token);
        }
        var sought = await seekTask.WaitAsync(timeout.Token); Assert.Equal("123", sought.Track?.Id); Assert.Equal(12000, sought.Progress?.PositionMs);

        var volumeTask = bridge.SetVolumeAsync(0.85);
        using (var volumeRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var volumeRoot = volumeRequest.RootElement; Assert.Equal("playback.setVolume", volumeRoot.GetProperty("method").GetString()); Assert.Equal(0.85, volumeRoot.GetProperty("params").GetProperty("volume").GetDouble());
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + volumeRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + SnapshotJson + "}", timeout.Token);
        }
        await volumeTask.WaitAsync(timeout.Token);

        var likeTask = bridge.SetLikedAsync(true);
        using (var likeRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var likeRoot = likeRequest.RootElement; Assert.Equal("playback.setLiked", likeRoot.GetProperty("method").GetString()); Assert.True(likeRoot.GetProperty("params").GetProperty("liked").GetBoolean());
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + likeRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + SnapshotJson + "}", timeout.Token);
        }
        await likeTask.WaitAsync(timeout.Token);

        var lyricsTask = bridge.GetLyricsAsync();
        using (var lyricsRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var lyricsRoot = lyricsRequest.RootElement; Assert.Equal("lyrics.get", lyricsRoot.GetProperty("method").GetString());
            const string lyricsJson = "{\"trackId\":\"123\",\"instrumental\":false,\"lines\":[{\"timeMs\":1000,\"text\":\"line\",\"translation\":\"译\"}]}";
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + lyricsRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + lyricsJson + "}", timeout.Token);
        }
        var lyrics = await lyricsTask.WaitAsync(timeout.Token);
        Assert.Equal("123", lyrics.TrackId); Assert.False(lyrics.Instrumental); Assert.Equal(new NeteaseLyricLine(1000, "line", "译"), Assert.Single(lyrics.Lines));

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test done", timeout.Token);
        await WaitUntilAsync(() => bridge.State == NeteaseBridgeConnectionState.WaitingForPlugin, timeout.Token);
        Assert.False(bridge.IsReady);
        Assert.NotNull(bridge.Snapshot); // Retain the last confirmed state for the UI's stale/disconnected status.
        await bridge.DisposeAsync();
        Assert.Equal(NeteaseBridgeConnectionState.Stopped, bridge.State);
        Assert.Null(bridge.Snapshot);
    }

    [Fact]
    public async Task ArtworkFetcherRefusesUnsafeUrisWithoutNetworkAccess()
    {
        using var cache = new NeteaseArtworkCache();
        foreach (var value in new[] { null, string.Empty, "http://p1.music.126.net/cover.jpg", "file:///C:/Windows/win.ini", "https://music.126.net.evil.example/cover.jpg", "https://user:pass@p1.music.126.net/cover.jpg", "https://p1.music.126.net:444/cover.jpg", "https://127.0.0.1/cover.jpg" })
        {
            Assert.False(NeteaseArtworkCache.IsAllowedArtworkUri(value), value ?? "<null>");
            Assert.Null(await cache.LoadAsync(value));
        }
        Assert.True(NeteaseArtworkCache.IsAllowedArtworkUri("https://p1.music.126.net/cover.jpg"));
        Assert.True(NeteaseArtworkCache.IsAllowedArtworkUri("https://music.126.net/cover.jpg"));
    }

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(25, cancellationToken);
        }
    }

    private static Task SendTextAsync(WebSocket socket, string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }
        return JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
    }
}
