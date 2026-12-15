using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CanAnalyzer.App.Infrastructure;
using CanAnalyzer.App.Services;
using Xunit;

namespace CanAnalyzer.Tests;

public sealed class OnlineDiagnosticDetectionTests
{
    [Fact]
    public async Task VerifiedResultIsReusedOnlyUntilTheObjectChanges()
    {
        var handler = new Dashboard();
        using var service = Create(handler);
        service.SetCredentials("tester", "fixture");
        Assert.True((await Query(service)).IsDiagnosticOnly);
        Assert.True((await Query(service)).IsDiagnosticOnly);
        Assert.Equal(1, handler.Reads);
        handler.Version = "2";
        handler.Content[^17] = 0x40; // Only the last frame now carries machine data.
        Assert.False((await Query(service)).IsDiagnosticOnly);
        Assert.False((await Query(service)).IsDiagnosticOnly);
        Assert.Equal(2, handler.Reads);
    }

    [Theory]
    [InlineData("etag")]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("plan")]
    [InlineData("offline")]
    public async Task CannotVerifyMeansVisibleAndRetryable(string failure)
    {
        var handler = new Dashboard { Failure = failure };
        using var service = Create(handler);
        var result = await service.GetLogsAsync("machine", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), default);
        Assert.False(Assert.Single(result.Files).IsDiagnosticOnly);
        Assert.Equal(1, result.UncheckedDiagnosticCandidates);
        handler.Failure = "";
        Assert.True((await Query(service)).IsDiagnosticOnly);
    }

    [Fact]
    public async Task LargeOrExcludedFilesDoNotCauseProbes()
    {
        var handler = new Dashboard { Failure = "excluded" };
        using var service = Create(handler);
        Assert.False((await Query(service)).IsDiagnosticOnly);
        handler.Failure = "large";
        Assert.False((await Query(service)).IsDiagnosticOnly);
        Assert.Equal(0, handler.Plans);
    }

    [Fact]
    public async Task UserCancellationDuringProbingIsNotSwallowed()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Dashboard { Cancel = cts };
        using var service = Create(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query(service, cts.Token));
    }

    private static OnlineLogService Create(Dashboard handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://dashboard.example.test/") });

    private static async Task<OnlineLogFile> Query(OnlineLogService service, CancellationToken token = default) =>
        Assert.Single((await service.GetLogsAsync("machine", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddDays(1), token)).Files);

    private sealed class Dashboard : HttpMessageHandler
    {
        internal readonly byte[] Content = Mdf4DiagnosticClassifierTests.Example(7);
        internal int Reads, Plans;
        internal string Version = "1", Failure = "";
        internal CancellationTokenSource? Cancel;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string key = "test/00000001/00000001.MF4";
            var tag = $"\"{Version}\"";
            var file = new
            {
                key, name = "00000001.MF4", logger = "test", session = "00000001", machine = "machine",
                uploadedAt = DateTimeOffset.UnixEpoch, sizeBytes = Failure == "large" ? 300000 : Content.Length,
                objectVersion = Version, eTag = tag, annotation = new { excluded = Failure == "excluded", reason = "", revision = "r1" }
            };
            if (request.RequestUri!.AbsolutePath == "/api/logs")
                return Json(new { files = new[] { file }, timeBasis = "recording",
                    capabilities = new { annotations = new { available = true, version = 1 }, downloadManifestVersion = 2 } });
            if (request.RequestUri.AbsolutePath == "/api/download-plan")
            {
                Plans++;
                Assert.Equal(HttpMethod.Post, request.Method);
                return Json(new { schemaVersion = 2, files = new[] { new
                {
                    key, archiveName = key, file.sizeBytes, url = "https://storage.example.test/file",
                    objectVersion = Failure == "plan" ? "changed" : Version, eTag = tag,
                    sha256 = Failure == "hash" ? new string('0', 64) : null, annotationRevision = "r1"
                } } });
            }
            Assert.Equal("storage.example.test", request.RequestUri.Host);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(tag, Assert.Single(request.Headers.IfMatch).ToString());
            Reads++;
            Cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            if (Failure == "offline") throw new HttpRequestException();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Failure == "length" ? Content[..^17] : Content)
            };
            response.Headers.ETag = new EntityTagHeaderValue(Failure == "etag" ? "\"stale\"" : tag);
            return Task.FromResult(response);
        }

        private static Task<HttpResponseMessage> Json(object data) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) });
    }
}
