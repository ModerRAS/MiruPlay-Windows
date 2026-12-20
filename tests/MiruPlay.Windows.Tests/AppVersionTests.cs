using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class AppVersionTests
{
    [Fact]
    public void CurrentMatchesTheDeclaredProjectVersion()
    {
        var project = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "MiruPlay.Windows", "MiruPlay.Windows.csproj"));
        var declared = Regex.Match(project, "<VersionPrefix>([^<]+)</VersionPrefix>").Groups[1].Value;

        Assert.NotEqual(string.Empty, declared);
        Assert.Equal(declared, AppVersion.Current);
    }

    [Fact]
    public void PublicUserAgentEmbedsTheRunningVersion()
    {
        Assert.Equal($"ModerRAS/MiruPlay-Windows/{AppVersion.Current} (Windows) ({AppVersion.ProjectUrl})", AppVersion.UserAgent);
        Assert.Equal(AppVersion.UserAgent, BangumiOAuthConstants.UserAgent);
    }

    [Fact]
    public async Task NeteaseArtworkRequestsUseTheRunningVersion()
    {
        var handler = new RecordingHandler();
        using var cache = new NeteaseArtworkCache(handler);

        Assert.Null(await cache.LoadAsync("https://p1.music.126.net/cover.jpg"));
        Assert.Equal(AppVersion.UserAgent, handler.UserAgent);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "installer", "MiruPlay.iss")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string UserAgent { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }
}
