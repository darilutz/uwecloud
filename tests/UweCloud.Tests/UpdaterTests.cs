using System.Net;
using UweCloud.Core;
using Xunit;

namespace UweCloud.Tests;

public class UpdaterTests
{
    const string Url = "https://github.com/darilutz/uwecloud/releases/download/v1.2.0/UweCloud.exe";

    static string Release(string tag, string url, string name = "UweCloud.exe", string digest = "") =>
        $"{{\"tag_name\":\"{tag}\",\"assets\":[{{\"name\":\"other.zip\",\"browser_download_url\":\"https://github.com/x\"}}," +
        $"{{\"name\":\"{name}\",\"browser_download_url\":\"{url}\"{digest}}}]}}";

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("1.0.0+abc123", "1.0.0")]
    [InlineData("v2", "2.0.0")]
    public void Versions_AreReadFromTags(string text, string expected) => Assert.Equal(Version.Parse(expected), Updater.ParseVersion(text));

    [Fact]
    public void Release_IsOfferedOnlyWhenNewer_AndOnlyFromThisProject()
    {
        var current = new Version(1, 1, 0);
        var update = Updater.ParseRelease(Release("v1.2.0", Url, digest: ",\"digest\":\"sha256:ABC\""), current);
        Assert.Equal(new UpdateInfo(current, new Version(1, 2, 0), Url, "ABC"), update);

        Assert.Null(Updater.ParseRelease(Release("v1.1.0", Url), current));
        Assert.Null(Updater.ParseRelease(Release("v1.0.9", Url), current));
        Assert.Null(Updater.ParseRelease(Release("v1.2.0", "https://example.org/UweCloud.exe"), current));
        Assert.Null(Updater.ParseRelease(Release("v1.2.0", Url, name: "Setup.exe"), current));
        Assert.Null(Updater.ParseRelease("{\"message\":\"Not Found\"}", current));
    }

    [Fact]
    public async Task Check_ReturnsNull_WhenGitHubSaysNo()
    {
        var fake = new FakeServer { Respond = (_, _) => (HttpStatusCode.NotFound, "{}") };
        Assert.Null(await Updater.CheckAsync(new Version(1, 0, 0), fake));
        Assert.Equal("https://api.github.com/repos/darilutz/uwecloud/releases/latest", fake.Requests.Single().Url);
    }

    [Fact]
    public void Swap_KeepsTheOldExeUntilCleanup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uwecloud-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "UweCloud.exe");
            File.WriteAllText(exe, "alt");
            File.WriteAllText(exe + ".new", "neu");
            Updater.Swap(exe, exe + ".new");
            Assert.Equal("neu", File.ReadAllText(exe));
            Assert.Equal("alt", File.ReadAllText(exe + ".old"));
            Updater.CleanupOld(exe);
            Assert.False(File.Exists(exe + ".old"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
