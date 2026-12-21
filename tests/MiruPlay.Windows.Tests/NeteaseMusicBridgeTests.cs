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

        var roamTask = bridge.PlayPrivateRoamAsync();
        using (var roamRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var roamRoot = roamRequest.RootElement; Assert.Equal("playback.playRoam", roamRoot.GetProperty("method").GetString());
            var roamJson = SnapshotJson.Replace("\"revision\":5", "\"revision\":9").Replace("\"mode\":\"0\"", "\"mode\":\"playFm\"").Replace("\"context\":{\"id\":\"daily\",\"title\":\"每日推荐\"}", "\"context\":{\"id\":\"roam\",\"title\":\"私人漫游\"}");
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + roamRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + roamJson + "}", timeout.Token);
        }
        var roaming = await roamTask.WaitAsync(timeout.Token); Assert.Equal("playFm", roaming.Mode); Assert.Equal("roam", roaming.Context?.Id); Assert.Equal("私人漫游", roaming.Context?.Title);

        var homeTask = bridge.GetHomeAsync();
        using (var homeRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var homeRoot = homeRequest.RootElement; Assert.Equal("catalog.home", homeRoot.GetProperty("method").GetString());
            const string homeJson = "{\"radarTitle\":\"私人雷达\",\"radarPlaylists\":[{\"id\":\"radar-1\",\"name\":\"Fixture Radar\",\"coverUrl\":\"https://p1.music.126.net/radar.jpg\",\"creator\":\"Fixture Radio\",\"trackCount\":35,\"subscribed\":false}],\"primaryRadarId\":\"radar-1\",\"likedCount\":3,\"likedCoverUrl\":\"https://p1.music.126.net/liked.jpg\",\"createdPlaylists\":[{\"id\":\"mine-1\",\"name\":\"Fixture Owned\",\"coverUrl\":\"https://p1.music.126.net/owned.jpg\",\"creator\":\"Owner\",\"trackCount\":2,\"subscribed\":false}],\"subscribedPlaylists\":[{\"id\":\"fav-1\",\"name\":\"Fixture Followed\",\"coverUrl\":\"https://p1.music.126.net/followed.jpg\",\"creator\":\"Collector\",\"trackCount\":9,\"subscribed\":true}]}";
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + homeRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + homeJson + "}", timeout.Token);
        }
        var home = await homeTask.WaitAsync(timeout.Token);
        Assert.Equal("radar-1", home.PrimaryRadarId); Assert.Equal(3, home.LikedCount); Assert.Equal("Fixture Radar", Assert.Single(home.RadarPlaylists).Name);
        var owned = Assert.Single(home.CreatedPlaylists); Assert.Equal("mine-1", owned.Id); Assert.Equal("Fixture Owned", owned.Name); Assert.Equal("Owner", owned.Creator); Assert.False(owned.Subscribed);
        var followed = Assert.Single(home.SubscribedPlaylists); Assert.Equal("fav-1", followed.Id); Assert.Equal(9, followed.TrackCount); Assert.Equal("Collector", followed.Creator); Assert.True(followed.Subscribed);

        var likedTask = bridge.GetLikedAsync(50, 25);
        using (var likedRequest = await ReceiveJsonAsync(socket, timeout.Token))
        {
            var likedRoot = likedRequest.RootElement; Assert.Equal("catalog.liked", likedRoot.GetProperty("method").GetString()); Assert.Equal(50, likedRoot.GetProperty("params").GetProperty("offset").GetInt32()); Assert.Equal(25, likedRoot.GetProperty("params").GetProperty("limit").GetInt32());
            const string likedJson = "{\"handle\":\"liked\",\"title\":\"我喜欢的音乐\",\"tracks\":[{\"id\":\"123\",\"name\":\"Example\",\"artists\":[{\"id\":\"7\",\"name\":\"Artist\"}],\"artistLine\":\"Artist\",\"album\":{\"id\":\"8\",\"name\":\"Record\",\"coverUrl\":\"https://p1.music.126.net/fixture.jpg\"},\"durationMs\":200000,\"coverUrl\":\"https://p1.music.126.net/fixture.jpg\"}],\"offset\":50,\"nextOffset\":51,\"total\":52,\"hasMore\":true}";
            await SendTextAsync(socket, "{\"v\":1,\"type\":\"response\",\"id\":\"" + likedRoot.GetProperty("id").GetString() + "\",\"ok\":true,\"result\":" + likedJson + "}", timeout.Token);
        }
        var liked = await likedTask.WaitAsync(timeout.Token);
        Assert.Equal("liked", liked.Handle); Assert.Equal("我喜欢的音乐", liked.Title); Assert.Equal(50, liked.Offset); Assert.Equal(51, liked.NextOffset); Assert.Equal(52, liked.Total); Assert.True(liked.HasMore); Assert.Equal("Artist", liked.Tracks[0].ArtistLine);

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
