using System.Net;
using System.Text;
using LinuxReader.Core.Versioning;

namespace LinuxReader.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v1.3.1", "v1.4.0", true)]
    [InlineData("1.3.1", "1.3.2", true)]
    [InlineData("v1.3.1", "v2.0.0", true)]
    [InlineData("v1.3.1+commit123", "v1.3.1", false)]
    [InlineData("v1.3", "1.3.0", false)]
    [InlineData("v1.4.0-rc.1", "v1.4.0", true)]
    [InlineData("v1.4.0", "v1.4.0-rc.1", false)]
    [InlineData("v1.3.1", "v1.3.0", false)]
    [InlineData("invalid", "v1.4.0", false)]
    [InlineData("v1.3.1", "", false)]
    public void IsNewerVersion_ComparesSemVerTagsAccurately(string current, string candidate, bool expectedNewer)
    {
        bool actual = AppUpdateChecker.IsNewerVersion(current, candidate);
        Assert.Equal(expectedNewer, actual);
    }

    [Fact]
    public void ParseLatestReleaseJson_ParsesValidPayload_AndSanitizesUnsafeUrls()
    {
        const string validJson = """
        {
          "tag_name": "v1.4.0",
          "name": "v1.4.0 - Clipboard & Search",
          "html_url": "https://github.com/NaveenKumarYeluri/linux-reader-windows/releases/tag/v1.4.0",
          "published_at": "2026-12-08T10:00:00Z"
        }
        """;

        ReleaseUpdateInfo? info = AppUpdateChecker.ParseLatestReleaseJson(validJson, "v1.3.1");
        Assert.NotNull(info);
        Assert.Equal("v1.4.0", info.LatestVersionTag);
        Assert.Equal("v1.4.0 - Clipboard & Search", info.ReleaseName);
        Assert.Equal("https://github.com/NaveenKumarYeluri/linux-reader-windows/releases/tag/v1.4.0", info.ReleaseUrl);
        Assert.True(info.IsUpdateAvailable);
        Assert.NotNull(info.PublishedAt);

        const string unsafeUrlJson = """
        {
          "tag_name": "1.3.1",
          "html_url": "https://evil.example.com/fake.exe"
        }
        """;

        ReleaseUpdateInfo? safeInfo = AppUpdateChecker.ParseLatestReleaseJson(unsafeUrlJson, "v1.3.1");
        Assert.NotNull(safeInfo);
        Assert.Equal("v1.3.1", safeInfo.LatestVersionTag);
        Assert.Equal(AppUpdateChecker.ReleasesPageUrl, safeInfo.ReleaseUrl);
        Assert.False(safeInfo.IsUpdateAvailable);

        Assert.Null(AppUpdateChecker.ParseLatestReleaseJson("{not json", "v1.3.1"));
        Assert.Null(AppUpdateChecker.ParseLatestReleaseJson("""{"name": "no tag"}""", "v1.3.1"));
    }

    [Fact]
    public async Task CheckLatestReleaseAsync_HandlesSuccessHttpErrorAndNetworkFailure()
    {
        using var okHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "tag_name": "v1.5.0",
                  "name": "Linux File Reader v1.5.0",
                  "html_url": "https://github.com/NaveenKumarYeluri/linux-reader-windows/releases/tag/v1.5.0"
                }
                """, Encoding.UTF8, "application/json")
        });
        using var okClient = new HttpClient(okHandler);

        ReleaseUpdateCheckResult okResult = await AppUpdateChecker.CheckLatestReleaseAsync("v1.3.1", okClient);
        Assert.True(okResult.Succeeded);
        Assert.NotNull(okResult.Info);
        Assert.True(okResult.Info.IsUpdateAvailable);
        Assert.Equal("v1.5.0", okResult.Info.LatestVersionTag);
        Assert.Contains("LinuxReaderWindows/1.3.1", okHandler.LastUserAgent);

        using var rateLimitHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            ReasonPhrase = "rate limit exceeded"
        });
        using var rateLimitClient = new HttpClient(rateLimitHandler);

        ReleaseUpdateCheckResult errResult = await AppUpdateChecker.CheckLatestReleaseAsync("v1.3.1", rateLimitClient);
        Assert.False(errResult.Succeeded);
        Assert.Null(errResult.Info);
        Assert.Contains("403", errResult.ErrorMessage);

        using var offlineHandler = new StubHttpMessageHandler(_ => throw new HttpRequestException("No such host"));
        using var offlineClient = new HttpClient(offlineHandler);

        ReleaseUpdateCheckResult offlineResult = await AppUpdateChecker.CheckLatestReleaseAsync("v1.3.1", offlineClient);
        Assert.False(offlineResult.Succeeded);
        Assert.Contains("No such host", offlineResult.ErrorMessage);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public string LastUserAgent { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(responder(request));
        }
    }
}
