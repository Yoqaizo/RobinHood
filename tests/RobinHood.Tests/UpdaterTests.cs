using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RobinHood.Services;
using Xunit;

namespace RobinHood.Tests;

/// <summary>
/// Self-updater tests with mocked HTTP responses and temporary folders (never the real release server).
/// </summary>
public class UpdaterTests : IDisposable
{
    private readonly string _root;
    private const string Current = "1.0.0";
    private const string Next = "9.9.9";
    private const string InstallerName = "RobinHood-Setup-v9.9.9.exe";
    private const string InstallerUrl = "https://example.test/download/RobinHood-Setup-v9.9.9.exe";
    private const string SumsUrl = "https://example.test/download/SHA256SUMS.txt";

    public UpdaterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "RobinHood_Updater_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------ fake server

    /// <summary>Scriptable HTTP endpoint: release JSON, checksums and a Range/If-Range capable file server.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public string ReleaseJson = "";
        public HttpStatusCode ReleaseStatus = HttpStatusCode.OK;
        public Func<Exception?>? ReleaseFailure;          // thrown for release requests while it returns non-null
        public bool ReleaseHangs;
        public byte[] File = Array.Empty<byte>();
        public string SumsText = "";
        public string ETag = "\"v1\"";
        public bool SupportsRange = true;
        public int FailFileRequestsWithStatus;               // respond with this status N times (see FailFileCount)
        public int FailFileCount;
        public long InterruptAfterBytes = -1;                // first file response breaks after this many bytes
        public int InterruptTimes = 1;
        public readonly ConcurrentQueue<HttpRequestMessage> Requests = new();
        public int ReleaseRequests, FileRequests;
        public long BytesServed;
        public Action? OnFileRequest;
        public bool OmitETagOn206;                            // a proxy that strips validators on resume
        public bool IgnoreIfRange;                           // a server that honours Range even if the file changed

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            string url = request.RequestUri!.ToString();
            if (url.Contains("/releases/latest"))
            {
                Interlocked.Increment(ref ReleaseRequests);
                if (ReleaseHangs) await Task.Delay(Timeout.Infinite, ct);
                var ex = ReleaseFailure?.Invoke();
                if (ex != null) throw ex;
                return new HttpResponseMessage(ReleaseStatus) { Content = new StringContent(ReleaseJson) };
            }
            if (url == SumsUrl)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SumsText) };
            if (url == InstallerUrl)
            {
                Interlocked.Increment(ref FileRequests);
                OnFileRequest?.Invoke();
                if (FailFileCount > 0) { FailFileCount--; return new HttpResponseMessage((HttpStatusCode)FailFileRequestsWithStatus); }

                long from = 0;
                bool partial = false;
                if (SupportsRange && request.Headers.Range?.Ranges.FirstOrDefault() is RangeItemHeaderValue r && r.From.HasValue)
                {
                    bool ifRangeOk = IgnoreIfRange || (request.Headers.IfRange?.EntityTag is EntityTagHeaderValue tag ? tag.ToString() == ETag : request.Headers.IfRange == null);
                    if (ifRangeOk) { from = r.From.Value; partial = true; }
                }
                byte[] body = File.Skip((int)from).ToArray();
                Stream stream = new MemoryStream(body);
                if (InterruptAfterBytes >= 0 && InterruptTimes > 0)
                {
                    InterruptTimes--;
                    stream = new BreakingStream(body, (int)Math.Min(InterruptAfterBytes, body.Length));
                }
                var resp = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new CountingContent(stream, body.Length, n => Interlocked.Add(ref BytesServed, n))
                };
                if (!(partial && OmitETagOn206)) resp.Headers.ETag = EntityTagHeaderValue.Parse(ETag);
                resp.Content.Headers.ContentLength = body.Length;
                if (partial) resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, File.Length - 1, File.Length);
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    /// <summary>Delivers N bytes, then fails like a dropped connection.</summary>
    private sealed class BreakingStream : Stream
    {
        private readonly byte[] _data; private readonly int _breakAt; private int _pos;
        public BreakingStream(byte[] data, int breakAt) { _data = data; _breakAt = breakAt; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _breakAt) throw new IOException("Connection reset (simulated).");
            int n = Math.Min(count, _breakAt - _pos);
            Array.Copy(_data, _pos, buffer, offset, n); _pos += n; return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => _data.Length; public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class CountingContent : HttpContent
    {
        private readonly Stream _s; private readonly long _len; private readonly Action<int> _count;
        public CountingContent(Stream s, long len, Action<int> count) { _s = s; _len = len; _count = count; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] buf = new byte[8192]; int n;
            while ((n = await _s.ReadAsync(buf)) > 0) { _count(n); await stream.WriteAsync(buf.AsMemory(0, n)); }
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new CountingRead(_s, _count));
        protected override bool TryComputeLength(out long length) { length = _len; return true; }
        private sealed class CountingRead : Stream
        {
            private readonly Stream _i; private readonly Action<int> _c;
            public CountingRead(Stream i, Action<int> c) { _i = i; _c = c; }
            public override int Read(byte[] b, int o, int n) { int r = _i.Read(b, o, n); _c(r); return r; }
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => _i.Length; public override long Position { get => _i.Position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] FixtureInstaller() =>
        System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestGame", "fakeinstaller_9.9.9.exe"));

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string ReleaseJson(string tag = "v9.9.9", bool prerelease = false, bool withSums = true, bool withInstaller = true, long size = 1234) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag, draft = false, prerelease, html_url = "https://example.test/release", body = "notes",
            assets = new List<object>()
                .Concat(withInstaller ? new object[] { new { name = $"RobinHood-Setup-{tag}.exe", browser_download_url = InstallerUrl, size } } : Array.Empty<object>())
                .Concat(withSums ? new object[] { new { name = "SHA256SUMS.txt", browser_download_url = SumsUrl, size = 200 } } : Array.Empty<object>())
                .ToArray()
        });

    private (AppUpdateService svc, FakeServer server) Make(string current = Current, string? staging = null)
    {
        var server = new FakeServer();
        var svc = new AppUpdateService(server, current, staging ?? Path.Combine(_root, "Updates"), "https://api.example.test")
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
            DownloadStallTimeout = TimeSpan.FromSeconds(5),
            Delay = (_, ct) => Task.CompletedTask,   // no real waiting in tests
            BaseBackoff = TimeSpan.FromMilliseconds(1)
        };
        return (svc, server);
    }

    private (AppUpdateService svc, FakeServer server, AppUpdateCheckResult info, byte[] file) MakeDownload(string? staging = null)
    {
        var (svc, server) = Make(staging: staging);
        byte[] file = FixtureInstaller();
        server.File = file;
        server.SumsText = $"{Sha(file)}  {InstallerName}\n{new string('0', 64)}  RobinHood-Portable-v9.9.9-win-x64.zip\n";
        var info = new AppUpdateCheckResult
        {
            Status = UpdateCheckStatus.UpdateAvailable, UpdateAvailable = true, CurrentVersion = Current, LatestVersion = Next,
            InstallerFileName = InstallerName, InstallerDownloadUrl = InstallerUrl, InstallerSizeBytes = file.Length, ChecksumsDownloadUrl = SumsUrl
        };
        return (svc, server, info, file);
    }

    // ------------------------------------------------------------------ version semantics

    [Theory]
    [InlineData("1.0.1", "1.0.0", true)]
    [InlineData("v1.1", "1.0.0", true)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.0.10", "1.0.9", true)]        // numeric, not string, comparison
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0", "1.0.0", false)]
    [InlineData("0.9.9", "1.0.0", false)]
    [InlineData("1.1.0-beta", "1.0.0", false)]   // pre-releases are never offered
    [InlineData("1.0.0+build7", "0.9.9", true)]  // build metadata ignored
    [InlineData("latest", "1.0.0", false)]
    [InlineData("1..0", "1.0.0", false)]
    [InlineData("", "1.0.0", false)]
    public void VersionComparison_IsSemanticAndStableOnly(string latest, string current, bool newer) =>
        Assert.Equal(newer, AppUpdateService.IsNewerVersion(latest, current));

    [Fact]
    public void PreRelease_SortsBeforeItsRelease()
    {
        Assert.True(ReleaseVersion.TryParse("1.0.0-rc1", out var rc));
        Assert.True(ReleaseVersion.TryParse("1.0.0", out var rel));
        Assert.True(rc.CompareTo(rel) < 0);
        Assert.False(rc.IsStable);
    }

    // ------------------------------------------------------------------ release check

    [Fact]
    public async Task Check_NoUpdate_WhenLatestEqualsCurrent()
    {
        var (svc, server) = Make();
        server.ReleaseJson = ReleaseJson("v1.0.0");
        var r = await svc.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.UpToDate, r.Status);
        Assert.False(AppUpdateService.ShouldOfferUpdate(r));
    }

    [Fact]
    public async Task Check_NewerStableRelease_IsOffered()
    {
        var (svc, server) = Make();
        server.ReleaseJson = ReleaseJson();
        var r = await svc.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, r.Status);
        Assert.True(AppUpdateService.ShouldOfferUpdate(r));
        Assert.Equal("9.9.9", r.LatestVersion);
        Assert.Equal(InstallerName, r.InstallerFileName);
        Assert.Equal(1234, r.InstallerSizeBytes);
    }

    [Fact]
    public async Task Check_CurrentIsNewerThanRemote_NoUpdate()
    {
        var (svc, server) = Make(current: "10.0.0");   // newer than the remote 9.9.9 (numeric compare)
        server.ReleaseJson = ReleaseJson();
        var r = await svc.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.UpToDate, r.Status);
        Assert.False(AppUpdateService.ShouldOfferUpdate(r));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"tag_name\": \"nightly\", \"assets\": []}")]
    public async Task Check_MalformedOrInvalidMetadata_IsNotOffered(string json)
    {
        var (svc, server) = Make();
        server.ReleaseJson = json;
        var r = await svc.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.InvalidMetadata, r.Status);
        Assert.False(AppUpdateService.ShouldOfferUpdate(r));
    }

    [Fact]
    public async Task Check_PreReleaseOrUnverifiableRelease_IsNotOffered()
    {
        foreach (var json in new[] { ReleaseJson(prerelease: true), ReleaseJson("v9.9.9-beta"), ReleaseJson(withSums: false), ReleaseJson(withInstaller: false), ReleaseJson(size: 0) })
        {
            var (svc, server) = Make();
            server.ReleaseJson = json;
            var r = await svc.CheckForUpdateAsync();
            Assert.Equal(UpdateCheckStatus.InvalidMetadata, r.Status);
            Assert.False(AppUpdateService.ShouldOfferUpdate(r));
        }
    }

    [Fact]
    public async Task Check_NoPublishedRelease_IsNoReleases_NotAnError()
    {
        var (svc, server) = Make();
        server.ReleaseStatus = HttpStatusCode.NotFound;
        var r = await svc.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.NoReleases, r.Status);
        Assert.False(AppUpdateService.ShouldOfferUpdate(r));
    }

    [Fact]
    public async Task Check_NetworkUnavailable_IsAFailure_NotNoUpdate()
    {
        var (svc, server) = Make();
        server.ReleaseFailure = () => new HttpRequestException("down", new SocketException((int)SocketError.NetworkUnreachable));
        var ex = await Assert.ThrowsAsync<UpdateNetworkException>(() => svc.CheckForUpdateAsync());
        Assert.Contains("network", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_DnsFailure_IsReportedAsNetworkFailure()
    {
        var (svc, server) = Make();
        server.ReleaseFailure = () => new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound));
        var ex = await Assert.ThrowsAsync<UpdateNetworkException>(() => svc.CheckForUpdateAsync());
        Assert.Contains("DNS", ex.Message);
    }

    [Fact]
    public async Task Check_Timeout_IsBoundedAndReportedAsFailure()
    {
        var (svc, server) = Make();
        svc.RequestTimeout = TimeSpan.FromMilliseconds(300);
        server.ReleaseHangs = true;
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<UpdateNetworkException>(() => svc.CheckForUpdateAsync());
        Assert.Contains("timed out", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"check took {sw.Elapsed}");
    }

    [Fact]
    public async Task Check_ServerErrorOrRateLimit_IsAFailure()
    {
        foreach (var code in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, HttpStatusCode.Forbidden, (HttpStatusCode)429 })
        {
            var (svc, server) = Make();
            server.ReleaseStatus = code;
            await Assert.ThrowsAsync<UpdateNetworkException>(() => svc.CheckForUpdateAsync());
        }
    }

    // ------------------------------------------------------------------ startup policy

    [Fact]
    public async Task Startup_RetriesExactlyOnce_ThenStopsForTheSession()
    {
        var (svc, server) = Make();
        server.ReleaseFailure = () => new HttpRequestException("offline", new SocketException((int)SocketError.NetworkDown));
        var delays = new List<TimeSpan>();
        svc.Delay = (t, _) => { delays.Add(t); return Task.CompletedTask; };
        var log = new List<string>();

        var result = await svc.CheckOnStartupAsync(log.Add);

        Assert.Null(result);                       // unknown, not "no update"
        Assert.Equal(2, server.ReleaseRequests);   // one attempt + one retry, nothing more
        Assert.Single(delays);
        Assert.Equal(svc.StartupRetryDelay, delays[0]);
        Assert.Equal(3, log.Count);                // two failures + "skipped for this session", no flood
    }

    [Fact]
    public async Task Startup_SucceedsOnTheRetry_AfterOneFailure()
    {
        var (svc, server) = Make();
        server.ReleaseJson = ReleaseJson();
        int calls = 0;
        server.ReleaseFailure = () => Interlocked.Increment(ref calls) == 1 ? new HttpRequestException("blip", new SocketException((int)SocketError.TimedOut)) : null;

        var result = await svc.CheckOnStartupAsync();

        Assert.NotNull(result);
        Assert.True(AppUpdateService.ShouldOfferUpdate(result));
        Assert.Equal(2, server.ReleaseRequests);
    }

    [Fact]
    public async Task Startup_FirstAttemptSucceeds_NoRetry()
    {
        var (svc, server) = Make();
        server.ReleaseJson = ReleaseJson("v1.0.0");
        var result = await svc.CheckOnStartupAsync();
        Assert.Equal(UpdateCheckStatus.UpToDate, result!.Status);
        Assert.Equal(1, server.ReleaseRequests);
    }

    [Fact]
    public void Startup_DoesNotBlockTheCaller()
    {
        var (svc, server) = Make();
        server.ReleaseHangs = true;
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var task = svc.CheckOnStartupAsync(ct: cts.Token);   // as called from the UI thread
        sw.Stop();
        Assert.False(task.IsCompleted);
        Assert.True(sw.ElapsedMilliseconds < 500, $"returned after {sw.ElapsedMilliseconds} ms");
        cts.Cancel();
    }

    // ------------------------------------------------------------------ download

    [Fact]
    public async Task Download_Succeeds_IntoStaging_WithRealThrottledProgress()
    {
        var (svc, server, info, file) = MakeDownload();
        var reports = new ConcurrentQueue<UpdateProgress>();
        var progress = new SyncProgress(reports.Enqueue);

        string path = await svc.DownloadAndVerifyInstallerAsync(info, progress);

        Assert.Equal(Path.Combine(svc.StagingDirectoryFor(Next), InstallerName), path);
        Assert.Equal(file, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".partial"));
        var dl = reports.Where(r => r.Stage == UpdateStage.Downloading).ToList();
        Assert.NotEmpty(dl);
        Assert.Equal(file.Length, dl.Last().BytesDone);                 // real byte counts
        Assert.All(dl, r => Assert.Equal(file.Length, r.BytesTotal));
        Assert.True(reports.Count < 50, $"{reports.Count} progress reports");   // bounded UI updates
        Assert.Contains(reports, r => r.Stage == UpdateStage.Verifying);
    }

    [Fact]
    public async Task Download_Interrupted_ResumesWithRangeAndIfRange()
    {
        var (svc, server, info, file) = MakeDownload();
        server.InterruptAfterBytes = file.Length / 3;

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));
        var fileReqs = server.Requests.Where(r => r.RequestUri!.ToString() == InstallerUrl).ToList();
        Assert.Equal(2, fileReqs.Count);
        Assert.Null(fileReqs[0].Headers.Range);
        Assert.Equal(file.Length / 3, fileReqs[1].Headers.Range!.Ranges.Single().From);
        Assert.Equal(server.ETag, fileReqs[1].Headers.IfRange!.EntityTag!.ToString());
        Assert.True(server.BytesServed < file.Length + file.Length / 2, "resumed instead of downloading everything again");
    }

    [Fact]
    public async Task Download_ServerWithoutRangeSupport_RestartsCleanly()
    {
        var (svc, server, info, file) = MakeDownload();
        server.SupportsRange = false;
        server.InterruptAfterBytes = file.Length / 2;

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Download_FileChangedOnServer_ResumeIsRefused_AndRestartsCleanly()
    {
        var (svc, server, info, file) = MakeDownload();
        server.InterruptAfterBytes = file.Length / 2;
        int n = 0;
        server.OnFileRequest = () => { if (++n == 2) server.ETag = "\"v2\""; };   // different copy on the server now

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));
        Assert.True(server.BytesServed >= file.Length + file.Length / 2, "the stale partial file was not reused");
    }

    [Fact]
    public async Task Download_ChecksumMismatch_IsRejected_AndLeavesNothingToInstall()
    {
        var (svc, server, info, _) = MakeDownload();
        server.SumsText = $"{new string('a', 64)}  {InstallerName}\n";

        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyInstallerAsync(info));

        string dir = svc.StagingDirectoryFor(Next);
        Assert.False(File.Exists(Path.Combine(dir, InstallerName)));
        Assert.Empty(Directory.GetFiles(dir, "*.partial"));
    }

    [Fact]
    public async Task Download_CorruptedPackage_IsRejected()
    {
        var (svc, server, info, file) = MakeDownload();
        byte[] corrupted = (byte[])file.Clone();
        corrupted[corrupted.Length / 2] ^= 0xFF;   // same size, different content
        server.File = corrupted;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Contains("SHA-256", ex.Message);
        Assert.False(File.Exists(Path.Combine(svc.StagingDirectoryFor(Next), InstallerName)));
    }

    [Fact]
    public async Task Download_ValidChecksumButNotARobinHoodInstaller_IsRejected()
    {
        var (svc, server, info, _) = MakeDownload();
        byte[] other = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestGame", "testgame_x64.exe"));
        server.File = other;
        server.SumsText = $"{Sha(other)}  {InstallerName}\n";
        info.InstallerSizeBytes = other.Length;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Contains("not a Robin Hood installer", ex.Message);
    }

    [Fact]
    public async Task Download_MissingChecksums_FailsClosedBeforeDownloading()
    {
        var (svc, server, info, _) = MakeDownload();
        info.ChecksumsDownloadUrl = "";
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Equal(0, server.FileRequests);
    }

    [Fact]
    public async Task Download_UserCancels_KeepsPartial_AndTheNextAttemptResumes()
    {
        var (svc, server, info, file) = MakeDownload();
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Stage == UpdateStage.Downloading && p.BytesDone > 0) cts.Cancel(); });
        server.InterruptAfterBytes = -1;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.DownloadAndVerifyInstallerAsync(info, progress, cts.Token));
        string partial = Path.Combine(svc.StagingDirectoryFor(Next), InstallerName + ".partial");
        Assert.False(File.Exists(Path.Combine(svc.StagingDirectoryFor(Next), InstallerName)));   // nothing installable yet

        // Retry continues from the kept partial file and completes.
        long kept = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        Assert.True(kept > 0, "the downloaded part was kept");
        int requestsBefore = server.FileRequests;
        string path = await svc.DownloadAndVerifyInstallerAsync(info);
        Assert.Equal(file, File.ReadAllBytes(path));
        if (kept < file.Length)
            Assert.Equal(kept, server.Requests.Where(r => r.RequestUri!.ToString() == InstallerUrl).Last().Headers.Range!.Ranges.Single().From);
        else
            Assert.Equal(requestsBefore, server.FileRequests);   // already complete: verified without downloading again
    }

    [Fact]
    public async Task Download_PersistentServerErrors_StopAfterBoundedRetries()
    {
        var (svc, server, info, _) = MakeDownload();
        server.FailFileRequestsWithStatus = 503;
        server.FailFileCount = 100;

        await Assert.ThrowsAsync<IOException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Equal(svc.MaxDownloadAttempts, server.FileRequests);
    }

    [Fact]
    public async Task Download_TransientServerError_IsRetriedWithBackoff()
    {
        var (svc, server, info, file) = MakeDownload();
        server.FailFileRequestsWithStatus = 503;
        server.FailFileCount = 2;
        var delays = new List<TimeSpan>();
        svc.Delay = (t, _) => { delays.Add(t); return Task.CompletedTask; };

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));
        Assert.Equal(2, delays.Count);
        Assert.True(delays[1] > delays[0]);   // exponential backoff
    }

    [Fact]
    public async Task Download_AlreadyVerifiedInstaller_IsReusedWithoutDownloading()
    {
        var (svc, server, info, file) = MakeDownload();
        await svc.DownloadAndVerifyInstallerAsync(info);
        int before = server.FileRequests;
        await svc.DownloadAndVerifyInstallerAsync(info);
        Assert.Equal(before, server.FileRequests);
    }

    // ------------------------------------------------------------------ install plan & recovery

    [Fact]
    public void InstallPlan_InstalledCopy_IsSilentInPlace_AndRelaunches()
    {
        string dir = Path.Combine(_root, "Programs", "Robin Hood");
        var plan = AppUpdateService.PlanInstall(@"C:\stage\setup.exe", @"C:\stage\install.log", Path.Combine(dir, "RobinHood.exe"),
            new[] { new AppUpdateService.InstalledLocation("PerUser", dir + "\\") }, _ => true);
        Assert.True(plan.Silent);
        Assert.False(plan.Elevate);
        Assert.Equal("PerUser", plan.Scope);
        Assert.Contains("/SILENT", plan.Arguments);
        Assert.Contains("/CLOSEAPPLICATIONS", plan.Arguments);
        Assert.Contains("/RHUPDATE=1", plan.Arguments);
        Assert.Contains($"/DIR=\"{dir}\"", plan.Arguments);
    }

    [Fact]
    public void InstallPlan_MachineWideOrUnwritable_RequestsElevationOnly_ThenNeeded()
    {
        string dir = Path.Combine(_root, "PF", "Robin Hood");
        var exe = Path.Combine(dir, "RobinHood.exe");
        Assert.True(AppUpdateService.PlanInstall("s.exe", "l.log", exe, new[] { new AppUpdateService.InstalledLocation("Machine", dir) }, _ => true).Elevate);
        Assert.True(AppUpdateService.PlanInstall("s.exe", "l.log", exe, new[] { new AppUpdateService.InstalledLocation("PerUser", dir) }, _ => false).Elevate);
        Assert.False(AppUpdateService.PlanInstall("s.exe", "l.log", exe, new[] { new AppUpdateService.InstalledLocation("PerUser", dir) }, _ => true).Elevate);
    }

    [Fact]
    public void InstallPlan_PortableCopy_UsesTheNormalWizard()
    {
        var plan = AppUpdateService.PlanInstall("s.exe", "l.log", Path.Combine(_root, "Downloads", "RobinHood.exe"),
            new[] { new AppUpdateService.InstalledLocation("PerUser", Path.Combine(_root, "Programs", "Robin Hood")) }, _ => true);
        Assert.False(plan.Silent);
        Assert.Equal("Portable", plan.Scope);
        Assert.DoesNotContain("/SILENT", plan.Arguments);
        Assert.DoesNotContain("/RHUPDATE", plan.Arguments);
    }

    [Fact]
    public void Recovery_SuccessfulInstall_IsConfirmed_AndOnlyStagingIsCleaned()
    {
        string data = Path.Combine(_root, "AppData", "RobinHood");
        string updates = Path.Combine(data, "Updates");
        Directory.CreateDirectory(updates);
        File.WriteAllText(Path.Combine(data, "library.json"), "[{\"Name\":\"Game\"}]");
        File.WriteAllText(Path.Combine(data, "preferences.json"), "{}");
        Directory.CreateDirectory(Path.Combine(data, "BuiltIn", "Legacy", "abcd1234"));

        var oldSvc = new AppUpdateService(new FakeServer(), "1.0.0", updates);
        Directory.CreateDirectory(oldSvc.StagingDirectoryFor("9.9.9"));
        File.WriteAllText(Path.Combine(oldSvc.StagingDirectoryFor("9.9.9"), AppUpdateService.StagingMarkerName), "");
        File.WriteAllText(Path.Combine(oldSvc.StagingDirectoryFor("9.9.9"), InstallerName), "installer");
        oldSvc.WritePendingUpdate(new PendingUpdate { FromVersion = "1.0.0", ToVersion = "9.9.9", InstallerPath = "x", StartedUtc = DateTime.UtcNow });

        var newSvc = new AppUpdateService(new FakeServer(), "9.9.9", updates);   // the updated app starts
        var (outcome, pending) = newSvc.ResolvePendingUpdate();

        Assert.Equal(PendingUpdateOutcome.Completed, outcome);
        Assert.Equal("1.0.0", pending!.FromVersion);
        Assert.False(Directory.Exists(newSvc.StagingDirectoryFor("9.9.9")));
        Assert.False(File.Exists(Path.Combine(updates, AppUpdateService.PendingUpdateFileName)));
        // User data is never part of an update.
        Assert.Equal("[{\"Name\":\"Game\"}]", File.ReadAllText(Path.Combine(data, "library.json")));
        Assert.True(File.Exists(Path.Combine(data, "preferences.json")));
        Assert.True(Directory.Exists(Path.Combine(data, "BuiltIn", "Legacy", "abcd1234")));
        Assert.Equal(PendingUpdateOutcome.None, newSvc.ResolvePendingUpdate().Outcome);   // reported once
    }

    [Fact]
    public void Recovery_FailedOrCancelledInstall_KeepsPreviousVersion_AndTheVerifiedInstallerForRetry()
    {
        string updates = Path.Combine(_root, "Updates");
        var svc = new AppUpdateService(new FakeServer(), "1.0.0", updates);
        string staged = Path.Combine(svc.StagingDirectoryFor("9.9.9"), InstallerName);
        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        File.WriteAllText(staged, "verified installer");
        svc.WritePendingUpdate(new PendingUpdate { FromVersion = "1.0.0", ToVersion = "9.9.9", InstallerPath = staged, StartedUtc = DateTime.UtcNow });

        // The installer failed/was cancelled: Inno restored the old files, the old version starts again.
        var (outcome, pending) = new AppUpdateService(new FakeServer(), "1.0.0", updates).ResolvePendingUpdate();

        Assert.Equal(PendingUpdateOutcome.NotApplied, outcome);
        Assert.Equal("9.9.9", pending!.ToVersion);
        Assert.True(File.Exists(staged));   // Retry reuses it without downloading again
    }

    [Fact]
    public void Recovery_CleanupRemovesOnlyStagingOfOlderVersions()
    {
        string updates = Path.Combine(_root, "Updates");
        var svc = new AppUpdateService(new FakeServer(), "1.0.0", updates);
        foreach (var v in new[] { "0.9.1", "1.0.0", "1.2.0" })
        {
            Directory.CreateDirectory(svc.StagingDirectoryFor(v));
            File.WriteAllText(Path.Combine(svc.StagingDirectoryFor(v), AppUpdateService.StagingMarkerName), "");
        }
        Directory.CreateDirectory(Path.Combine(updates, "not-a-version"));
        Directory.CreateDirectory(Path.Combine(updates, "0.5.0"));   // looks like a version but was not created by the updater
        File.WriteAllText(Path.Combine(updates, "RobinHood-Setup-v0.9.1.exe"), "from an older RobinHood");

        svc.CleanupStaging();

        Assert.False(Directory.Exists(svc.StagingDirectoryFor("0.9.1")));
        Assert.False(Directory.Exists(svc.StagingDirectoryFor("1.0.0")));
        Assert.True(Directory.Exists(svc.StagingDirectoryFor("1.2.0")));
        Assert.True(Directory.Exists(Path.Combine(updates, "not-a-version")));
        Assert.True(File.Exists(Path.Combine(updates, "RobinHood-Setup-v0.9.1.exe")));
        Assert.True(Directory.Exists(Path.Combine(updates, "0.5.0")));   // unmarked folders are never deleted
    }

    // ------------------------------------------------------------------ review regressions

    [Fact]
    public async Task Download_ResumeAnswerWithoutValidators_KeepsTheOriginalOnes()
    {
        var (svc, server, info, file) = MakeDownload();
        server.InterruptAfterBytes = file.Length / 4;
        server.InterruptTimes = 2;          // the first resumed (206) answer is interrupted too
        server.OmitETagOn206 = true;        // and carries no ETag

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));
        var fileReqs = server.Requests.Where(r => r.RequestUri!.ToString() == InstallerUrl).ToList();
        Assert.True(fileReqs.Count >= 3);
        Assert.All(fileReqs.Skip(1), r => Assert.Equal(server.ETag, r.Headers.IfRange!.EntityTag!.ToString()));   // still resuming
        Assert.True(server.BytesServed < file.Length * 2);
    }

    [Fact]
    public async Task Download_ResumedBytesFromAChangedFile_AreNotJoined()
    {
        var (svc, server, info, file) = MakeDownload();
        server.InterruptAfterBytes = file.Length / 2;
        server.IgnoreIfRange = true;        // a server that honours Range although the file changed
        int n = 0;
        server.OnFileRequest = () => { if (++n == 2) server.ETag = "\"v2\""; };

        string path = await svc.DownloadAndVerifyInstallerAsync(info);

        Assert.Equal(file, File.ReadAllBytes(path));                 // restarted cleanly instead of mixing copies
        Assert.True(server.FileRequests >= 3);
    }

    [Fact]
    public async Task Download_LocalStorageProblem_IsReportedAsSuch_AndNotRetriedAsANetworkError()
    {
        string updates = Path.Combine(_root, "Updates");
        Directory.CreateDirectory(updates);
        var (svc, server, info, _) = MakeDownload(staging: updates);
        File.WriteAllText(svc.StagingDirectoryFor(Next), "a file where the staging folder should be");

        await Assert.ThrowsAsync<UpdateLocalFileException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Equal(0, server.FileRequests);
    }

    [Fact]
    public async Task Download_UnknownSize_FailsClosed()
    {
        var (svc, server, info, _) = MakeDownload();
        info.InstallerSizeBytes = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyInstallerAsync(info));
        Assert.Equal(0, server.FileRequests);
    }

    [Fact]
    public async Task Download_RecordsTheVerifiedHash()
    {
        var (svc, _, info, file) = MakeDownload();
        await svc.DownloadAndVerifyInstallerAsync(info);
        Assert.Equal(Sha(file), info.VerifiedSha256);
    }

    [Fact]
    public void Launch_RefusesAnInstallerThatChangedAfterVerification()
    {
        string fake = Path.Combine(_root, "RobinHood-Setup-v9.9.9.exe");
        File.WriteAllText(fake, "swapped after verification");
        var plan = new UpdateInstallPlan { InstallerPath = fake, Arguments = "/SILENT" };
        var log = new List<string>();
        Assert.False(AppUpdateService.LaunchInstaller(plan, new string('a', 64), log.Add));
        Assert.Contains(log, l => l.Contains("changed after it was verified"));
        Assert.False(AppUpdateService.LaunchInstaller(plan, "not-a-hash", _ => { }));
    }

    [Fact]
    public void InstallPlan_DriveRootInstall_UsesTheWizardInsteadOfASilentInPlaceUpdate()
    {
        var plan = AppUpdateService.PlanInstall("s.exe", "l.log", @"D:\RobinHood.exe",
            new[] { new AppUpdateService.InstalledLocation("PerUser", @"D:\") }, _ => true);
        Assert.False(plan.Silent);
    }

    [Fact]
    public void Check_PicksTheAssetNamedAfterTheTag()
    {
        string json = JsonSerializer.Serialize(new
        {
            tag_name = "v9.9.9.1", draft = false, prerelease = false,
            assets = new object[]
            {
                new { name = "Other-Setup-Tool.exe", browser_download_url = "https://example.test/other.exe", size = 10 },
                new { name = "RobinHood-Setup-v9.9.9.1.exe", browser_download_url = InstallerUrl, size = 1234 },
                new { name = "SHA256SUMS.txt", browser_download_url = SumsUrl, size = 100 }
            }
        });
        var r = AppUpdateService.ParseReleaseJson(json, Current);
        Assert.Equal("RobinHood-Setup-v9.9.9.1.exe", r.InstallerFileName);
    }

    [Theory]
    [InlineData("1.0.0                                             ")]   // Inno pads version-resource strings
    [InlineData(" v1.0.0 ")]
    public void VersionResourcePadding_IsAccepted(string raw)
    {
        Assert.True(ReleaseVersion.TryParse(raw, out var v));
        Assert.Equal("1.0.0", v.ToString());
    }

    [Theory]
    [InlineData("http://127.0.0.1:8765", true)]
    [InlineData("http://localhost:9000/api", true)]
    [InlineData("https://[::1]:443", true)]
    [InlineData("https://api.github.com", false)]
    [InlineData("http://evil.example", false)]
    [InlineData("file:///C:/feed", false)]
    [InlineData("", false)]
    public void FeedOverride_IsOnlyHonouredForALocalTestServer(string value, bool accepted) =>
        Assert.Equal(accepted, AppUpdateService.AcceptFeedOverride(value) != null);

    /// <summary>IProgress that runs inline (no SynchronizationContext hop), for deterministic tests.</summary>
    private sealed class SyncProgress : IProgress<UpdateProgress>
    {
        private readonly Action<UpdateProgress> _a;
        public SyncProgress(Action<UpdateProgress> a) { _a = a; }
        public void Report(UpdateProgress value) => _a(value);
    }
}
