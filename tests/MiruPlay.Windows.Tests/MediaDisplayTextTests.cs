using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class MediaDisplayTextTests
{
    [Fact]
    public void DecodesRemoteMediaNameStemAndFolder()
    {
        const string url = "https://dav.example.com:8443/dav/%E5%8A%A8%E6%BC%AB/Season%201/%E7%AC%AC%201%20%E9%9B%86%20%5B1080P%5D.mkv?token=a%2Bb#frag";

        Assert.Equal("第 1 集 [1080P].mkv", MediaDisplayText.FileName(url));
        Assert.Equal("第 1 集 [1080P]", MediaDisplayText.FileStem(url));
        Assert.Equal("https://dav.example.com:8443/dav/动漫/Season 1", MediaDisplayText.Location(url));
    }

    [Fact]
    public void StripsQueryAndDecodesRssEnclosurePath()
    {
        const string url = "https://cdn.example.test/%E7%95%AA%E5%89%A7/frieren-02%20%5B1080p%5D.mp4?token=a+b";

        Assert.Equal("frieren-02 [1080p].mp4", MediaDisplayText.FileName(url));
        Assert.Equal("frieren-02 [1080p]", MediaDisplayText.FileStem(url));
        Assert.Equal("https://cdn.example.test/番剧", MediaDisplayText.Location(url));
        Assert.Equal("https://cdn.example.test", MediaDisplayText.Location("https://cdn.example.test/video.mp4"));
    }

    [Fact]
    public void LeavesLocalAndUncFileNamesLiteral()
    {
        const string local = @"S:\动漫\Season 1\100%25 pure.mkv";

        Assert.Equal("100%25 pure.mkv", MediaDisplayText.FileName(local));
        Assert.Equal("100%25 pure", MediaDisplayText.FileStem(local));
        Assert.Equal(@"S:\动漫\Season 1", MediaDisplayText.Location(local));
        Assert.Equal("01.mkv", MediaDisplayText.FileName(@"\\nas.local\anime\01.mkv"));
        Assert.Equal(@"\\nas.local\anime", MediaDisplayText.Location(@"\\nas.local\anime\01.mkv"));
    }

    [Fact]
    public void DecodesOnlyWellFormedSequencesOnce()
    {
        Assert.Equal("100% off.mkv", MediaDisplayText.FileName("https://cdn.test/a/100%25%20off.mkv"));
        Assert.Equal("A1%80.mkv", MediaDisplayText.FileName("https://cdn.test/a/A1%80.mkv"));
        Assert.Equal("%E7%AC%AC1%E9%9B%86.mkv", MediaDisplayText.FileName("https://cdn.test/a/%25E7%25AC%25AC1%25E9%259B%2586.mkv"));
        Assert.Equal("%ZZ+keep.mkv", MediaDisplayText.FileName("https://cdn.test/a/%ZZ+keep.mkv"));
        Assert.Equal("第 1集", MediaDisplayText.DecodeText("%E7%AC%AC%201%E9%9B%86"));
        Assert.Equal("等...5%...真的假的!?", MediaDisplayText.DecodeText("等...5%...真的假的!?"));
    }

    [Fact]
    public void EpisodeAndExtraDisplayNamesDecodeRemotePathsButKeepPlaybackUri()
    {
        const string url = "https://dav.example.com/dav/%E5%8A%A8%E6%BC%AB/Season%201/%E7%AC%AC%2001%20%E9%9B%86.mkv?token=x";
        var episode = new LibraryEpisode(1, "episode", "episode-key", 1, 1, 1, "", url, TimeSpan.FromMinutes(24), []);

        Assert.Equal(url, episode.MediaPath);
        Assert.Equal("第 01 集.mkv", episode.FileName);
        Assert.Equal("第 01 集", episode.DisplayTitle);
        Assert.Equal("第 01 集", episode.VersionLabel);

        var titled = episode with { Title = "%E7%AC%AC%2001%20%E9%9B%86%20%E6%A0%87%E9%A2%98" };
        Assert.Equal("第 01 集 标题", titled.DisplayTitle);

        var extra = new LibraryExtra(1, 1, 1, 1, "%E7%89%B9%E5%85%B8", url, TimeSpan.FromMinutes(2));
        Assert.Equal("特典", extra.DisplayTitle);
        Assert.Equal("第 01 集", (extra with { Title = "" }).DisplayTitle);
    }
}
