using UweCloud.Core;
using Xunit;

namespace UweCloud.Tests;

public class NextcloudClientTests
{
    [Fact]
    public void StatusLine_KeepsColonsInWindowsPaths()
    {
        Assert.Equal(("OK", @"C:\Sync\E2EE\a.txt"), NextcloudClient.ParseStatusLine(@"STATUS:OK:C:\Sync\E2EE\a.txt"));
        Assert.Equal(("SYNC+SWM", "/home/a/b"), NextcloudClient.ParseStatusLine("STATUS:SYNC+SWM:/home/a/b"));
        Assert.Null(NextcloudClient.ParseStatusLine(@"REGISTER_PATH:C:\Sync"));
    }

    [Fact]
    public void CmdArguments_CarryNoCredentials()
    {
        var args = NextcloudCmd.BuildArguments(@"D:\Kopien\Fotos\", "https://cloud.example.org", "Fotos");
        Assert.Equal(new[] { "--non-interactive", "-h", "--path", "/Fotos", @"D:\Kopien\Fotos", "https://cloud.example.org" }, args);
    }

    static Func<IReadOnlyCollection<string>, CancellationToken, Task<Dictionary<string, string>?>> Answers(params string?[] statuses)
    {
        int call = 0;
        return (paths, _) =>
        {
            var status = statuses[Math.Min(call++, statuses.Length - 1)];
            return Task.FromResult(status == null ? null : paths.ToDictionary(p => p, _ => status));
        };
    }

    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task Upload_IsDone_WhenBusyPathsSettle()
    {
        var outcome = await NextcloudClient.WaitForUploadAsync(new[] { "a" }, default, Answers(null, "NONE", "SYNC", "OK"),
            poll: Fast, quiet: TimeSpan.FromMilliseconds(30), idleLimit: TimeSpan.FromMinutes(5), connectLimit: TimeSpan.FromMinutes(5));
        Assert.Equal(NextcloudClient.UploadOutcome.Done, outcome);
    }

    [Fact]
    public async Task Upload_WithoutVisibleWork_WaitsForTheLongerIdleLimit()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await NextcloudClient.WaitForUploadAsync(new[] { "a" }, default, Answers("OK"),
            poll: Fast, quiet: TimeSpan.Zero, idleLimit: TimeSpan.FromMilliseconds(150), connectLimit: TimeSpan.FromMinutes(5));
        Assert.Equal(NextcloudClient.UploadOutcome.Done, outcome);
        Assert.True(clock.ElapsedMilliseconds >= 140);
    }

    [Fact]
    public async Task Upload_ReportsErrors_AndUnreachableClient()
    {
        Assert.Equal(NextcloudClient.UploadOutcome.Errors, await NextcloudClient.WaitForUploadAsync(new[] { "a" }, default,
            Answers("SYNC", "ERROR"), poll: Fast, quiet: TimeSpan.FromMilliseconds(20)));
        Assert.Equal(NextcloudClient.UploadOutcome.NotReachable, await NextcloudClient.WaitForUploadAsync(new[] { "a" }, default,
            Answers((string?)null), poll: Fast, connectLimit: TimeSpan.FromMilliseconds(40)));
    }
}
