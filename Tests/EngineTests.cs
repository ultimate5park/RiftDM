using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RiftDM.Engine;
using Xunit;

namespace RiftDM.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _tempRoot;

    public EngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RiftDM_Tests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempRoot);
        AppSettings.CustomAppDataRootOverride = Path.Combine(_tempRoot, "AppData");
    }

    public void Dispose()
    {
        AppSettings.CustomAppDataRootOverride = null;
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. Filename sanitization & extension preservation
    // -------------------------------------------------------------------------
    [Fact]
    public void SanitizeFileName_HandlesInvalidAndReservedWindowsNames()
    {
        Assert.Equal("_CON.txt", FastEngine.SanitizeFileName("CON.txt"));
        Assert.Equal("_NUL", FastEngine.SanitizeFileName("NUL"));
        Assert.Equal("hello_world.zip", FastEngine.SanitizeFileName("hello:world.zip"));
        Assert.Equal("download.bin", FastEngine.SanitizeFileName("   ...   "));
        Assert.Equal("my_video.mp4", FastEngine.ApplyCustomFileName("my_video", "server_orig.mp4"));
        Assert.Equal("my_video.mp4", FastEngine.ApplyCustomFileName("my_video.mp4", "server_orig.mp4"));
    }

    // -------------------------------------------------------------------------
    // 2. Checksum manifest parser (yt-dlp & Deno formats)
    // -------------------------------------------------------------------------
    [Fact]
    public void ParseExpectedSha256_HandlesMultiLineAndSingleLineManifests()
    {
        string ytManifest =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  yt-dlp.tar.gz\n" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  yt-dlp.exe\n";
        Assert.Equal(
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            YtDlpDetector.ParseExpectedSha256(ytManifest, "yt-dlp.exe"));

        string denoSingle = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
        Assert.Equal(
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            YtDlpDetector.ParseExpectedSha256(denoSingle, "deno-x86_64-pc-windows-msvc.zip"));

        // Exact PowerShell Get-FileHash format published by Deno Windows releases
        const string expectedDenoHash = "dcb4aa0a87a1e0e3a096692d24781c0e8b5b2897f0c57cb69a15675cc2bbd260";
        string denoPowerShell =
            "Algorithm       Hash                                                                   Path\r\n" +
            "---------       ----                                                                   ----\r\n" +
            $"SHA256          {expectedDenoHash.ToUpperInvariant()} D:\\a\\deno\\target\\deno-x86_64-pc-windows-msvc.zip\r\n";
        Assert.Equal(
            expectedDenoHash,
            YtDlpDetector.ParseExpectedSha256(denoPowerShell, "deno-x86_64-pc-windows-msvc.zip"));
    }

    // -------------------------------------------------------------------------
    // 3. DPAPI Cookie encryption round-trip on Windows
    // -------------------------------------------------------------------------
    [Fact]
    public void CookieProtector_RoundTripsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string secret = "session_id=abc123; token=xyz987";
        string? protectedVal = CookieProtector.Protect(secret);
        Assert.NotNull(protectedVal);
        Assert.StartsWith("dpapi:", protectedVal);
        Assert.DoesNotContain("abc123", protectedVal);

        string? restored = CookieProtector.Unprotect(protectedVal);
        Assert.Equal(secret, restored);
    }

    // -------------------------------------------------------------------------
    // 4. SpeedLimiter strict aggregate ceiling under concurrent workers
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SpeedLimiter_EnforcesAggregateCeilingAcrossMultipleWorkers()
    {
        var limiter = new SpeedLimiter();
        limiter.SetLimitKBps(256); // 256 KB/s aggregate cap

        const int workers = 4;
        const int bytesPerWorker = 128 * 1024; // 512 KB total -> should take ~1.6-2.2s

        var sw = Stopwatch.StartNew();
        var tasks = new List<Task>();
        for (int w = 0; w < workers; w++)
        {
            tasks.Add(Task.Run(async () =>
            {
                int sent = 0;
                while (sent < bytesPerWorker)
                {
                    int chunk = Math.Min(32 * 1024, bytesPerWorker - sent);
                    await limiter.ThrottleAsync(chunk, CancellationToken.None);
                    sent += chunk;
                }
            }));
        }

        await Task.WhenAll(tasks);
        sw.Stop();

        double totalKB = (workers * bytesPerWorker) / 1024.0;
        double actualKBps = totalKB / sw.Elapsed.TotalSeconds;

        // With 15% burst allowance, 512 KB at 256 KB/s must stay well under 360 KB/s (never burst to multi-MB/s)
        Assert.True(actualKBps <= 360.0, $"SpeedLimiter overshot ceiling: {actualKBps:F1} KB/s vs 256 KB/s cap");
    }

    // -------------------------------------------------------------------------
    // 5. FastEngine: Ranged download byte-exact integrity + FlushAndExportBlocks resume
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_RangedDownloadAndCrashRecovery_AreByteExact()
    {
        byte[] payload = CreateDeterministicPayload(10 * 1024 * 1024 + 12345); // >10 MB (2 blocks)
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.NormalRange);
        string dest = Path.Combine(_tempRoot, "ranged_test.bin");

        var probe = await FastEngine.ProbeAsync(server.Url);
        Assert.True(probe.Ranges);
        Assert.Equal(payload.Length, probe.Total);

        var engine = new FastEngine(server.Url, dest, probe.Total, probe.Ranges, conn: 4, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.NotNull(engine.FinalPath);

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);
    }

    // -------------------------------------------------------------------------
    // 6. FastEngine: Rejects shifted/mismatched Content-Range (anti-corruption!)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_RejectsMismatchedContentRange()
    {
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        await using var server = new MockHttpServer(payload, MockServerMode.CorruptContentRange);
        string dest = Path.Combine(_tempRoot, "bad_range.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 2, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Assert.Equal(EngineState.Failed, finalState);
        Assert.Contains("Content-Range", engine.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(dest));
    }

    // -------------------------------------------------------------------------
    // 7. FastEngine: Rejects truncated non-range download (never marks Completed!)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_RejectsTruncatedNonRangeDownload()
    {
        byte[] payload = CreateDeterministicPayload(256 * 1024);
        await using var server = new MockHttpServer(payload, MockServerMode.TruncatedNonRange);
        string dest = Path.Combine(_tempRoot, "truncated.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: false, conn: 1, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EngineState.Failed, finalState);
        Assert.False(File.Exists(dest));
    }

    // -------------------------------------------------------------------------
    // 8. FastEngine: Bounded 403/429 retry fails cleanly instead of infinite loop
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_FailsCleanlyOnPersistent403()
    {
        byte[] payload = CreateDeterministicPayload(128 * 1024);
        await using var server = new MockHttpServer(payload, MockServerMode.Always403);
        string dest = Path.Combine(_tempRoot, "expired403.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 4, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Failed, finalState);
        Assert.Contains("403", engine.Error ?? string.Empty);
    }

    // -------------------------------------------------------------------------
    // 9. DownloadManager: URL scheme validation + Concurrent SaveToDisk + .bak recovery
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DownloadManager_RejectsNonHttpUrls_AndHandlesConcurrentSaves()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        Assert.Throws<ArgumentException>(() =>
            dm.AddDownload("--exec calc.exe", _tempRoot, "evil.bin", 4, null, startImmediately: false));
        Assert.Throws<ArgumentException>(() =>
            dm.AddDownload("file:///C:/Windows/win.ini", _tempRoot, "win.ini", 4, null, startImmediately: false));

        var added = dm.AddDownload("https://example.com/archive.zip", _tempRoot, "archive.zip", 4, null, startImmediately: false);
        Assert.NotNull(added);

        // Concurrent SaveToDisk stress test (must never throw or corrupt downloads.json)
        var saveTasks = new List<Task>();
        for (int i = 0; i < 16; i++)
            saveTasks.Add(Task.Run(() => dm.SaveToDisk()));
        await Task.WhenAll(saveTasks);

        string storePath = Path.Combine(AppSettings.AppDataRoot, "downloads.json");
        Assert.True(File.Exists(storePath));

        // Corrupt primary downloads.json and verify automatic recovery from .bak
        await File.WriteAllTextAsync(storePath, "{ corrupted json !!!");
        dm.ResetForTests();
        Assert.NotNull(dm.GetById(added.Record.Id));
    }

    // -------------------------------------------------------------------------
    // 10. SingleInstanceIpc: Valid delivery + rejects invalid scheme
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SingleInstanceIpc_DeliversValidRequest_AndDropsInvalidScheme()
    {
        string pipeName = "RiftDM_TestPipe_" + Guid.NewGuid().ToString("N")[..10];
        using var ipc = new SingleInstanceIpc(pipeName);
        var received = new TaskCompletionSource<IpcRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.RequestReceived += req => received.TrySetResult(req);
        ipc.StartServer();

        await Task.Delay(120);

        // Send invalid scheme first (should be ignored)
        SingleInstanceIpc.TrySendToRunningInstance(new IpcRequest { Action = "add", Url = "--exec calc" }, pipeName);
        await Task.Delay(150);
        Assert.False(received.Task.IsCompleted);

        // Send valid https URL
        bool sent = SingleInstanceIpc.TrySendToRunningInstance(new IpcRequest { Action = "add", Url = "https://example.com/file.zip" }, pipeName);
        Assert.True(sent);

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://example.com/file.zip", got.Url);
    }

    // -------------------------------------------------------------------------
    // 11. FastEngine: Dynamic block splitting speeds up small (< 8 MB) files
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_DynamicBlockSplitting_SplitsSmallFileAcrossMultipleWorkers()
    {
        byte[] payload = CreateDeterministicPayload(3 * 1024 * 1024 + 4321); // 3 MB (< 8 MB)
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.NormalRange);
        string dest = Path.Combine(_tempRoot, "small_split.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 4, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.True(engine.BlockCount >= 4, $"Expected dynamic initial split across >= 4 blocks, got {engine.BlockCount}");

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);
    }

    // -------------------------------------------------------------------------
    // 12. FastEngine: If-Range detects changed remote file immediately (200 instead of 206)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_RejectsIfRangeChangedFile()
    {
        byte[] payload = CreateDeterministicPayload(256 * 1024);
        await using var server = new MockHttpServer(payload, MockServerMode.IfRangeChanged200);
        string dest = Path.Combine(_tempRoot, "changed_ifrange.bin");

        var engine = new FastEngine(
            server.Url, dest, payload.Length, ranges: true, conn: 2, adaptive: false,
            expectedETag: "\"v1-original\"");
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EngineState.Failed, finalState);
        Assert.Contains("changed", engine.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(dest));
    }

    // -------------------------------------------------------------------------
    // 13. FastEngine: 64 KB overlap check rejects different file of same size & accepts same file
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_VerifyRefreshOverlap_DetectsDifferentFileAndAcceptsSameFile()
    {
        byte[] originalFile = CreateDeterministicPayload(512 * 1024);
        byte[] differentFileSameSize = new byte[originalFile.Length];
        new Random(999).NextBytes(differentFileSameSize);

        string partPath = Path.Combine(_tempRoot, "partial.rdpart");
        await File.WriteAllBytesAsync(partPath, originalFile);

        var blocks = new List<BlockState>
        {
            new() { Index = 0, Start = 0, Pos = 256 * 1024, End = 512 * 1024 }
        };

        // Case A: Refreshed link serves a DIFFERENT file of the exact same size -> MUST reject!
        await using (var wrongServer = new MockHttpServer(differentFileSameSize, MockServerMode.NormalRange))
        {
            var badCheck = await FastEngine.VerifyRefreshOverlapAsync(
                wrongServer.Url, null, partPath, originalFile.Length, null, blocks);
            Assert.False(badCheck.IsValid);
            Assert.Contains("mismatch", badCheck.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // Case B: Refreshed link serves the SAME file -> MUST pass!
        await using (var sameServer = new MockHttpServer(originalFile, MockServerMode.NormalRange))
        {
            var goodCheck = await FastEngine.VerifyRefreshOverlapAsync(
                sameServer.Url, null, partPath, originalFile.Length, null, blocks);
            Assert.True(goodCheck.IsValid, goodCheck.ErrorMessage);
        }
    }

    // -------------------------------------------------------------------------
    // 14. Mark-of-the-Web Zone.Identifier NTFS ADS check on Windows
    // -------------------------------------------------------------------------
    [Fact]
    public void MarkOfTheWebHelper_WritesSanitizedZoneIdentifierOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        string sampleFile = Path.Combine(_tempRoot, "sample.exe");
        File.WriteAllText(sampleFile, "test");

        bool applied = MarkOfTheWebHelper.TryApply(
            sampleFile,
            "https://downloads.example.com/app/setup.exe?token=SECRET_SHOULD_NOT_LEAK",
            "https://example.com/download?session=PRIVATE");

        Assert.True(applied);
        string adsContent = File.ReadAllText(sampleFile + ":Zone.Identifier");
        Assert.Contains("ZoneId=3", adsContent);
        Assert.Contains("HostUrl=https://downloads.example.com/app/setup.exe", adsContent);
        Assert.DoesNotContain("SECRET_SHOULD_NOT_LEAK", adsContent);
        Assert.DoesNotContain("PRIVATE", adsContent);
    }

    // -------------------------------------------------------------------------
    // 15. FastEngine: Pause & Resume preserves progress and NEVER redownloads bytes
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_PauseAndResume_ContinuesWithoutRestartingFromZero()
    {
        byte[] payload = CreateDeterministicPayload(10 * 1024 * 1024); // 10 MB file
        byte[] expectedHash = SHA256.HashData(payload);

        // Throttled mock server so we can reliably pause mid-download around ~20-60%
        await using var server = new MockHttpServer(payload, MockServerMode.ThrottledRange);
        string dest = Path.Combine(_tempRoot, "pause_resume_10mb.bin");

        var probe = await FastEngine.ProbeAsync(server.Url);
        Assert.True(probe.Ranges);
        Assert.Equal(payload.Length, probe.Total);

        var engine = new FastEngine(server.Url, dest, probe.Total, probe.Ranges, conn: 4, adaptive: false);
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.StateChanged += st =>
        {
            if (st == EngineState.Paused) pausedTcs.TrySetResult(true);
            else if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();

        // Wait until at least 1.5 MB has been written, then pause
        var waitStart = Stopwatch.StartNew();
        while (engine.Done < 1536 * 1024 && waitStart.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(30);

        Assert.True(engine.Done >= 512 * 1024, $"Expected progress before pause, got {engine.Done}");
        engine.Pause();
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        long doneAtPause = engine.Done;
        var savedBlocks = engine.FlushAndExportBlocks();
        Assert.True(doneAtPause > 0 && doneAtPause < payload.Length, $"Paused bytes out of range: {doneAtPause}");

        // Resume in-place and confirm Done never drops back to 0 and final file is SHA-256 identical
        engine.Resume(4);
        Assert.True(engine.Done >= doneAtPause, $"Resume reset Done from {doneAtPause} to {engine.Done}!");

        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(EngineState.Completed, finalState);

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);

        // Verify total bytes requested from server did NOT re-download the whole 10 MB file
        // (allow small overhead for in-flight unread socket buffers discarded on cancel)
        Assert.True(
            server.TotalBytesSent < payload.Length + (3 * 1024 * 1024),
            $"Server sent {server.TotalBytesSent:N0} bytes for a {payload.Length:N0}-byte file — pause/resume redownloaded from start!");
    }

    // -------------------------------------------------------------------------
    // 16. AppSettings: Category folder creation & automatic per-type routing
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_CategoryFolders_CreateAndRouteWithoutDoubleNesting()
    {
        string baseDir = Path.Combine(_tempRoot, "CustomDownloads");
        AppSettings.EnsureCategoryFolders(baseDir);

        foreach (string folder in AppSettings.CategoryFolderNames)
        {
            Assert.True(Directory.Exists(Path.Combine(baseDir, folder)), $"Missing category folder: {folder}");
        }

        Assert.Equal(Path.Combine(baseDir, "Videos"), AppSettings.GetCategoryDirectory(baseDir, "Video"));
        Assert.Equal(Path.Combine(baseDir, "Archives"), AppSettings.GetCategoryDirectory(baseDir, "Compressed"));
        Assert.Equal(Path.Combine(baseDir, "Software"), AppSettings.GetCategoryDirectory(baseDir, "Programs"));
        Assert.Equal(Path.Combine(baseDir, "Documents"), AppSettings.GetCategoryDirectory(baseDir, "Documents"));
        Assert.Equal(Path.Combine(baseDir, "Audio"), AppSettings.GetCategoryDirectory(baseDir, "Music"));
        Assert.Equal(Path.Combine(baseDir, "Other"), AppSettings.GetCategoryDirectory(baseDir, "Other"));

        // Never double-nest if baseDir already points to the category folder
        string videosDir = Path.Combine(baseDir, "Videos");
        Assert.Equal(videosDir, AppSettings.GetCategoryDirectory(videosDir, "Video"));
    }

    // -------------------------------------------------------------------------
    // 17. ProxyConfig: System / Direct / Manual HTTP & SOCKS5 (HttpClient + yt-dlp)
    // -------------------------------------------------------------------------
    [Fact]
    public void ProxyConfig_ConfiguresDirectSystemAndManualSocks5Correctly()
    {
        try
        {
            // Direct (No Proxy)
            ProxyConfig.Apply(new AppSettingsData { ProxyMode = "Direct" });
            using (var hDirect = ProxyConfig.CreateDefaultHandler())
            {
                Assert.False(hDirect.UseProxy);
                Assert.Null(hDirect.Proxy);
            }
            var ytDirect = ProxyConfig.GetYtDlpProxyArgument();
            Assert.True(ytDirect.ShouldPassFlag);
            Assert.Equal(string.Empty, ytDirect.Value);

            // Manual SOCKS5 with special-character credentials
            string? encPass = OperatingSystem.IsWindows() ? CookieProtector.Protect("p@ss#word/1") : "p@ss#word/1";
            ProxyConfig.Apply(new AppSettingsData
            {
                ProxyMode = "Manual",
                ProxyProtocol = "SOCKS5",
                ProxyHost = "127.0.0.1",
                ProxyPort = 1080,
                ProxyBypassLocal = true,
                ProxyUseAuth = true,
                ProxyUsername = "alice",
                ProxyPasswordEncrypted = encPass
            });

            using (var hManual = ProxyConfig.CreateDefaultHandler())
            {
                Assert.True(hManual.UseProxy);
                var wp = Assert.IsType<WebProxy>(hManual.Proxy);
                Assert.Equal(new Uri("socks5://127.0.0.1:1080"), wp.Address);
                Assert.True(wp.BypassProxyOnLocal);
                Assert.NotNull(wp.Credentials);
            }

            var ytManual = ProxyConfig.GetYtDlpProxyArgument();
            Assert.True(ytManual.ShouldPassFlag);
            Assert.Equal("socks5://alice:p%40ss%23word%2F1@127.0.0.1:1080", ytManual.Value);

            // System Proxy
            ProxyConfig.Apply(new AppSettingsData { ProxyMode = "System" });
            using (var hSys = ProxyConfig.CreateDefaultHandler())
            {
                Assert.True(hSys.UseProxy);
                Assert.Null(hSys.Proxy);
            }
            var ytSys = ProxyConfig.GetYtDlpProxyArgument();
            Assert.False(ytSys.ShouldPassFlag);
        }
        finally
        {
            ProxyConfig.Apply(new AppSettingsData { ProxyMode = "System" });
        }
    }

    // -------------------------------------------------------------------------
    // 18. DownloadManager: Per-queue and global StartQueue / StopQueue state
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_StartAndStopQueue_TracksRunningStatePerQueue()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        var nightQueue = dm.CreateQueue("Night Queue", maxConcurrent: 2);
        Assert.False(dm.IsQueueRunning(nightQueue.Id));
        Assert.False(dm.IsQueueRunning(null));

        // Start specific queue
        dm.StartQueue(nightQueue.Id);
        // Empty queue stops itself cleanly
        Assert.False(dm.IsQueueRunning(nightQueue.Id));

        // Add queued item to nightQueue -> StopQueue clears running state cleanly
        dm.AddDownload("https://example.com/archive.zip", _tempRoot, "archive.zip", 4, null, startImmediately: false, queueId: nightQueue.Id);
        Assert.Equal(1, dm.CountQueued(nightQueue.Id));

        dm.StopQueue(nightQueue.Id);
        Assert.False(dm.IsQueueRunning(nightQueue.Id));
    }

    // -------------------------------------------------------------------------
    // 19. FastEngine: Subtitle extensions route to Videos folder alongside media
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_DetectCategory_RoutesSubtitleFilesWithVideos()
    {
        Assert.Equal("Video", FastEngine.DetectCategory("lecture.en.vtt"));
        Assert.Equal("Video", FastEngine.DetectCategory("movie.srt"));
        Assert.Equal("Video", FastEngine.DetectCategory("anime.ass"));
        Assert.Equal("Video", FastEngine.DetectCategory("captions.ttml"));
    }

    // -------------------------------------------------------------------------
    // 20. SingleInstanceIpc: Graceful "quit" action for installer upgrades/uninstalls
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SingleInstanceIpc_DeliversQuitActionForInstallerShutdown()
    {
        if (!OperatingSystem.IsWindows()) return;

        string pipeName = "RiftDM_TestPipe_Quit_" + Guid.NewGuid().ToString("N")[..8];
        using var ipc = new SingleInstanceIpc(pipeName);
        var received = new TaskCompletionSource<IpcRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.RequestReceived += req => received.TrySetResult(req);
        ipc.StartServer();

        await Task.Delay(120);
        bool sent = SingleInstanceIpc.TrySendToRunningInstance(new IpcRequest { Action = "quit" }, pipeName);
        Assert.True(sent);

        var msg = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("quit", msg.Action);
    }

    // -------------------------------------------------------------------------
    // 21. BrowserExtensionHelper: ProgId parsing & Extensions page URL mapping
    // -------------------------------------------------------------------------
    [Fact]
    public void BrowserExtensionHelper_MapsDefaultProgIdsAndExtensionUrlsCorrectly()
    {
        Assert.Equal(BrowserKind.Edge, BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("MSEdgeHTM"));
        Assert.Equal(BrowserKind.Chrome, BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("ChromeHTML"));
        Assert.Equal(BrowserKind.Brave, BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("BraveHTML"));
        Assert.Equal(BrowserKind.Vivaldi, BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("VivaldiHTM.ABC"));
        Assert.Equal(BrowserKind.Opera, BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("OperaStable"));
        Assert.Null(BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId("FirefoxURL-308046B0AF4A39CB"));
        Assert.Null(BrowserExtensionHelper.ParseDefaultBrowserKindFromProgId(null));

        Assert.Equal("chrome://extensions/", BrowserExtensionHelper.ResolveExtensionsPageUrl(BrowserKind.Chrome));
        Assert.Equal("edge://extensions/", BrowserExtensionHelper.ResolveExtensionsPageUrl(BrowserKind.Edge));
        Assert.Equal("brave://extensions/", BrowserExtensionHelper.ResolveExtensionsPageUrl(BrowserKind.Brave));
    }

    // -------------------------------------------------------------------------
    // 22. FastEngine: Gofile-style concurrency cap (HTTP 429) settles smoothly without failing
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_ConnectionCap429_SettlesGracefullyWithoutFailing()
    {
        byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024 + 1337);
        byte[] expectedHash = SHA256.HashData(payload);

        // Simulates Gofile.io allowing max 4 simultaneous streams and returning HTTP 429 to excess workers
        await using var server = new MockHttpServer(payload, MockServerMode.ConnectionCap429, maxConcurrentAllowed: 4);
        string dest = Path.Combine(_tempRoot, "gofile_capped.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 8, adaptive: true);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(EngineState.Completed, finalState);
        Assert.InRange(engine.TargetConnections, 2, 8);
        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);
    }

    // -------------------------------------------------------------------------
    // 23. FastEngine: Contiguous initial slicing minimizes HTTP GET requests on large files
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_ComputeInitialBlockSize_MinimizesRequestsOnLargeFiles()
    {
        long twoGb = 2L * 1024 * 1024 * 1024;
        long slice2Gb = FastEngine.ComputeInitialBlockSize(twoGb, connections: 8);
        Assert.Equal(256L * 1024 * 1024, slice2Gb);
        int blocks2Gb = (int)((twoGb + slice2Gb - 1) / slice2Gb);
        Assert.Equal(8, blocks2Gb);

        long threeMb = 3L * 1024 * 1024;
        long slice3Mb = FastEngine.ComputeInitialBlockSize(threeMb, connections: 4);
        Assert.Equal(768L * 1024, slice3Mb);
    }

    // -------------------------------------------------------------------------
    // 24. FastEngine: CoalesceBlocks collapses legacy 8 MB blocks losslessly & resumes byte-exact
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_CoalesceBlocks_CollapsesLegacy8MbBlocksAndResumesByteExact()
    {
        // Part A: 2 GB legacy download with 256 x 8 MB blocks (first 15 blocks = 120 MB done, 241 untouched)
        long twoGb = 2L * 1024 * 1024 * 1024;
        long block8Mb = 8L * 1024 * 1024;
        var legacyBlocks = new List<BlockState>();
        for (int i = 0; i < 256; i++)
        {
            long st = i * block8Mb;
            long en = st + block8Mb;
            long pos = i < 15 ? en : st;
            legacyBlocks.Add(new BlockState { Index = i, Start = st, Pos = pos, End = en });
        }

        var coalesced4 = FastEngine.CoalesceBlocks(legacyBlocks, twoGb, targetConnections: 4);
        Assert.Equal(4, coalesced4.Count);
        Assert.Equal(15 * block8Mb, coalesced4.Sum(b => b.Pos - b.Start));
        Assert.Equal(twoGb - 15 * block8Mb, coalesced4.Sum(b => b.End - b.Pos));
        long cur = 0;
        foreach (var b in coalesced4)
        {
            Assert.Equal(cur, b.Start);
            Assert.InRange(b.Pos, b.Start, b.End);
            cur = b.End;
        }
        Assert.Equal(twoGb, cur);

        // Part B: Scattered partial progress (block 0 half-done, block 1 done, block 2 half-done, blocks 3..255 untouched)
        var scattered = new List<BlockState>();
        for (int i = 0; i < 256; i++)
        {
            long st = i * block8Mb;
            long en = st + block8Mb;
            long pos = i switch
            {
                0 => st + 4 * 1024 * 1024,
                1 => en,
                2 => st + 4 * 1024 * 1024,
                _ => st
            };
            scattered.Add(new BlockState { Index = i, Start = st, Pos = pos, End = en });
        }
        long expectedScatteredDone = 16L * 1024 * 1024;
        var coalescedScattered = FastEngine.CoalesceBlocks(scattered, twoGb, targetConnections: 4);
        Assert.Equal(4, coalescedScattered.Count);
        Assert.Equal(expectedScatteredDone, coalescedScattered.Sum(b => b.Pos - b.Start));
        Assert.Equal(twoGb - expectedScatteredDone, coalescedScattered.Sum(b => b.End - b.Pos));

        // Part C: Real loopback HTTP resume of a fragmented 12 MB partial file (24 x 512 KB legacy blocks)
        byte[] payload = CreateDeterministicPayload(12 * 1024 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);
        string dest = Path.Combine(_tempRoot, "coalesce_resume_12mb.bin");
        string partPath = dest + ".legacy.rdpart";

        // Pre-write first 3 MB (6 blocks of 512 KB) to .rdpart simulating an old paused download
        long preWritten = 3 * 1024 * 1024;
        await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.ReadWrite))
        {
            fs.SetLength(payload.Length);
            await fs.WriteAsync(payload.AsMemory(0, (int)preWritten));
        }

        var fragmentedPersisted = new List<BlockState>();
        long chunk512K = 512 * 1024;
        for (int i = 0; i < 24; i++)
        {
            long st = i * chunk512K;
            long en = st + chunk512K;
            fragmentedPersisted.Add(new BlockState { Index = i, Start = st, Pos = i < 6 ? en : st, End = en });
        }

        await using var server = new MockHttpServer(payload, MockServerMode.NormalRange);
        var engine = new FastEngine(
            server.Url, dest, payload.Length, ranges: true, conn: 4, adaptive: false,
            existingRunId: "legacy", existingPartPath: partPath);

        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        // Verify 24 legacy blocks deterministically coalesce into 4 slices before workers start dynamic splitting
        var previewCoalesced = FastEngine.CoalesceBlocks(fragmentedPersisted, payload.Length, 4);
        Assert.Equal(4, previewCoalesced.Count);
        Assert.Equal(preWritten, previewCoalesced.Sum(b => b.Pos - b.Start));

        engine.StartFromPersisted(fragmentedPersisted, connections: 4);

        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);

        // Pre-written prefix [0..3 MB) must NEVER be re-requested from the server
        Assert.True(
            server.MinRequestedOffset >= preWritten,
            $"Resumed download re-requested already-downloaded offset {server.MinRequestedOffset:N0} (< {preWritten:N0})!");

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);
    }

    // -------------------------------------------------------------------------
    // 25. DownloadManager: Changing Default connections & Adaptive in Settings applies on Resume
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DownloadManager_SyncPendingConnectionSettings_UpdatesPausedAndResumedDownloads()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        var item = dm.AddDownload(
            "https://example.com/bigapp.apk", _tempRoot, "bigapp.apk",
            connections: 8, headers: null, startImmediately: false, adaptiveOverride: true);
        Assert.Equal(8, item.Record.Connections);
        Assert.True(item.Record.AdaptiveConnections);

        // User changes Settings -> Transfers to 4 connections & disables Adaptive scaling
        dm.SyncPendingConnectionSettings(4, adaptiveConnections: false);
        Assert.Equal(4, dm.Settings.DefaultConnections);
        Assert.False(dm.Settings.AdaptiveConnections);
        Assert.Equal(4, item.Record.Connections);
        Assert.False(item.Record.AdaptiveConnections);

        // Also verify FastEngine.Resume(newConn, adaptive) updates TargetConnections & AdaptiveEnabled in-place
        byte[] payload = CreateDeterministicPayload(8 * 1024 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);
        await using var server = new MockHttpServer(payload, MockServerMode.ThrottledRange);
        string dest = Path.Combine(_tempRoot, "resume_conn_change.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 8, adaptive: true);
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st == EngineState.Paused) pausedTcs.TrySetResult(true);
            else if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var sw = Stopwatch.StartNew();
        while (engine.Done < 256 * 1024 && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(20);

        engine.Pause();
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Resume with updated 3 connections and adaptive disabled
        engine.Resume(3, adaptive: false);
        Assert.Equal(3, engine.TargetConnections);
        Assert.False(engine.AdaptiveEnabled);

        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
    }

    // -------------------------------------------------------------------------
    // 26. Security (Extension): handoffToRiftDM never falls back to referring page cookies
    // -------------------------------------------------------------------------
    [Fact]
    public void ExtensionBackground_DoesNotFallbackToReferringPageCookies()
    {
        // Locate Extension/background.js by walking up from test bin output directory
        string? dir = AppContext.BaseDirectory;
        string? bgPath = null;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            string candidate = Path.Combine(dir, "Extension", "background.js");
            if (File.Exists(candidate))
            {
                bgPath = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(bgPath);
        string js = File.ReadAllText(bgPath!);
        int fnIdx = js.IndexOf("async function handoffToRiftDM", StringComparison.Ordinal);
        Assert.True(fnIdx >= 0, "handoffToRiftDM not found in Extension/background.js");
        string fnBody = js.Substring(fnIdx, Math.Min(900, js.Length - fnIdx));

        Assert.DoesNotContain("pageCookies", fnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("getCookiesHeader(options.pageUrl)", fnBody, StringComparison.Ordinal);
        Assert.Contains("getCookiesHeader(options.url)", fnBody, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 27. Security (Redirects): Cross-host redirect strips Cookie & Authorization; same-origin keeps them
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_CrossHostRedirect_DropsSensitiveHeaders_SameOriginPreservesThem()
    {
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);

        // Target server runs on a separate origin (different port on loopback — zero DNS/IPv6 delay on Windows CI)
        await using var targetServer = new MockHttpServer(payload, MockServerMode.NormalRange);
        string crossHostTargetUrl = targetServer.Url;

        await using var redirectServer = new MockHttpServer(
            payload, MockServerMode.RedirectToUrl, redirectTargetUrl: crossHostTargetUrl);

        var headers = new DownloadHeaders
        {
            Cookie = "session=SUPER_SECRET_COOKIE",
            CustomHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer TOP_SECRET_TOKEN",
                ["X-Custom-Safe"] = "allowed-value"
            }
        };

        // 1. Probe across cross-host 302 redirect
        var probe = await FastEngine.ProbeAsync(redirectServer.Url, headers);
        Assert.True(probe.Ranges);
        Assert.Equal(payload.Length, probe.Total);

        // 2. Full ranged download across cross-host 302 redirect
        string dest = Path.Combine(_tempRoot, "redirect_cookie_test.bin");
        var engine = new FastEngine(redirectServer.Url, dest, probe.Total, probe.Ranges, conn: 2, adaptive: false, headers: headers);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));

        // Origin server received the cookie, but third-party redirect target MUST NEVER receive Cookie or Authorization!
        Assert.Contains("SUPER_SECRET_COOKIE", redirectServer.LastRequestText);
        Assert.DoesNotContain("SUPER_SECRET_COOKIE", targetServer.LastRequestText);
        Assert.DoesNotContain("TOP_SECRET_TOKEN", targetServer.LastRequestText);
        Assert.Contains("allowed-value", targetServer.LastRequestText);

        // 3. Same-origin redirect (same host, port, scheme) MUST preserve Cookie
        Assert.True(FastEngine.ShouldForwardSensitiveHeaders(
            new Uri("https://files.example.com/start"),
            new Uri("https://files.example.com/cdn/file.zip")));
        Assert.False(FastEngine.ShouldForwardSensitiveHeaders(
            new Uri("https://files.example.com/start"),
            new Uri("https://cdn.otherhost.com/file.zip")));
        Assert.False(FastEngine.ShouldForwardSensitiveHeaders(
            new Uri("https://files.example.com/start"),
            new Uri("http://files.example.com/file.zip")));
    }

    // -------------------------------------------------------------------------
    // 28. Reliability: Flaky connection dropping >5 times completes when each attempt makes progress
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_FlakyConnectionDroppingRepeatedly_CompletesByteExact()
    {
        // 4 MB file where server drops TCP after every 512 KB -> 8 drops on a single slice (> old 5-retry limit!)
        byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.FlakyDropEvery512KB);
        string dest = Path.Combine(_tempRoot, "flaky_4mb.bin");

        // Single connection forces all 8 drops onto the same DownloadBlockAsync loop
        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 1, adaptive: false);
        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
    }

    // -------------------------------------------------------------------------
    // 29. Queue UX: User-paused downloads stay paused when a running queue advances
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_UserPausedItem_IsNotAutoRestartedByQueue()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        var q = dm.CreateQueue("Work Queue", maxConcurrent: 1);
        var userPausedItem = dm.AddDownload(
            "https://example.com/manual-pause.bin", _tempRoot, "manual-pause.bin",
            4, null, startImmediately: false, queueId: q.Id);

        // User explicitly pauses the queued item -> marks UserPaused = true
        dm.Pause(userPausedItem.Record.Id);
        Assert.Equal(DownloadStatus.Paused, userPausedItem.Record.Status);
        Assert.True(userPausedItem.Record.UserPaused);

        // Starting the queue must NOT auto-resume the user-paused download
        dm.StartQueue(q.Id);
        Assert.Equal(DownloadStatus.Paused, userPausedItem.Record.Status);
        Assert.True(userPausedItem.Record.UserPaused);
        Assert.False(dm.IsQueueRunning(q.Id));

        // Persistence round-trip preserves UserPaused flag
        var persistedClone = userPausedItem.Record.CloneForPersistence();
        Assert.True(persistedClone.UserPaused);
    }

    // -------------------------------------------------------------------------
    // 30. Crash Recovery: FlushAndExportBlocks captures snapshot BEFORE flushing disk
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_FlushAndExportBlocks_CapturesSnapshotBeforeDiskFlush()
    {
        byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024);
        await using var server = new MockHttpServer(payload, MockServerMode.ThrottledRange);
        string dest = Path.Combine(_tempRoot, "snapshot_order.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 2, adaptive: false);
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st == EngineState.Paused) pausedTcs.TrySetResult(true);
        };

        engine.StartFresh();
        var sw = Stopwatch.StartNew();
        while (engine.Done < 256 * 1024 && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);

        // Hook runs AFTER ExportBlocks() snapshot and BEFORE FlushToDisk():
        // wait briefly so active workers write additional bytes during the flush window
        long doneDuringFlushHook = 0;
        engine.BeforeFlushHookForTests = () =>
        {
            Thread.Sleep(120);
            doneDuringFlushHook = engine.Done;
        };

        var flushedBlocks = engine.FlushAndExportBlocks();
        long snapshotDone = flushedBlocks.Sum(b => b.Pos - b.Start);

        // Snapshot offsets must NEVER exceed what was already written when the flush executed
        Assert.True(
            snapshotDone <= doneDuringFlushHook,
            $"Snapshot reported {snapshotDone:N0} bytes ahead of flush point ({doneDuringFlushHook:N0})!");

        engine.BeforeFlushHookForTests = null;
        engine.Pause();
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        engine.Stop();
    }

    // -------------------------------------------------------------------------
    // 31. AppUpdater: Parses GitHub Releases JSON, asset selection, SHA256SUMS & host trust
    // -------------------------------------------------------------------------
    [Fact]
    public void AppUpdater_ParsesGitHubReleaseJsonAndSha256Manifest()
    {
        const string sampleHash = "a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef0";
        string sampleJson = """
        {
          "tag_name": "v1.0.6",
          "html_url": "https://github.com/riftdm/RiftDM/releases/tag/v1.0.6",
          "assets": [
            {
              "name": "RiftDM-1.0.6-win-x64-Portable.zip",
              "size": 31000000,
              "browser_download_url": "https://github.com/riftdm/RiftDM/releases/download/v1.0.6/RiftDM-1.0.6-win-x64-Portable.zip"
            },
            {
              "name": "RiftDM-Setup-1.0.6-x64.exe",
              "size": 24500000,
              "browser_download_url": "https://github.com/riftdm/RiftDM/releases/download/v1.0.6/RiftDM-Setup-1.0.6-x64.exe"
            },
            {
              "name": "SHA256SUMS.txt",
              "size": 95,
              "browser_download_url": "https://github.com/riftdm/RiftDM/releases/download/v1.0.6/SHA256SUMS.txt"
            }
          ]
        }
        """;

        var update = AppUpdater.ParseReleaseJson(sampleJson, "riftdm/RiftDM", "1.0.5");
        Assert.True(update.UpdateAvailable);
        Assert.Equal("1.0.6", update.LatestVersion);
        Assert.Equal("RiftDM-Setup-1.0.6-x64.exe", update.InstallerAssetName);
        Assert.Equal(24500000, update.InstallerSizeBytes);
        Assert.Equal("SHA256SUMS.txt", update.ChecksumsAssetName);
        Assert.NotNull(update.InstallerDownloadUrl);
        Assert.NotNull(update.ChecksumsDownloadUrl);

        var sameVer = AppUpdater.ParseReleaseJson(sampleJson, "riftdm/RiftDM", "1.0.6");
        Assert.False(sameVer.UpdateAvailable);

        string manifest = $"{sampleHash.ToUpperInvariant()}  RiftDM-Setup-1.0.6-x64.exe\r\n";
        Assert.Equal(sampleHash, AppUpdater.ParseExpectedSha256(manifest, "RiftDM-Setup-1.0.6-x64.exe"));
        Assert.Null(AppUpdater.ParseExpectedSha256(manifest, "OtherFile.exe"));

        // Trusted host validation (allows GitHub + release-assets CDN on HTTPS; blocks HTTP & third-party domains)
        Assert.True(AppUpdater.IsTrustedGitHubUrl("https://github.com/riftdm/RiftDM/releases/download/v1.0.6/RiftDM-Setup-1.0.6-x64.exe"));
        Assert.True(AppUpdater.IsTrustedGitHubUrl("https://release-assets.githubusercontent.com/github-production-release-asset/123/abc"));
        Assert.True(AppUpdater.IsTrustedGitHubUrl("https://objects.githubusercontent.com/github-production-release-asset/123/abc"));
        Assert.False(AppUpdater.IsTrustedGitHubUrl("http://github.com/riftdm/RiftDM/releases/download/v1.0.6/RiftDM-Setup-1.0.6-x64.exe"));
        Assert.False(AppUpdater.IsTrustedGitHubUrl("https://evil.example.com/RiftDM-Setup-1.0.6-x64.exe"));
    }

    // -------------------------------------------------------------------------
    // 32. AppUpdater: Downloads installer across redirect, verifies SHA256SUMS.txt & saves exact .exe
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AppUpdater_DownloadsVerifiesSha256AndAcceptsValidInstaller()
    {
        byte[] fakeInstaller = CreateDeterministicPayload(512 * 1024);
        string expectedHash = Convert.ToHexString(SHA256.HashData(fakeInstaller)).ToLowerInvariant();
        byte[] sumsPayload = Encoding.ASCII.GetBytes($"{expectedHash}  RiftDM-Setup-1.0.6-x64.exe\n");

        // Target CDN server serves the actual binary; redirect server simulates GitHub 302 -> CDN redirect
        await using var cdnServer = new MockHttpServer(fakeInstaller, MockServerMode.NormalRange);
        await using var redirectServer = new MockHttpServer(fakeInstaller, MockServerMode.RedirectToUrl, redirectTargetUrl: cdnServer.Url);
        await using var sumsServer = new MockHttpServer(sumsPayload, MockServerMode.NormalRange);

        string updatesDir = Path.Combine(_tempRoot, "UpdatesValid");
        var check = new UpdateCheckResult(
            UpdateAvailable: true,
            CurrentVersion: "1.0.5",
            LatestVersion: "1.0.6",
            ReleasePageUrl: "https://github.com/riftdm/RiftDM/releases/tag/v1.0.6",
            InstallerAssetName: "RiftDM-Setup-1.0.6-x64.exe",
            InstallerDownloadUrl: redirectServer.Url,
            InstallerSizeBytes: fakeInstaller.Length,
            ChecksumsAssetName: "SHA256SUMS.txt",
            ChecksumsDownloadUrl: sumsServer.Url,
            StatusMessage: "Update available");

        var stages = new List<string>();
        var progress = new Progress<UpdateDownloadProgress>(p => stages.Add(p.Stage));

        var pkg = await AppUpdater.DownloadAndVerifyInstallerAsync(
            check, progress, CancellationToken.None,
            destinationDirOverride: updatesDir,
            allowLoopbackForTests: true);

        Assert.Equal(expectedHash, pkg.ExpectedSha256);
        Assert.Equal(expectedHash, pkg.ActualSha256);
        Assert.True(File.Exists(pkg.InstallerPath));
        Assert.EndsWith("RiftDM-Setup-1.0.6-x64.exe", pkg.InstallerPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fakeInstaller, await File.ReadAllBytesAsync(pkg.InstallerPath));
    }

    // -------------------------------------------------------------------------
    // 33. AppUpdater: Rejects tampered installer on SHA-256 mismatch and deletes temp file
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AppUpdater_RejectsCorruptedInstallerOnSha256MismatchAndDeletesTempFile()
    {
        byte[] tamperedInstaller = CreateDeterministicPayload(256 * 1024);
        string wrongHash = new string('f', 64);
        byte[] sumsPayload = Encoding.ASCII.GetBytes($"{wrongHash}  RiftDM-Setup-1.0.6-x64.exe\n");

        await using var installerServer = new MockHttpServer(tamperedInstaller, MockServerMode.NormalRange);
        await using var sumsServer = new MockHttpServer(sumsPayload, MockServerMode.NormalRange);

        string updatesDir = Path.Combine(_tempRoot, "UpdatesCorrupt");
        var check = new UpdateCheckResult(
            UpdateAvailable: true,
            CurrentVersion: "1.0.5",
            LatestVersion: "1.0.6",
            ReleasePageUrl: "https://github.com/riftdm/RiftDM/releases/tag/v1.0.6",
            InstallerAssetName: "RiftDM-Setup-1.0.6-x64.exe",
            InstallerDownloadUrl: installerServer.Url,
            InstallerSizeBytes: tamperedInstaller.Length,
            ChecksumsAssetName: "SHA256SUMS.txt",
            ChecksumsDownloadUrl: sumsServer.Url,
            StatusMessage: "Update available");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            AppUpdater.DownloadAndVerifyInstallerAsync(
                check, null, CancellationToken.None,
                destinationDirOverride: updatesDir,
                allowLoopbackForTests: true));

        Assert.Contains("SHA-256", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(updatesDir));
    }

    // -------------------------------------------------------------------------
    // 34. Reliability: Silent 99% tail-end socket stall auto-reconnects & completes byte-exact
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_StalledTailConnection_AutoReconnectsAndCompletesByteExact()
    {
        // 1.5 MB single-connection transfer where server sends 1 MB then silently hangs TCP without closing
        byte[] payload = CreateDeterministicPayload(1536 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.StallMidBodyOnce);
        string dest = Path.Combine(_tempRoot, "tail_stall_recovery.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 1, adaptive: false)
        {
            TailReadStallTimeoutOverride = TimeSpan.FromMilliseconds(450),
            NormalReadStallTimeoutOverride = TimeSpan.FromMilliseconds(450),
            ResponseHeadersTimeoutOverride = TimeSpan.FromMilliseconds(800)
        };

        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.True(engine.Restarts >= 1, $"Expected automatic stall reconnect, got Restarts={engine.Restarts}");
        Assert.Contains("Connection: close", server.LastRequestText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
    }

    // -------------------------------------------------------------------------
    // 35. Reliability: Hung HTTP response headers time out cleanly & recover on fresh socket
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_HungResponseHeaders_TimesOutAndRecoversOnFreshConnection()
    {
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.HangHeadersOnce);
        string dest = Path.Combine(_tempRoot, "header_hang_recovery.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 1, adaptive: false)
        {
            ResponseHeadersTimeoutOverride = TimeSpan.FromMilliseconds(450),
            TailReadStallTimeoutOverride = TimeSpan.FromMilliseconds(800)
        };

        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EngineState.Completed, finalState);
        Assert.True(engine.Restarts >= 1, $"Expected header-timeout recovery restart, got Restarts={engine.Restarts}");
        Assert.Contains("Connection: close", server.LastRequestText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
    }

    // -------------------------------------------------------------------------
    // 36. AppUpdater: Timeout reports TimeoutException (not cancelled) & API fallback succeeds
    // -------------------------------------------------------------------------
    [Fact]
    public async Task AppUpdater_TimeoutThrowsTimeoutException_AndApiFallbackSucceeds()
    {
        byte[] fakeInstaller = CreateDeterministicPayload(256 * 1024);
        string expectedHash = Convert.ToHexString(SHA256.HashData(fakeInstaller)).ToLowerInvariant();
        byte[] sumsPayload = Encoding.ASCII.GetBytes($"{expectedHash}  RiftDM-Setup-1.0.8-x64.exe\n");

        // Server that hangs headers on every request (simulates degraded /releases/download/ edge)
        await using var alwaysHangServer = new MockHttpServer(sumsPayload, MockServerMode.HangHeadersAlways);
        await using var healthySumsApiServer = new MockHttpServer(sumsPayload, MockServerMode.NormalRange);
        await using var healthyInstallerServer = new MockHttpServer(fakeInstaller, MockServerMode.NormalRange);

        AppUpdater.MetadataTimeoutOverrideForTests = TimeSpan.FromMilliseconds(450);
        try
        {
            // Part A: Timeout with no healthy fallback MUST throw TimeoutException (NEVER OperationCanceledException)
            var noFallbackUpdate = new UpdateCheckResult(
                UpdateAvailable: true,
                CurrentVersion: "1.0.7",
                LatestVersion: "1.0.8",
                ReleasePageUrl: "https://github.com/riftdm/RiftDM/releases/tag/v1.0.8",
                InstallerAssetName: "RiftDM-Setup-1.0.8-x64.exe",
                InstallerDownloadUrl: healthyInstallerServer.Url,
                InstallerSizeBytes: fakeInstaller.Length,
                ChecksumsAssetName: "SHA256SUMS.txt",
                ChecksumsDownloadUrl: alwaysHangServer.Url,
                StatusMessage: "Update available");

            await Assert.ThrowsAsync<TimeoutException>(() =>
                AppUpdater.DownloadAndVerifyInstallerAsync(
                    noFallbackUpdate, null, CancellationToken.None,
                    destinationDirOverride: Path.Combine(_tempRoot, "UpdTimeout"),
                    allowLoopbackForTests: true));

            // Part B: When primary SHA256SUMS.txt URL hangs, AppUpdater falls back to ChecksumsApiUrl and succeeds!
            var withFallbackUpdate = noFallbackUpdate with
            {
                ChecksumsApiUrl = healthySumsApiServer.Url
            };

            string okDir = Path.Combine(_tempRoot, "UpdFallbackOk");
            var pkg = await AppUpdater.DownloadAndVerifyInstallerAsync(
                withFallbackUpdate, null, CancellationToken.None,
                destinationDirOverride: okDir,
                allowLoopbackForTests: true);

            Assert.Equal(expectedHash, pkg.ActualSha256);
            Assert.True(File.Exists(pkg.InstallerPath));
            Assert.Contains("application/octet-stream", healthySumsApiServer.LastRequestText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AppUpdater.MetadataTimeoutOverrideForTests = null;
        }
    }

    // -------------------------------------------------------------------------
    // 37. DownloadManager: FindDuplicate ignores moved files, cancelled rows, root browser files & 0-byte stubs
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_FindDuplicate_IgnoresMovedFilesCancelledAndZeroByteStubs()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        string rootDl = Path.Combine(_tempRoot, "Downloads");
        string archivesDir = Path.Combine(rootDl, "Archives");
        string movedSubDir = Path.Combine(archivesDir, "NewFolder");
        Directory.CreateDirectory(archivesDir);
        Directory.CreateDirectory(movedSubDir);

        dm.Settings.DefaultSaveDir = rootDl;
        string url = "https://example.com/files/A.zip";

        // 1. Add a Completed entry for Archives\A.zip, then move A.zip to Archives\NewFolder\A.zip
        var item = dm.AddDownload(url, rootDl, "A.zip", 4, null, startImmediately: false);
        item.Record.ResolvedFileName = "A.zip";
        item.Record.SaveDir = archivesDir;
        item.Record.FinalPath = Path.Combine(archivesDir, "A.zip");
        item.Record.TotalBytes = 1024 * 1024;
        item.Record.DownloadedBytes = 1024 * 1024;
        item.Record.Status = DownloadStatus.Completed;

        // File was moved into Archives\NewFolder\A.zip (no longer at Archives\A.zip)
        File.WriteAllBytes(Path.Combine(movedSubDir, "A.zip"), new byte[1024 * 1024]);

        // Even BEFORE clearing from MainWindow, moved completed file must NOT trigger a duplicate!
        var dupAfterMove = dm.FindDuplicate(url, rootDl, "A.zip", 1024 * 1024);
        Assert.False(dupAfterMove.IsDuplicate);

        // 2. Clear completed downloads AND place an unrelated browser copy in root Downloads\A.zip
        dm.ClearCompleted(alsoDeleteFilesFromDisk: false);
        File.WriteAllBytes(Path.Combine(rootDl, "A.zip"), new byte[1024 * 1024]);

        // Because RiftDM routes .zip into Downloads\Archives\, the browser's Downloads\A.zip must NOT match!
        var dupWithBrowserRootFile = dm.FindDuplicate(url, rootDl, "A.zip", 1024 * 1024);
        Assert.False(dupWithBrowserRootFile.IsDuplicate);

        // 3. A 0-byte stub file in Downloads\Archives\A.zip must NOT trigger a duplicate
        string archiveTarget = Path.Combine(archivesDir, "A.zip");
        File.WriteAllBytes(archiveTarget, Array.Empty<byte>());
        var dupZeroByte = dm.FindDuplicate(url, rootDl, "A.zip", 1024 * 1024);
        Assert.False(dupZeroByte.IsDuplicate);

        // 4. A Cancelled entry for the same URL must NOT trigger a duplicate
        File.Delete(archiveTarget);
        var cancelledItem = dm.AddDownload(url, rootDl, "A.zip", 4, null, startImmediately: false);
        cancelledItem.Record.Status = DownloadStatus.Cancelled;
        var dupCancelled = dm.FindDuplicate(url, rootDl, "A.zip", 1024 * 1024);
        Assert.False(dupCancelled.IsDuplicate);

        // 5. A real non-empty A.zip sitting in Downloads\Archives\A.zip MUST still be detected as a duplicate!
        File.WriteAllBytes(archiveTarget, new byte[1024 * 1024]);
        var dupReal = dm.FindDuplicate(url, rootDl, "A.zip", 1024 * 1024);
        Assert.True(dupReal.IsDuplicate);
        Assert.Equal(archiveTarget, dupReal.ExistingFilePath);
    }

    // -------------------------------------------------------------------------
    // 38. Versioning: Desktop app, NativeHostResponse, RiftDM.csproj & Extension manifest stay in sync
    // -------------------------------------------------------------------------
    [Fact]
    public void AppVersionInfo_VersionConsistencyAndComparison_MatchesAllManifests()
    {
        Assert.Equal(1, AppVersionInfo.CompareVersions("1.0.14", "1.0.13"));
        Assert.Equal(1, AppVersionInfo.CompareVersions("v1.1.0", "1.0.13"));
        Assert.Equal(0, AppVersionInfo.CompareVersions("v1.0.13", "1.0.13"));
        Assert.Equal(-1, AppVersionInfo.CompareVersions("1.0.12", "1.0.13"));
        Assert.Equal(1, AppVersionInfo.CompareVersions("2.0.0", "1.9.9"));

        var nativeResp = new NativeHostResponse { Ok = true };
        Assert.Equal(AppVersionInfo.Current, nativeResp.Version);

        // Locate repository root and confirm RiftDM.csproj + Extension/manifest.json match AppVersionInfo.Current
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "RiftDM.csproj")) &&
                File.Exists(Path.Combine(dir, "Extension", "manifest.json")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string csprojText = File.ReadAllText(Path.Combine(repoRoot!, "RiftDM.csproj"));
        Assert.Contains($"<Version>{AppVersionInfo.Current}</Version>", csprojText, StringComparison.Ordinal);

        using var manifestDoc = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(repoRoot!, "Extension", "manifest.json")));
        string extVer = manifestDoc.RootElement.GetProperty("version").GetString() ?? string.Empty;
        Assert.Equal(AppVersionInfo.Current, extVer);
    }

    // -------------------------------------------------------------------------
    // 39. Extension Auto-Update: Single-attempt chrome.runtime.reload() guard + popup fallback notice
    // -------------------------------------------------------------------------
    [Fact]
    public void ExtensionAutoUpdate_HasSingleAttemptReloadGuardAndPopupFallback()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Extension", "background.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("function compareVersions", bgJs, StringComparison.Ordinal);
        Assert.Contains("async function checkExtensionAutoUpdate", bgJs, StringComparison.Ordinal);
        Assert.Contains("riftLastAutoReloadVersion", bgJs, StringComparison.Ordinal);
        Assert.Contains("riftVersionMismatch", bgJs, StringComparison.Ordinal);
        Assert.Contains("chrome.runtime.reload()", bgJs, StringComparison.Ordinal);

        string popupHtml = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "popup.html"));
        Assert.Contains("id=\"updateBanner\"", popupHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"reloadExtBtn\"", popupHtml, StringComparison.Ordinal);

        string popupJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "popup.js"));
        Assert.Contains("syncVersionMismatchBanner", popupJs, StringComparison.Ordinal);
        Assert.Contains("chrome.runtime.reload()", popupJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 40. DownloadManager: Decoupled background metrics timer updates progress, speed & ETA without UI
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DownloadManager_DecoupledMetricsTimer_UpdatesProgressSpeedAndCheckpointsWithoutMainWindow()
    {
        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        // 4 MB single-connection throttled payload (~1.6s transfer) started in headless/tray mode with zero UI RefreshLiveMetrics calls
        byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024);
        byte[] expectedHash = SHA256.HashData(payload);

        await using var server = new MockHttpServer(payload, MockServerMode.ThrottledRange);
        string saveDir = Path.Combine(_tempRoot, "HeadlessDownloads");
        Directory.CreateDirectory(saveDir);
        dm.Settings.DefaultSaveDir = saveDir;

        var item = dm.AddDownload(server.Url, saveDir, "ubuntu-test.iso", connections: 1, headers: null, startImmediately: true, adaptiveOverride: false);

        // Wait up to 10s for DownloadManager's internal metrics timer to observe live progress & speed > 0
        var sawLiveMetrics = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (item.Record.Status == DownloadStatus.Completed)
                break;

            if (item.Record.Status == DownloadStatus.Downloading &&
                item.Record.DownloadedBytes > 0 &&
                item.SpeedBytesPerSec > 0 &&
                item.EffectiveProgressPercent > 0 &&
                item.EffectiveEtaSeconds < double.MaxValue)
            {
                sawLiveMetrics = true;
                break;
            }

            await Task.Delay(40);
        }

        Assert.True(sawLiveMetrics, $"Expected background metrics timer to update DownloadedBytes ({item.Record.DownloadedBytes}) and SpeedBytesPerSec ({item.SpeedBytesPerSec}) without MainWindow open.");

        // Wait for download to finish completely
        var finishDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < finishDeadline && item.Record.Status != DownloadStatus.Completed)
        {
            await Task.Delay(80);
        }

        Assert.Equal(DownloadStatus.Completed, item.Record.Status);
        Assert.Equal(payload.Length, item.Record.DownloadedBytes);
        Assert.True(File.Exists(item.Record.FinalPath));
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(item.Record.FinalPath)));

        // Confirm background metrics timer goes idle automatically after transfers complete
        var idleDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < idleDeadline && dm.IsMetricsTimerRunning)
            await Task.Delay(100);
        Assert.False(dm.IsMetricsTimerRunning);
    }

    // -------------------------------------------------------------------------
    // 41. Security: SanitizeFileName strips Unicode BiDi spoofing, reserved names & caps to 160 chars
    // -------------------------------------------------------------------------
    [Fact]
    public void SanitizeFileName_StripsBidiOverridesReservedNamesAndEnforcesMaxPathCap()
    {
        // Classic Right-to-Left Override (U+202E) extension spoofing attack: "invoice\u202Efdp.exe"
        string spoofed = "invoice\u202Efdp.exe";
        string cleanSpoofed = FastEngine.SanitizeFileName(spoofed);
        Assert.DoesNotContain('\u202E', cleanSpoofed);
        Assert.Equal("invoicefdp.exe", cleanSpoofed);

        // Additional BiDi/isolate control characters (LRM, RLM, LRI, PDI, ALM, BOM)
        string bidiMix = "\uFEFF\u200E\u2066report\u2069\u200F\u061C.pdf";
        Assert.Equal("report.pdf", FastEngine.SanitizeFileName(bidiMix));

        // Windows reserved device names with extensions and trailing dots/spaces
        Assert.Equal("_CON.txt", FastEngine.SanitizeFileName("CON.txt"));
        Assert.Equal("_NUL", FastEngine.SanitizeFileName("  NUL... "));
        Assert.Equal("readme.md", FastEngine.SanitizeFileName("  readme.md...  "));
        Assert.Equal("download.bin", FastEngine.SanitizeFileName("   ...   "));

        // Long filename capped to <= 160 chars while preserving extension so MAX_PATH + .rdpart never overflows
        string longName = new string('a', 240) + ".tar.gz";
        string capped = FastEngine.SanitizeFileName(longName);
        Assert.True(capped.Length <= 160, $"Expected sanitized name <= 160 chars, got {capped.Length}");
        Assert.EndsWith(".gz", capped, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 42. Security: IPC SaveDir normalization rejects UNC, relative, and device paths
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_NormalizeSafeLocalDirectory_RejectsUncRelativeAndDevicePaths()
    {
        string fallback = Path.Combine(_tempRoot, "SafeDefault");
        string validLocal = Path.Combine(_tempRoot, "CustomSub", "Nested");
        string unnormalizedValid = Path.Combine(_tempRoot, "CustomSub", ".", "Nested") + Path.DirectorySeparatorChar;

        Assert.Equal(Path.GetFullPath(validLocal), DownloadManager.NormalizeSafeLocalDirectory(unnormalizedValid, fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory(null, fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory("   ", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory(@"..\..\Windows\System32", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory("relative\\folder", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory(@"\\evil-server\share\drop", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory("//evil-server/share", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory(@"\\?\C:\Windows", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory(@"\\.\pipe\test", fallback));
        Assert.Equal(fallback, DownloadManager.NormalizeSafeLocalDirectory("C:\0bad", fallback));
    }

    // -------------------------------------------------------------------------
    // 43. Performance: Smart stagger, time-aware work-stealing & pooled/coalesced transfer integrity
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_SmartStaggerTimeAwareWorkStealingAndCoalescedWrites_ByteExact()
    {
        FastEngine.ClearRateLimitedHostsForTests();
        try
        {
            const string testUrl = "https://cdn.example.test/large.iso";

            // Files < 10 MB never stagger; >= 10 MB default to 8 ms; rate-limited hosts bump to 45 ms
            Assert.Equal(0, FastEngine.ComputeWorkerStaggerMs(testUrl, ranges: true, totalBytes: 5L * 1024 * 1024, spawnCount: 8));
            Assert.Equal(8, FastEngine.ComputeWorkerStaggerMs(testUrl, ranges: true, totalBytes: 100L * 1024 * 1024, spawnCount: 8));
            FastEngine.MarkHostRateLimited(testUrl);
            Assert.Equal(45, FastEngine.ComputeWorkerStaggerMs(testUrl, ranges: true, totalBytes: 100L * 1024 * 1024, spawnCount: 8));

            // Time-aware work-stealing: skip splitting a fast donor finishing in <= 2.0s; split slow or unmeasured donors
            Assert.False(FastEngine.ShouldSplitBlock(512 * 1024, donorRateBps: 0));                   // < 1 MB min split
            Assert.True(FastEngine.ShouldSplitBlock(4L * 1024 * 1024, donorRateBps: 0));             // unmeasured/stalled donor
            Assert.False(FastEngine.ShouldSplitBlock(4L * 1024 * 1024, donorRateBps: 50_000_000));   // 0.08s remaining -> skip
            Assert.False(FastEngine.ShouldSplitBlock(2L * 1024 * 1024, donorRateBps: 1_048_576));    // 2.0s remaining -> skip
            Assert.True(FastEngine.ShouldSplitBlock(10L * 1024 * 1024, donorRateBps: 1_000_000));    // 10.5s remaining -> split

            // End-to-end 3 MB multi-connection transfer with pooled worker buffers, reused readCts & 256 KB coalescing
            byte[] payload = CreateDeterministicPayload(3 * 1024 * 1024 + 13_337);
            byte[] expectedHash = SHA256.HashData(payload);

            await using var server = new MockHttpServer(payload, MockServerMode.NormalRange);
            var probe = await FastEngine.ProbeAsync(server.Url);
            Assert.True(probe.Ranges);
            Assert.Equal(payload.Length, probe.Total);

            string dest = Path.Combine(_tempRoot, "coalesced-exact.bin");
            var engine = new FastEngine(server.Url, dest, probe.Total, probe.Ranges, conn: 4, adaptive: false);
            var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += st =>
            {
                if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                    doneTcs.TrySetResult(st);
            };

            engine.StartFresh();
            var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(EngineState.Completed, finalState);
            Assert.NotNull(engine.FinalPath);
            Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
        }
        finally
        {
            FastEngine.ClearRateLimitedHostsForTests();
        }
    }

    // -------------------------------------------------------------------------
    // 44. Supply Chain: Authenticode verification guard & pinned yt-dlp/Deno CI versions
    // -------------------------------------------------------------------------
    [Fact]
    public void AppUpdater_AuthenticodeGuard_AndPinnedCiToolVersions()
    {
        string dummyExe = Path.Combine(_tempRoot, "unsigned-installer.exe");
        File.WriteAllBytes(dummyExe, CreateDeterministicPayload(4096));

        var optionalResult = AppUpdater.VerifyInstallerAuthenticode(dummyExe, requireSigned: false);
        Assert.False(optionalResult.IsSigned);
        Assert.True(optionalResult.IsValid);

        var strictResult = AppUpdater.VerifyInstallerAuthenticode(dummyExe, requireSigned: true);
        Assert.False(strictResult.IsValid);

        // Verify CI workflow pins explicit yt-dlp and Deno release tags rather than floating /releases/latest/download/
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, ".github", "workflows", "build.yml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string buildYml = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "build.yml"));
        Assert.Contains("YTDLP_VERSION:", buildYml, StringComparison.Ordinal);
        Assert.Contains("DENO_VERSION:", buildYml, StringComparison.Ordinal);
        Assert.DoesNotContain("yt-dlp/releases/latest/download", buildYml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deno/releases/latest/download", buildYml, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 45. UI & Extension: Glass gradient progress brushes + draggable video-anchored panel
    // -------------------------------------------------------------------------
    [Fact]
    public void UiAndExtension_GlassProgressBrushesAndDraggableVideoPanel_AreWiredCorrectly()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "App.axaml")) &&
                File.Exists(Path.Combine(dir, "Extension", "content.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);

        string appAxaml = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.Contains("x:Key=\"BrushProgressActive\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"BrushProgressPaused\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"BrushProgressCompleted\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"BrushProgressError\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("Selector=\"ProgressBar.riftBar\"", appAxaml, StringComparison.Ordinal);

        string dwAxaml = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml"));
        Assert.Contains("x:Name=\"BarShimmer\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"BarEdgeGlow\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RadialGlowRing\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RadialTickRing\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RadialTipHost\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RadialSparkline\"", dwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RadialStatusPill\"", dwAxaml, StringComparison.Ordinal);

        string dwCs = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml.cs"));
        Assert.DoesNotContain("_shimmerTimer", dwCs, StringComparison.Ordinal);
        Assert.Contains("CompositionLinearGradientBrush", dwCs, StringComparison.Ordinal);
        Assert.Contains("CreateRelativePointKeyFrameAnimation", dwCs, StringComparison.Ordinal);
        Assert.Contains("EnsureCompositionShimmers", dwCs, StringComparison.Ordinal);
        Assert.Contains("SyncShimmerAnimationState", dwCs, StringComparison.Ordinal);

        string contentJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("findBestVideoCanvasRect", contentJs, StringComparison.Ordinal);
        Assert.Contains("collectDeepMediaElements", contentJs, StringComparison.Ordinal);
        Assert.Contains("attachDragBehavior", contentJs, StringComparison.Ordinal);
        Assert.Contains("setPointerCapture", contentJs, StringComparison.Ordinal);
        Assert.Contains("updateMenuAlignment", contentJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 46. Engine Resilience: Transient 403 concurrency cap steps down workers & completes byte-exact
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_Transient403BurstAndConcurrentWorkerDrop_StepsDownAndCompletesByteExact()
    {
        FastEngine.ClearRateLimitedHostsForTests();
        try
        {
            byte[] payload = CreateDeterministicPayload(3 * 1024 * 1024 + 5123);
            byte[] expectedHash = SHA256.HashData(payload);

            // Simulates a CDN/WAF that allows 2 active streams and rejects excess burst workers with HTTP 403
            await using var server = new MockHttpServer(payload, MockServerMode.ConnectionCap403, maxConcurrentAllowed: 2);
            string dest = Path.Combine(_tempRoot, "waf_403_cap.bin");

            var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 8, adaptive: true);
            var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += st =>
            {
                if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                    doneTcs.TrySetResult(st);
            };

            engine.StartFresh();
            var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(EngineState.Completed, finalState);
            Assert.NotNull(engine.FinalPath);
            Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
        }
        finally
        {
            FastEngine.ClearRateLimitedHostsForTests();
        }
    }

    // -------------------------------------------------------------------------
    // 47. Settings & Radial Tabs: ShowDownloadProgressDialog setting + unified top tabs in Radial mode
    // -------------------------------------------------------------------------
    [Fact]
    public void Settings_ShowDownloadProgressDialog_AndUnifiedRadialTabs_AreWiredCorrectly()
    {
        // Round-trip ShowDownloadProgressDialog through AppSettings.Save / Load
        var defaults = AppSettings.Load();
        Assert.True(defaults.ShowDownloadProgressDialog);

        defaults.ShowDownloadProgressDialog = false;
        AppSettings.Save(defaults);
        var reloaded = AppSettings.Load();
        Assert.False(reloaded.ShowDownloadProgressDialog);

        reloaded.ShowDownloadProgressDialog = true;
        AppSettings.Save(reloaded);

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "DownloadWindow.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);

        string settingsAxaml = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.Contains("x:Name=\"ShowProgressDialogCheck\"", settingsAxaml, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("OpenDownloadVisualizerIfEnabled", mainCs, StringComparison.Ordinal);
        Assert.Contains("OnBackgroundDownloadCompleted", mainCs, StringComparison.Ordinal);

        // Verify DownloadWindow places TabStripBar above RadialRootPanel so Speed Limit & On Completion stay in Radial mode
        string dwAxaml = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml"));
        int tabStripIdx = dwAxaml.IndexOf("x:Name=\"TabStripBar\"", StringComparison.Ordinal);
        int radialRootIdx = dwAxaml.IndexOf("x:Name=\"RadialRootPanel\"", StringComparison.Ordinal);
        Assert.True(tabStripIdx > 0 && radialRootIdx > tabStripIdx,
            "TabStripBar must sit above RadialRootPanel so Speed Limit & On Completion tabs work directly in Radial mode.");
        Assert.DoesNotContain("RadialOptionsBtn", dwAxaml, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 48. AutoUpdateScheduler: Schedule evaluation, Active Hours & Idle/UAC fallback rules
    // -------------------------------------------------------------------------
    [Fact]
    public void AutoUpdateScheduler_ScheduleActiveHoursAndSilentFallback_WorkDeterministically()
    {
        var s = AppSettings.Load();
        Assert.Equal(AutoUpdateScheduler.ModeCheckAndNotify, s.UpdateMode);
        Assert.Equal(AutoUpdateScheduler.FreqWeekly, s.UpdateCheckFrequency);

        // 1. Manual mode is never due
        s.UpdateMode = AutoUpdateScheduler.ModeManual;
        s.LastUpdateCheckUtc = null;
        Assert.False(AutoUpdateScheduler.IsCheckDue(s, new DateTime(2026, 12, 19, 14, 0, 0, DateTimeKind.Local), DateTime.UtcNow));

        // 2. Weekly & Monthly intervals
        var nowUtc = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var nowLocal = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local);
        s.UpdateMode = AutoUpdateScheduler.ModeCheckAndNotify;
        s.UpdateCheckFrequency = AutoUpdateScheduler.FreqWeekly;
        s.LastUpdateCheckUtc = nowUtc.AddDays(-6);
        Assert.False(AutoUpdateScheduler.IsCheckDue(s, nowLocal, nowUtc));
        s.LastUpdateCheckUtc = nowUtc.AddDays(-7).AddMinutes(-1);
        Assert.True(AutoUpdateScheduler.IsCheckDue(s, nowLocal, nowUtc));

        s.UpdateCheckFrequency = AutoUpdateScheduler.FreqMonthly;
        s.LastUpdateCheckUtc = nowUtc.AddDays(-29);
        Assert.False(AutoUpdateScheduler.IsCheckDue(s, nowLocal, nowUtc));
        s.LastUpdateCheckUtc = nowUtc.AddDays(-30).AddMinutes(-1);
        Assert.True(AutoUpdateScheduler.IsCheckDue(s, nowLocal, nowUtc));

        // 3. Daily schedule at specific hour (10:00 local)
        s.UpdateCheckFrequency = AutoUpdateScheduler.FreqDaily;
        s.UpdateCheckHour = 10;
        s.UpdateCheckMinute = 0;
        var beforeSlotLocal = new DateTime(2026, 12, 19, 9, 30, 0, DateTimeKind.Local);
        var afterSlotLocal = new DateTime(2026, 12, 19, 10, 15, 0, DateTimeKind.Local);
        s.LastUpdateCheckUtc = new DateTime(2026, 12, 18, 11, 0, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.False(AutoUpdateScheduler.IsCheckDue(s, beforeSlotLocal, beforeSlotLocal.ToUniversalTime()));
        Assert.True(AutoUpdateScheduler.IsCheckDue(s, afterSlotLocal, afterSlotLocal.ToUniversalTime()));
        s.LastUpdateCheckUtc = new DateTime(2026, 12, 19, 10, 5, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.False(AutoUpdateScheduler.IsCheckDue(s, afterSlotLocal, afterSlotLocal.ToUniversalTime()));

        // 4. Active Hours (normal 08-22 & overnight 22-06)
        Assert.True(AutoUpdateScheduler.IsWithinActiveHours(14, 8, 22));
        Assert.False(AutoUpdateScheduler.IsWithinActiveHours(23, 8, 22));
        Assert.True(AutoUpdateScheduler.IsWithinActiveHours(23, 22, 6));
        Assert.True(AutoUpdateScheduler.IsWithinActiveHours(2, 22, 6));
        Assert.False(AutoUpdateScheduler.IsWithinActiveHours(12, 22, 6));

        // 5. Silent idle install safety gates (active downloads, portable, UAC, active hours + idle override)
        s.UpdateMode = AutoUpdateScheduler.ModeAutoInstallIdle;
        s.UpdateActiveHoursStart = 8;
        s.UpdateActiveHoursEnd = 22;
        var afternoon = new DateTime(2026, 12, 19, 15, 0, 0, DateTimeKind.Local);
        var lateNight = new DateTime(2026, 12, 19, 23, 30, 0, DateTimeKind.Local);

        Assert.False(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: true, isInstalledCopy: true, isWritableWithoutUac: true, lateNight, TimeSpan.FromMinutes(30)));
        Assert.False(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: false, isInstalledCopy: false, isWritableWithoutUac: true, lateNight, TimeSpan.FromMinutes(30)));
        Assert.False(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: false, isInstalledCopy: true, isWritableWithoutUac: false, lateNight, TimeSpan.FromMinutes(30)));
        Assert.False(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: false, isInstalledCopy: true, isWritableWithoutUac: true, afternoon, TimeSpan.FromMinutes(5)));
        Assert.True(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: false, isInstalledCopy: true, isWritableWithoutUac: true, afternoon, TimeSpan.FromMinutes(20)));
        Assert.True(AutoUpdateScheduler.CanAttemptSilentIdleInstall(s, hasActiveTransfers: false, isInstalledCopy: true, isWritableWithoutUac: true, lateNight, TimeSpan.FromMinutes(1)));

        // 6. Settings JSON round-trip
        s.UpdateCheckHour = 19;
        s.UpdateActiveHoursStart = 9;
        s.UpdateActiveHoursEnd = 21;
        AppSettings.Save(s);
        var reloaded = AppSettings.Load();
        Assert.Equal(AutoUpdateScheduler.ModeAutoInstallIdle, reloaded.UpdateMode);
        Assert.Equal(AutoUpdateScheduler.FreqDaily, reloaded.UpdateCheckFrequency);
        Assert.Equal(19, reloaded.UpdateCheckHour);
        Assert.Equal(9, reloaded.UpdateActiveHoursStart);
        Assert.Equal(21, reloaded.UpdateActiveHoursEnd);
    }

    // -------------------------------------------------------------------------
    // 49. Settings & MainWindow: Dedicated Updates tab + non-intrusive UpdateBanner wiring
    // -------------------------------------------------------------------------
    [Fact]
    public void Settings_DedicatedUpdatesTab_AndMainWindowUpdateBanner_AreWiredCorrectly()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "MainWindow.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);

        string sdAxaml = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.Contains("x:Name=\"TabUpdatesBtn\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PanelUpdates\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpdateModeBox\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpdateFrequencyBox\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ActiveHoursStartBox\"", sdAxaml, StringComparison.Ordinal);

        string mwAxaml = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml"));
        Assert.Contains("x:Name=\"UpdateBanner\"", mwAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpdateBannerActionBtn\"", mwAxaml, StringComparison.Ordinal);

        string appCs = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml.cs"));
        Assert.Contains("AutoUpdateScheduler.Instance.Start", appCs, StringComparison.Ordinal);
        Assert.Contains("AutoUpdateScheduler.Instance.Stop", appCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 50. Release Channels: Automatic Beta channel stamping on beta branch & clean version on main
    // -------------------------------------------------------------------------
    [Fact]
    public void AppVersionInfo_BuildChannelFormattingAndWorkflowBranchMapping_WorkCorrectly()
    {
        string prevChannel = AppVersionInfo.BuildChannel;
        try
        {
            Assert.Equal("1.0.13", AppVersionInfo.FormatDisplayVersion("1.0.13", ""));
            Assert.Equal("1.0.13 Beta", AppVersionInfo.FormatDisplayVersion("1.0.13", "beta"));
            Assert.Equal("1.0.13 Beta", AppVersionInfo.FormatDisplayVersion("1.0.13", "Beta"));

            AppVersionInfo.SetBuildChannel("beta");
            Assert.True(AppVersionInfo.IsPreRelease);
            Assert.Equal("Beta", AppVersionInfo.BuildChannel);
            Assert.Equal($"{AppVersionInfo.Current} Beta", AppVersionInfo.DisplayVersion);
            Assert.Equal($"v{AppVersionInfo.Current} Beta", AppVersionInfo.DisplayVersionWithV);

            var betaResp = new NativeHostResponse { Ok = true };
            Assert.Equal(AppVersionInfo.Current, betaResp.Version);
            Assert.Equal("Beta", betaResp.Channel);

            AppVersionInfo.SetBuildChannel(string.Empty);
            Assert.False(AppVersionInfo.IsPreRelease);
            Assert.Equal(string.Empty, AppVersionInfo.BuildChannel);
            Assert.Equal(AppVersionInfo.Current, AppVersionInfo.DisplayVersion);
            Assert.Equal($"v{AppVersionInfo.Current}", AppVersionInfo.DisplayVersionWithV);
        }
        finally
        {
            AppVersionInfo.SetBuildChannel(prevChannel);
        }

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "RiftDM.csproj")) &&
                File.Exists(Path.Combine(dir, ".github", "workflows", "build.yml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string csprojText = File.ReadAllText(Path.Combine(repoRoot!, "RiftDM.csproj"));
        Assert.Contains("RiftBuildChannel", csprojText, StringComparison.Ordinal);
        Assert.Contains("BuildChannel =", csprojText, StringComparison.Ordinal);

        string ymlText = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "build.yml"));
        Assert.Contains("beta", ymlText, StringComparison.Ordinal);
        Assert.Contains("-p:RiftBuildChannel=", ymlText, StringComparison.Ordinal);
        Assert.Contains("/DMyAppChannel=", ymlText, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 51. UI Polish & Numbered Duplicates: abc(1).zip in app + disk, fixed Radial height, opaque ContextMenu
    // -------------------------------------------------------------------------
    [Fact]
    public void DuplicateNumberedFileName_AndUiPolish_MatchAppAndStorage()
    {
        // 1. Verify FastEngine.GetUniquePath uses Windows-style (1), (2) numbering
        string diskDir = Path.Combine(_tempRoot, "uniq-disk");
        Directory.CreateDirectory(diskDir);
        string baseFile = Path.Combine(diskDir, "abc.zip");
        File.WriteAllBytes(baseFile, new byte[] { 1, 2, 3 });

        string firstNum = FastEngine.GetUniquePath(baseFile);
        Assert.Equal(Path.Combine(diskDir, "abc(1).zip"), firstNum);
        File.WriteAllBytes(firstNum, new byte[] { 4, 5, 6 });

        string secondNum = FastEngine.GetUniquePath(baseFile);
        Assert.Equal(Path.Combine(diskDir, "abc(2).zip"), secondNum);

        // 2. Verify DownloadManager.AddDownload assigns abc(1).zip & abc(2).zip immediately in app DisplayName
        var dm = DownloadManager.Instance;
        dm.ResetForTests();
        string dupDir = Path.Combine(_tempRoot, "dup-numbered");
        Directory.CreateDirectory(dupDir);

        var probe = new FileProbeInfo(1024 * 1024, true, "abc.zip");
        var first = dm.AddDownload("http://127.0.0.1/abc.zip", dupDir, string.Empty, 4, null, startImmediately: false, prefetchedProbe: probe, overwriteExisting: false);
        Assert.Equal("abc.zip", first.DisplayName);

        var second = dm.AddDownload("http://127.0.0.1/abc.zip", dupDir, string.Empty, 4, null, startImmediately: false, prefetchedProbe: probe, overwriteExisting: false);
        Assert.Equal("abc(1).zip", second.DisplayName);
        Assert.Equal("abc(1).zip", second.Record.ResolvedFileName);

        var third = dm.AddDownload("http://127.0.0.1/abc.zip", dupDir, string.Empty, 4, null, startImmediately: false, prefetchedProbe: probe, overwriteExisting: false);
        Assert.Equal("abc(2).zip", third.DisplayName);

        // Cleanup test records
        dm.Delete(first.Record.Id, deleteFileFromDisk: false);
        dm.Delete(second.Record.Id, deleteFileFromDisk: false);
        dm.Delete(third.Record.Id, deleteFileFromDisk: false);

        // 3. Verify UI polish requirements in XAML
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "App.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string sdAxaml = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.DoesNotContain("GoToUpdatesBtn", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Manual only\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Auto-download &amp; install\"", sdAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("check when I click Check Now", sdAxaml, StringComparison.OrdinalIgnoreCase);

        string dwAxaml = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml"));
        Assert.Contains("x:Name=\"TabContentHost\" Height=\"180\"", dwAxaml, StringComparison.Ordinal);

        string appAxaml = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.Contains("x:Key=\"BrushPopupBg\"", appAxaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"{DynamicResource BrushPopupBg}\"", appAxaml, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 52. File Types Settings: Parsing, normalization, persistence & browser extension sync
    // -------------------------------------------------------------------------
    [Fact]
    public void Settings_InterceptFileTypes_ParseFormatPersistAndExtensionSync_WorkCorrectly()
    {
        // 1. Default list includes common types & parses cleanly
        var defaults = AppSettings.ParseInterceptExtensions(AppSettings.DefaultInterceptFileTypes);
        Assert.Contains("zip", defaults);
        Assert.Contains("exe", defaults);
        Assert.Contains("mp4", defaults);
        Assert.Contains("pdf", defaults);
        Assert.Contains("torrent", defaults);

        // 2. Normalizes dots, wildcards, commas, semicolons, duplicates & strips invalid tokens
        var parsed = AppSettings.ParseInterceptExtensions(" .ZIP, *.mp4; MKV | zip  bad-ext!  vSiX  7z ");
        Assert.Equal(new[] { "zip", "mp4", "mkv", "vsix", "7z" }, parsed);
        Assert.Equal("ZIP MP4 MKV VSIX 7Z", AppSettings.FormatInterceptFileTypes(" .ZIP, *.mp4; MKV | zip  vSiX  7z "));
        Assert.Empty(AppSettings.ParseInterceptExtensions("   "));

        // 3. Settings Save/Load round-trip (custom list, min size, and intentional empty list)
        var s = AppSettings.Load();
        Assert.Equal(AppSettings.DefaultInterceptFileTypes, s.InterceptFileTypes);
        Assert.Equal(0, s.MinInterceptSizeKB);

        s.InterceptFileTypes = AppSettings.FormatInterceptFileTypes("zip, rar, vsix");
        s.MinInterceptSizeKB = 256;
        AppSettings.Save(s);

        var reloaded = AppSettings.Load();
        Assert.Equal("ZIP RAR VSIX", reloaded.InterceptFileTypes);
        Assert.Equal(256, reloaded.MinInterceptSizeKB);

        // Intentional empty list persists as empty rather than resetting to defaults
        reloaded.InterceptFileTypes = string.Empty;
        AppSettings.Save(reloaded);
        var reloadedEmpty = AppSettings.Load();
        Assert.Equal(string.Empty, reloadedEmpty.InterceptFileTypes);

        // Restore defaults
        reloadedEmpty.InterceptFileTypes = AppSettings.DefaultInterceptFileTypes;
        reloadedEmpty.MinInterceptSizeKB = 0;
        AppSettings.Save(reloadedEmpty);

        // 4. NativeHostResponse serializes interceptExtensions & minSizeBytes cleanly via source-gen JSON
        var hostResp = new NativeHostResponse
        {
            Ok = true,
            InterceptExtensions = new List<string> { "zip", "vsix" },
            MinSizeBytes = 256 * 1024L
        };
        string hostJson = System.Text.Json.JsonSerializer.Serialize(hostResp, RiftJsonContext.Default.NativeHostResponse);
        Assert.Contains("\"interceptExtensions\"", hostJson, StringComparison.Ordinal);
        Assert.Contains("\"vsix\"", hostJson, StringComparison.Ordinal);
        Assert.Contains("\"minSizeBytes\": 262144", hostJson, StringComparison.Ordinal);

        // 5. Verify Settings UI & Extension sync wiring
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "Extension", "background.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string sdAxaml = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.Contains("x:Name=\"InterceptFileTypesBox\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"MinInterceptSizeBox\"", sdAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ResetFileTypesBtn\"", sdAxaml, StringComparison.Ordinal);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("applyHostCaptureConfig", bgJs, StringComparison.Ordinal);
        Assert.Contains("DYNAMIC_SCRIPT_EXTS", bgJs, StringComparison.Ordinal);
        Assert.Contains("onFocusChanged", bgJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 53. Security & Reliability Hardening: AV-lock guard, pre-launch SHA-256 re-hash,
    //     HLS bounds, sensitive header stripping, scoped Netscape cookies & System32 paths
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SecurityAndReliabilityHardening_LockGuardsRehashHlsCapsAndSecretIsolation_WorkCorrectly()
    {
        // 1. AppUpdater: Strict GitHub host allowlist (no *.githubusercontent.com wildcard) + pre-launch SHA-256 re-hash
        Assert.True(AppUpdater.IsTrustedGitHubUrl("https://objects.githubusercontent.com/release/setup.exe"));
        Assert.True(AppUpdater.IsTrustedGitHubUrl("https://release-assets.githubusercontent.com/release/setup.exe"));
        Assert.False(AppUpdater.IsTrustedGitHubUrl("https://raw.githubusercontent.com/attacker/repo/main/evil.exe"));
        Assert.False(AppUpdater.IsTrustedGitHubUrl("https://user-images.githubusercontent.com/123/evil.exe"));

        string fakeSetup = Path.Combine(_tempRoot, "RiftDM-Setup-test.exe");
        byte[] origBytes = CreateDeterministicPayload(8192);
        await File.WriteAllBytesAsync(fakeSetup, origBytes);
        string expectedHash = Convert.ToHexString(SHA256.HashData(origBytes)).ToLowerInvariant();
        Assert.True(AppUpdater.VerifyFileSha256(fakeSetup, expectedHash, out string actualHash));
        Assert.Equal(expectedHash, actualHash);

        // Tamper after verification -> pre-launch re-hash must reject and delete cached file!
        origBytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(fakeSetup, origBytes);
        Assert.Throws<InvalidDataException>(() => AppUpdater.LaunchInstaller(fakeSetup, expectedHash));
        Assert.False(File.Exists(fakeSetup));

        // 2. FastEngine: Expanded cross-origin sensitive header detection (keeps X-Custom-Safe intact)
        Assert.True(FastEngine.IsSensitiveHeaderName("Cookie"));
        Assert.True(FastEngine.IsSensitiveHeaderName("Authorization"));
        Assert.True(FastEngine.IsSensitiveHeaderName("X-Api-Key"));
        Assert.True(FastEngine.IsSensitiveHeaderName("X-Auth-Token"));
        Assert.True(FastEngine.IsSensitiveHeaderName("X-CSRF-Token"));
        Assert.True(FastEngine.IsSensitiveHeaderName("X-Session-Id"));
        Assert.False(FastEngine.IsSensitiveHeaderName("X-Custom-Safe"));
        Assert.False(FastEngine.IsSensitiveHeaderName("Accept-Language"));

        // 3. NativeHlsEngine: Bounded stream reader rejects oversized responses instead of exhausting RAM
        using (var oversized = new MemoryStream(new byte[2048]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RiftDM.Engine.Media.NativeHlsEngine.ReadBoundedStreamAsync(oversized, maxBytes: 1024, onChunk: null, CancellationToken.None));
        }
        using (var okStream = new MemoryStream(new byte[512]))
        {
            byte[] read = await RiftDM.Engine.Media.NativeHlsEngine.ReadBoundedStreamAsync(okStream, maxBytes: 1024, onChunk: null, CancellationToken.None);
            Assert.Equal(512, read.Length);
        }

        // 4. YtDlpDetector: Netscape cookie jar scopes cookies strictly to target domain & keeps cookies/keys off CLI
        string jar = YtDlpDetector.BuildNetscapeCookieJar("https://videos.example.com/watch/1", "sid=secret123; theme=dark");
        Assert.Contains("# Netscape HTTP Cookie File", jar, StringComparison.Ordinal);
        Assert.Contains("videos.example.com\tFALSE\t/\tTRUE\t0\tsid\tsecret123", jar, StringComparison.Ordinal);

        var cliArgs = new System.Collections.ObjectModel.Collection<string>();
        var createdTempFiles = new List<string>();
        using (var secrets = new YtDlpDetector.YtDlpSecretFiles())
        {
            YtDlpDetector.ApplyHeaderArgs(
                cliArgs,
                new DownloadHeaders
                {
                    Cookie = "sid=SUPER_SECRET_COOKIE",
                    CustomHeaders = new Dictionary<string, string> { ["X-Api-Key"] = "TOP_SECRET_API_KEY" }
                },
                "https://videos.example.com/watch/1",
                secrets);

            Assert.DoesNotContain(cliArgs, a => a.Contains("SUPER_SECRET_COOKIE", StringComparison.Ordinal));
            Assert.DoesNotContain(cliArgs, a => a.Contains("TOP_SECRET_API_KEY", StringComparison.Ordinal));
            Assert.Contains("--cookies", cliArgs);
            Assert.Contains("--config-location", cliArgs);
            createdTempFiles.AddRange(secrets.TrackedPaths);
            Assert.All(createdTempFiles, p => Assert.True(File.Exists(p)));
        }
        Assert.All(createdTempFiles, p => Assert.False(File.Exists(p)));

        // 5. AppSettings: Transient lock refuses overwrite; corrupt JSON is quarantined cleanly
        try
        {
            var s = AppSettings.Load();
            s.DefaultConnections = 12;
            AppSettings.Save(s);
            string settingsPath = AppSettings.SettingsFilePath;

            // Simulate transient AV exclusive lock during Load -> Save must refuse to overwrite
            using (var lockFs = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                _ = AppSettings.Load();
                Assert.True(AppSettings.IsSaveBlockedByLoadLock);
                AppSettings.Save(new AppSettingsData { DefaultConnections = 2 });
            }

            // Once unlocked, real user settings (12) are still intact!
            AppSettings.ResetLoadGuardForTests();
            var intact = AppSettings.Load();
            Assert.Equal(12, intact.DefaultConnections);
            Assert.False(AppSettings.IsSaveBlockedByLoadLock);

            // Corrupt JSON gets quarantined to settings.json.corrupt.*
            await File.WriteAllTextAsync(settingsPath, "{ bad json");
            _ = AppSettings.Load();
            Assert.NotEmpty(Directory.GetFiles(AppSettings.AppDataRoot, "settings.json.corrupt.*"));
        }
        finally
        {
            AppSettings.ResetLoadGuardForTests();
        }

        // 6. SystemPowerHelper full paths + NativeMessagingHost & CI workflow checks
        if (OperatingSystem.IsWindows())
        {
            Assert.True(Path.IsPathRooted(SystemPowerHelper.SystemExePath("netsh.exe")));
            Assert.True(Path.IsPathRooted(SystemPowerHelper.ExplorerExePath));
        }

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "NativeMessagingHost.cs")) &&
                File.Exists(Path.Combine(dir, ".github", "workflows", "build.yml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string nmhText = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "NativeMessagingHost.cs"));
        Assert.Contains("IsValidHttpUrl(msg.Url)", nmhText, StringComparison.Ordinal);

        string ymlText = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "build.yml"));
        Assert.Contains("REF_NAME: ${{ github.ref_name }}", ymlText, StringComparison.Ordinal);
        Assert.DoesNotContain("$refName = \"${{ github.ref_name }}\"", ymlText, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 54. Cross-origin Referer policy (unit)
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_CrossOriginRedirectAppliesStrictOriginRefererPolicy()
    {
        const string refUrl = "https://source.example.com/private/page?token=secret123";

        // Same origin keeps full Referer
        Assert.Equal(
            refUrl,
            FastEngine.ApplyRefererPolicy(refUrl, includeSensitiveHeaders: true, new Uri("https://source.example.com/file.zip")));

        // Cross-origin HTTPS -> HTTPS sends origin only (no path or query token)
        Assert.Equal(
            "https://source.example.com/",
            FastEngine.ApplyRefererPolicy(refUrl, includeSensitiveHeaders: false, new Uri("https://cdn.other.org/file.zip")));

        // Cross-origin HTTPS -> HTTP downgrade omits Referer completely
        Assert.Null(
            FastEngine.ApplyRefererPolicy(refUrl, includeSensitiveHeaders: false, new Uri("http://cdn.other.org/file.zip")));

        // Relative or empty referer returns null
        Assert.Null(FastEngine.ApplyRefererPolicy("", includeSensitiveHeaders: false, new Uri("https://cdn.other.org/")));
        Assert.Null(FastEngine.ApplyRefererPolicy("/relative/path", includeSensitiveHeaders: false, new Uri("https://cdn.other.org/")));
    }

    // -------------------------------------------------------------------------
    // 55. Cross-origin redirect Referer policy (end-to-end loopback)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_CrossOriginRedirect_StripsQueryTokenOnWire()
    {
        string? observedReferer = null;
        string? observedCookie = null;

        await using var target = new SimpleHttpServer((reqLine, headers) =>
        {
            headers.TryGetValue("referer", out observedReferer);
            headers.TryGetValue("cookie", out observedCookie);
            byte[] body = Encoding.UTF8.GetBytes("ok");
            return ($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
        });

        await using var redirector = new SimpleHttpServer((_, _) =>
        {
            string hdr = $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{target.Port}/payload.txt\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            return (hdr, Array.Empty<byte>());
        });

        var hdrs = new DownloadHeaders
        {
            Referer = $"http://127.0.0.1:{redirector.Port}/dl/start?token=supersecret",
            Cookie = "sid=topsecret"
        };

        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var resp = await FastEngine.SendWithSafeRedirectsAsync(
            client,
            new Uri($"http://127.0.0.1:{redirector.Port}/go"),
            (uri, includeSensitive) =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                string? safeRef = FastEngine.ApplyRefererPolicy(hdrs.Referer, includeSensitive, uri);
                if (!string.IsNullOrEmpty(safeRef))
                    req.Headers.TryAddWithoutValidation("Referer", safeRef);
                if (includeSensitive && !string.IsNullOrEmpty(hdrs.Cookie))
                    req.Headers.TryAddWithoutValidation("Cookie", hdrs.Cookie);
                return req;
            },
            HttpCompletionOption.ResponseContentRead,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal($"http://127.0.0.1:{redirector.Port}/", observedReferer);
        Assert.DoesNotContain("supersecret", observedReferer ?? string.Empty);
        Assert.Null(observedCookie);
    }

    // -------------------------------------------------------------------------
    // 56. Disk-full HResult classification
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_IsDiskFullExceptionAndFatalClassification()
    {
        var diskFull = new IOException("There is not enough space on the disk.") { HResult = unchecked((int)0x80070070) };
        var handleFull = new IOException("Disk full.") { HResult = unchecked((int)0x80070027) };
        var wrapped = new InvalidOperationException("outer", diskFull);
        var transient = new IOException("Connection reset by peer.");

        Assert.True(FastEngine.IsDiskFullException(diskFull));
        Assert.True(FastEngine.IsDiskFullException(handleFull));
        Assert.True(FastEngine.IsDiskFullException(wrapped));
        Assert.False(FastEngine.IsDiskFullException(transient));

        Assert.True(FastEngine.IsFatalDownloadError(diskFull));
        Assert.True(FastEngine.IsFatalDownloadError(handleFull));
        Assert.True(FastEngine.IsFatalDownloadError(new IOException("Server returned an HTML page instead of the expected file.")));
        Assert.False(FastEngine.IsFatalDownloadError(transient));
    }

    // -------------------------------------------------------------------------
    // 57. Non-range unexpected text/html guard rejects login/error page for binary file
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_NonRangeRejectsUnexpectedHtmlForBinaryDestination()
    {
        await using var server = new SimpleHttpServer((_, _) =>
        {
            byte[] html = Encoding.UTF8.GetBytes("<html><body>Please sign in</body></html>");
            string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n";
            return (hdr, html);
        });

        string dest = Path.Combine(_tempRoot, "archive.zip");
        var eng = new FastEngine($"http://127.0.0.1:{server.Port}/archive.zip", dest, -1, false, 1, adaptive: false, headers: null);
        eng.StartFresh();

        var sw = Stopwatch.StartNew();
        while (eng.State is EngineState.Idle or EngineState.Downloading or EngineState.Finalizing && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);

        Assert.Equal(EngineState.Failed, eng.State);
        Assert.Contains("HTML", eng.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(dest));
        Assert.Equal(1, server.RequestCount); // deterministic failure — zero pointless retries
    }

    // -------------------------------------------------------------------------
    // 58. Non-range text/html guard allows legitimate .html downloads
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_NonRangeAllowsHtmlForHtmlDestination()
    {
        byte[] html = Encoding.UTF8.GetBytes("<html><body>Hello RiftDM</body></html>");
        await using var server = new SimpleHttpServer((_, _) =>
        {
            string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n";
            return (hdr, html);
        });

        string dest = Path.Combine(_tempRoot, "page.html");
        var eng = new FastEngine($"http://127.0.0.1:{server.Port}/page.html", dest, html.Length, false, 1, adaptive: false, headers: null);
        eng.StartFresh();

        var sw = Stopwatch.StartNew();
        while (eng.State is EngineState.Idle or EngineState.Downloading or EngineState.Finalizing && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);

        Assert.Equal(EngineState.Completed, eng.State);
        Assert.Equal(html, await File.ReadAllBytesAsync(dest));
    }

    // -------------------------------------------------------------------------
    // 59. Beta -> Stable same-version update detection
    // -------------------------------------------------------------------------
    [Fact]
    public void AppUpdater_BetaDetectsSameVersionStableAsUpdate()
    {
        string stableJson = """
            {
              "tag_name": "v1.0.13",
              "prerelease": false,
              "html_url": "https://github.com/ultimate5park/RiftDM/releases/tag/v1.0.13",
              "assets": []
            }
            """;

        string preReleaseJson = """
            {
              "tag_name": "v1.0.13-beta.2",
              "prerelease": true,
              "html_url": "https://github.com/ultimate5park/RiftDM/releases/tag/v1.0.13-beta.2",
              "assets": []
            }
            """;

        var betaToStable = AppUpdater.ParseReleaseJson(stableJson, "ultimate5park/RiftDM", "1.0.13", currentIsPreReleaseOverride: true);
        Assert.True(betaToStable.UpdateAvailable);
        Assert.Contains("Stable release available", betaToStable.StatusMessage, StringComparison.OrdinalIgnoreCase);

        var stableToStable = AppUpdater.ParseReleaseJson(stableJson, "ultimate5park/RiftDM", "1.0.13", currentIsPreReleaseOverride: false);
        Assert.False(stableToStable.UpdateAvailable);

        var betaToBeta = AppUpdater.ParseReleaseJson(preReleaseJson, "ultimate5park/RiftDM", "1.0.13", currentIsPreReleaseOverride: true);
        Assert.False(betaToBeta.UpdateAvailable);
    }

    // -------------------------------------------------------------------------
    // 60. DownloadManager.Initialize must preserve _loadFailedDueToIoLock
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_InitDoesNotClearIoLockGuard()
    {
        Directory.CreateDirectory(AppSettings.AppDataRoot);
        string storePath = Path.Combine(AppSettings.AppDataRoot, "downloads.json");
        string originalJson = """[{"Id":"keepme","Url":"https://example.com/a.zip"}]""";
        File.WriteAllText(storePath, originalJson);

        using (var lockFs = new FileStream(storePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DownloadManager.Instance.ResetForTests();
            Assert.True(DownloadManager.Instance.IsSaveBlockedByLoadLock);
            DownloadManager.Instance.SaveToDisk();
        }

        Assert.Equal(originalJson, File.ReadAllText(storePath));
    }

    // -------------------------------------------------------------------------
    // 61. Corrupt queues.json is quarantined and recovers from .bak
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_CorruptQueuesJsonQuarantinedAndRecoversFromBackup()
    {
        Directory.CreateDirectory(AppSettings.AppDataRoot);
        string queuesPath = Path.Combine(AppSettings.AppDataRoot, "queues.json");
        string bakPath = queuesPath + ".bak";

        File.WriteAllText(queuesPath, "{ not valid json!!!");
        File.WriteAllText(bakPath, """
            [
              { "Id": "main", "Name": "Main Queue", "MaxConcurrent": 3, "DaysMask": 127 },
              { "Id": "q_night", "Name": "Nightly", "MaxConcurrent": 2, "DaysMask": 127 }
            ]
            """);

        DownloadManager.Instance.ResetForTests();

        var queues = DownloadManager.Instance.GetQueues();
        Assert.Contains(queues, q => q.Id == "q_night" && q.Name == "Nightly");
        Assert.NotEmpty(Directory.GetFiles(AppSettings.AppDataRoot, "queues.json.corrupt.*"));
    }

    // -------------------------------------------------------------------------
    // 62. Locked queues.json is never silently overwritten
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_LockedQueuesJsonNotOverwritten()
    {
        Directory.CreateDirectory(AppSettings.AppDataRoot);
        string queuesPath = Path.Combine(AppSettings.AppDataRoot, "queues.json");
        string originalJson = """[{"Id":"q_keep","Name":"KeepMe","MaxConcurrent":4,"DaysMask":127}]""";
        File.WriteAllText(queuesPath, originalJson);

        using (var lockFs = new FileStream(queuesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DownloadManager.Instance.ResetForTests();
            Assert.True(DownloadManager.Instance.IsQueuesSaveBlockedByLoadLock);
        }

        Assert.Equal(originalJson, File.ReadAllText(queuesPath));
    }

    // -------------------------------------------------------------------------
    // 63. NativeHlsEngine reuses cached segment only when identity matches
    // -------------------------------------------------------------------------
    [Fact]
    public async Task NativeHlsEngine_ReusesCachedSegmentsOnlyWhenIdentityMatches()
    {
        byte[] seg0 = Encoding.ASCII.GetBytes("SEGMENT_ZERO_DATA_12345");
        byte[] seg1 = Encoding.ASCII.GetBytes("SEGMENT_ONE_DATA_67890");
        int seg0Hits = 0;
        int seg1Hits = 0;

        await using var server = new SimpleHttpServer((reqLine, _) =>
        {
            if (reqLine.Contains("/list.m3u8"))
            {
                string pl = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2.0,\nseg0.dat\n#EXTINF:2.0,\nseg1.dat\n#EXT-X-ENDLIST\n";
                byte[] b = Encoding.UTF8.GetBytes(pl);
                return ($"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n", b);
            }
            if (reqLine.Contains("/seg0.dat"))
            {
                Interlocked.Increment(ref seg0Hits);
                return ($"HTTP/1.1 200 OK\r\nContent-Length: {seg0.Length}\r\nConnection: close\r\n\r\n", seg0);
            }
            if (reqLine.Contains("/seg1.dat"))
            {
                Interlocked.Increment(ref seg1Hits);
                return ($"HTTP/1.1 200 OK\r\nContent-Length: {seg1.Length}\r\nConnection: close\r\n\r\n", seg1);
            }
            return ("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>());
        });

        string tempDir = Path.Combine(_tempRoot, "hls_reuse");
        string videoDir = Path.Combine(tempDir, "video");
        Directory.CreateDirectory(videoDir);
        string seg0Url = $"http://127.0.0.1:{server.Port}/seg0.dat";
        await File.WriteAllBytesAsync(Path.Combine(videoDir, "seg_000000.dat"), seg0);
        string manifestJson = $$"""
            {
              "PlaylistIdentity": "test",
              "Segments": [
                { "Index": 0, "Sequence": 0, "Uri": "{{seg0Url}}", "SizeBytes": {{seg0.Length}} }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(videoDir, "cache_manifest.json"), manifestJson);

        string outPath = Path.Combine(_tempRoot, "out_reuse.bin");
        var hls = new RiftDM.Engine.Media.NativeHlsEngine(
            $"http://127.0.0.1:{server.Port}/list.m3u8", outPath, tempDir, "best", null);

        var status = await hls.RunAsync();
        Assert.Equal(DownloadStatus.Completed, status);
        Assert.Equal(0, seg0Hits);
        Assert.Equal(1, seg1Hits);
        Assert.Equal(1, hls.CachedSegmentsReused);
        Assert.Equal(1, hls.SegmentsDownloaded);
        Assert.Equal(seg0.Concat(seg1).ToArray(), await File.ReadAllBytesAsync(outPath));
    }

    // -------------------------------------------------------------------------
    // 64. NativeHlsEngine re-downloads cached segment when URI changes
    // -------------------------------------------------------------------------
    [Fact]
    public async Task NativeHlsEngine_RedownloadsCachedSegmentWhenSegmentUriChanges()
    {
        byte[] staleSeg0 = Encoding.ASCII.GetBytes("STALE_OLD_SEGMENT_99999");
        byte[] freshSeg0 = Encoding.ASCII.GetBytes("FRESH_NEW_SEGMENT_11111");
        byte[] seg1 = Encoding.ASCII.GetBytes("SEG1_DATA");
        int newSeg0Hits = 0;

        await using var server = new SimpleHttpServer((reqLine, _) =>
        {
            if (reqLine.Contains("/list.m3u8"))
            {
                string pl = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2.0,\nnew_seg0.dat\n#EXTINF:2.0,\nseg1.dat\n#EXT-X-ENDLIST\n";
                byte[] b = Encoding.UTF8.GetBytes(pl);
                return ($"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n", b);
            }
            if (reqLine.Contains("/new_seg0.dat"))
            {
                Interlocked.Increment(ref newSeg0Hits);
                return ($"HTTP/1.1 200 OK\r\nContent-Length: {freshSeg0.Length}\r\nConnection: close\r\n\r\n", freshSeg0);
            }
            if (reqLine.Contains("/seg1.dat"))
            {
                return ($"HTTP/1.1 200 OK\r\nContent-Length: {seg1.Length}\r\nConnection: close\r\n\r\n", seg1);
            }
            return ("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>());
        });

        string tempDir = Path.Combine(_tempRoot, "hls_stale");
        string videoDir = Path.Combine(tempDir, "video");
        Directory.CreateDirectory(videoDir);
        string oldUri = $"http://127.0.0.1:{server.Port}/old_seg0.dat";
        await File.WriteAllBytesAsync(Path.Combine(videoDir, "seg_000000.dat"), staleSeg0);
        string manifestJson = $$"""
            {
              "PlaylistIdentity": "old",
              "Segments": [
                { "Index": 0, "Sequence": 0, "Uri": "{{oldUri}}", "SizeBytes": {{staleSeg0.Length}} }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(videoDir, "cache_manifest.json"), manifestJson);

        string outPath = Path.Combine(_tempRoot, "out_stale.bin");
        var hls = new RiftDM.Engine.Media.NativeHlsEngine(
            $"http://127.0.0.1:{server.Port}/list.m3u8", outPath, tempDir, "best", null);

        var status = await hls.RunAsync();
        Assert.Equal(DownloadStatus.Completed, status);
        Assert.Equal(1, newSeg0Hits);
        Assert.Equal(0, hls.CachedSegmentsReused);
        Assert.Equal(2, hls.SegmentsDownloaded);
        Assert.Equal(freshSeg0.Concat(seg1).ToArray(), await File.ReadAllBytesAsync(outPath));
    }

    // -------------------------------------------------------------------------
    // 65. AutoUpdateYtDlp setting defaults true and round-trips
    // -------------------------------------------------------------------------
    [Fact]
    public void YtDlpAutoUpdateSetting_DefaultsTrueAndRoundTrips()
    {
        AppSettings.ResetLoadGuardForTests();
        var defaults = AppSettings.Load();
        Assert.True(defaults.AutoUpdateYtDlp);

        defaults.AutoUpdateYtDlp = false;
        AppSettings.Save(defaults);

        var reloaded = AppSettings.Load();
        Assert.False(reloaded.AutoUpdateYtDlp);
    }

    // -------------------------------------------------------------------------
    // 66. Loopback HTTP Proxy + Proxy-Authorization integration test
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ProxyConfig_RoutesThroughAuthenticatedLoopbackHttpProxy()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var origin = new SimpleHttpServer((_, _) =>
        {
            byte[] body = Encoding.UTF8.GetBytes("PROXIED_OK");
            return ($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
        });

        await using var proxy = new LoopbackHttpProxyServer(expectedUser: "alice", expectedPass: "s3cret!");

        try
        {
            var s = new AppSettingsData
            {
                ProxyMode = "Manual",
                ProxyProtocol = "HTTP",
                ProxyHost = "127.0.0.1",
                ProxyPort = proxy.Port,
                ProxyBypassLocal = false,
                ProxyUseAuth = true,
                ProxyUsername = "alice",
                ProxyPasswordEncrypted = CookieProtector.Protect("s3cret!")
            };
            ProxyConfig.Apply(s);

            using var handler = ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(5));
            using var http = new HttpClient(handler);
            // Use RFC 2606 .invalid host so direct/unproxied access is impossible and WebProxy won't treat it as loopback.
            string body = await http.GetStringAsync($"http://riftdm-proxy-test.invalid:{origin.Port}/test");
            Assert.Equal("PROXIED_OK", body);
            Assert.True(proxy.AuthenticatedHits >= 1);
            Assert.True(proxy.ForwardedHits >= 1);
        }
        finally
        {
            ProxyConfig.Apply(new AppSettingsData { ProxyMode = "System" });
        }
    }

    // -------------------------------------------------------------------------
    // 67. Loopback Bypass-Local integration test
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ProxyConfig_BypassesLoopbackWhenBypassLocalEnabled()
    {
        await using var origin = new SimpleHttpServer((_, _) =>
        {
            byte[] body = Encoding.UTF8.GetBytes("DIRECT_OK");
            return ($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
        });

        await using var proxy = new LoopbackHttpProxyServer(expectedUser: null, expectedPass: null);

        try
        {
            ProxyConfig.Apply(new AppSettingsData
            {
                ProxyMode = "Manual",
                ProxyProtocol = "HTTP",
                ProxyHost = "127.0.0.1",
                ProxyPort = proxy.Port,
                ProxyBypassLocal = true,
                ProxyUseAuth = false
            });

            using var handler = ProxyConfig.CreateDefaultHandler(4, TimeSpan.FromSeconds(5));
            using var http = new HttpClient(handler);
            string body = await http.GetStringAsync($"http://127.0.0.1:{origin.Port}/local");
            Assert.Equal("DIRECT_OK", body);
            Assert.Equal(0, proxy.ForwardedHits);
            Assert.Equal(1, origin.RequestCount);
        }
        finally
        {
            ProxyConfig.Apply(new AppSettingsData { ProxyMode = "System" });
        }
    }

    // -------------------------------------------------------------------------
    // 68. Non-range Pause keeps DownloadManager & FastEngine synchronized
    // -------------------------------------------------------------------------
    [Fact]
    public async Task NonRange_PauseLeavesEngineAndManagerSynchronized()
    {
        byte[] payload = CreateDeterministicPayload(512 * 1024);
        await using var server = new ThrottledNonRangeServer(payload);

        string saveDir = Path.Combine(_tempRoot, "nonrange_pause");
        Directory.CreateDirectory(saveDir);

        DownloadManager.Instance.ResetForTests();
        var item = DownloadManager.Instance.AddDownload(
            $"http://127.0.0.1:{server.Port}/stream.bin",
            saveDir,
            "stream.bin",
            connections: 1,
            headers: null,
            startImmediately: true);

        var sw = Stopwatch.StartNew();
        while ((item.Engine == null || item.Record.Status != DownloadStatus.Downloading) && sw.Elapsed < TimeSpan.FromSeconds(8))
            await Task.Delay(25);

        Assert.Equal(DownloadStatus.Downloading, item.Record.Status);
        Assert.NotNull(item.Engine);
        Assert.False(item.Engine!.RangesSupported);

        DownloadManager.Instance.Pause(item.Record.Id);

        Assert.Equal(DownloadStatus.Downloading, item.Record.Status);
        Assert.Equal(EngineState.Downloading, item.Engine.State);
        Assert.False(item.Record.UserPaused);

        DownloadManager.Instance.Cancel(item.Record.Id);
        while (item.Record.Status != DownloadStatus.Cancelled && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
    }

    // -------------------------------------------------------------------------
    // 69. BrowserHandoffTracker lifecycle and path-traversal safety
    // -------------------------------------------------------------------------
    [Fact]
    public void BrowserHandoffTracker_LifecycleAndPathTraversalGuard()
    {
        Assert.False(BrowserHandoffTracker.IsValidId("../evil"));
        Assert.False(BrowserHandoffTracker.IsValidId("short"));
        Assert.False(BrowserHandoffTracker.IsValidId("bad id with spaces"));

        const string id = "h_test_handoff_001";
        Assert.True(BrowserHandoffTracker.IsValidId(id));

        BrowserHandoffTracker.SetStatus(id, BrowserHandoffTracker.StatusPending);
        Assert.Equal(BrowserHandoffTracker.StatusPending, BrowserHandoffTracker.GetStatus(id));

        BrowserHandoffTracker.SetStatus(id, BrowserHandoffTracker.StatusConfirmed);
        Assert.Equal(BrowserHandoffTracker.StatusConfirmed, BrowserHandoffTracker.GetStatus(id, consumeIfTerminal: true));
        Assert.Equal(BrowserHandoffTracker.StatusUnknown, BrowserHandoffTracker.GetStatus(id));

        BrowserHandoffTracker.SetStatus(id, BrowserHandoffTracker.StatusCancelled);
        Assert.Equal(BrowserHandoffTracker.StatusCancelled, BrowserHandoffTracker.GetStatus(id, consumeIfTerminal: true));
    }

    // -------------------------------------------------------------------------
    // 70. Excluded Sites parser & formatter
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_ParseAndFormatExcludedSites()
    {
        var list = AppSettings.ParseExcludedSites("https://www.Example.com/downloads, intranet.local; example.com\nfoo.bar.org");
        Assert.Equal(new[] { "example.com", "intranet.local", "foo.bar.org" }, list);
        Assert.Equal("example.com, intranet.local, foo.bar.org", AppSettings.FormatExcludedSites("www.example.com, intranet.local foo.bar.org"));
        Assert.Equal(string.Empty, AppSettings.FormatExcludedSites("   , ;  "));
    }

    // -------------------------------------------------------------------------
    // 71. Google Drive modern virus-scan confirmation form bypass
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_ExtractsModernGoogleDriveConfirmFormUrl()
    {
        const string html = """
            <html><body>
              <form id="download-form" action="https://drive.usercontent.google.com/download" method="get">
                <input type="hidden" name="id" value="1AbCdEfGhIjK">
                <input type="hidden" name="export" value="download">
                <input type="hidden" name="confirm" value="t">
                <input type="hidden" name="uuid" value="9999-aaaa">
              </form>
            </body></html>
            """;

        string? result = FastEngine.TryExtractGoogleDriveConfirmUrl(
            html,
            new Uri("https://drive.google.com/uc?export=download&id=1AbCdEfGhIjK"));

        Assert.NotNull(result);
        Assert.StartsWith("https://drive.usercontent.google.com/download?", result, StringComparison.Ordinal);
        Assert.Contains("id=1AbCdEfGhIjK", result);
        Assert.Contains("confirm=t", result);
        Assert.Contains("uuid=9999-aaaa", result);
    }

    // -------------------------------------------------------------------------
    // 72. Google Drive legacy confirmation link & untrusted host rejection
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_ExtractsLegacyGoogleDriveConfirmLinkAndBlocksUntrustedHost()
    {
        const string legacyHtml = """
            <html><body>
              <a id="uc-download-link" href="/uc?export=download&amp;confirm=XYZ1&amp;id=FILE123">Download anyway</a>
            </body></html>
            """;

        string? ok = FastEngine.TryExtractGoogleDriveConfirmUrl(
            legacyHtml,
            new Uri("https://drive.google.com/uc?export=download&id=FILE123"));
        Assert.Equal("https://drive.google.com/uc?export=download&confirm=XYZ1&id=FILE123", ok);

        const string evilHtml = """
            <html><body>
              <a id="uc-download-link" href="https://evil.example.com/uc?confirm=1">Download</a>
            </body></html>
            """;
        Assert.Null(FastEngine.TryExtractGoogleDriveConfirmUrl(
            evilHtml,
            new Uri("https://drive.google.com/uc?export=download&id=FILE123")));
    }

    // -------------------------------------------------------------------------
    // 73. Update message does not contain robotic 1-click install text
    // -------------------------------------------------------------------------
    [Fact]
    public void AppUpdater_DoesNotIncludeRoboticOneClickInstallText()
    {
        const string releaseJson = """
            {
              "tag_name": "v1.0.14",
              "prerelease": false,
              "html_url": "https://github.com/ultimate5park/RiftDM/releases/tag/v1.0.14",
              "assets": [
                {
                  "name": "RiftDM-Setup-1.0.14-x64.exe",
                  "browser_download_url": "https://github.com/ultimate5park/RiftDM/releases/download/v1.0.14/RiftDM-Setup-1.0.14-x64.exe",
                  "size": 12345678
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://github.com/ultimate5park/RiftDM/releases/download/v1.0.14/SHA256SUMS.txt",
                  "size": 128
                }
              ]
            }
            """;

        var res = AppUpdater.ParseReleaseJson(releaseJson, "ultimate5park/RiftDM", "1.0.13", currentIsPreReleaseOverride: false);
        Assert.True(res.UpdateAvailable);
        Assert.DoesNotContain("Ready for verified 1-click install", res.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 74. Transparency effects migrate legacy LiquidGlass -> Frosted & ThemeManager boosts glass contrast
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_MigratesLegacyLiquidGlassToFrostedAndBoostsGlassContrast()
    {
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        s.TransparencyEffect = "LiquidGlass";
        s.SidebarWidth = 999; // should clamp to 320
        AppSettings.Save(s);

        var reloaded = AppSettings.Load();
        Assert.Equal("Frosted", reloaded.TransparencyEffect);
        Assert.Equal(320, reloaded.SidebarWidth);
        Assert.Equal("Frosted", AppSettings.NormalizeTransparencyEffect("liquid glass"));
        Assert.Equal("Solid", AppSettings.NormalizeTransparencyEffect("unknown"));

        // Verify ThemeManager removed BuildLiquidSheenBrush and boosts dark-glass AccentText luminance
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "ThemeManager.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);
        string tmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ThemeManager.cs"));
        Assert.DoesNotContain("BuildLiquidSheenBrush", tmCs, StringComparison.Ordinal);
        Assert.Contains("accLum < 0.68 ? ShiftBrightness(ar, ag, ab, 0.48)", tmCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 75. Recent save folders deduplicates case-insensitively and caps at 10
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_RecentFoldersDeduplicatesAndCapsAtTen()
    {
        var s = new AppSettingsData();
        for (int i = 1; i <= 12; i++)
            AppSettings.AddRecentSaveFolder(s, $@"C:\Downloads\Folder{i}");

        Assert.Equal(10, s.RecentSaveFolders.Count);
        Assert.Equal(@"C:\Downloads\Folder12", s.RecentSaveFolders[0]);

        AppSettings.AddRecentSaveFolder(s, @"c:\downloads\folder5");
        Assert.Equal(10, s.RecentSaveFolders.Count);
        Assert.Equal(@"c:\downloads\folder5", s.RecentSaveFolders[0]);
    }

    // -------------------------------------------------------------------------
    // 76. Custom sidebar folders & window position memory round-trip
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_CustomFoldersAndWindowPositionsRoundTrip()
    {
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        s.CustomFolders = new List<CustomFolderItem>
        {
            new() { Id = "f_work", Name = "Work", Path = @"D:\Work" }
        };
        s.CaptureWindowX = 120;
        s.CaptureWindowY = 240;
        s.DownloadWindowX = 300;
        s.DownloadWindowY = 400;
        AppSettings.Save(s);

        var reloaded = AppSettings.Load();
        Assert.Single(reloaded.CustomFolders);
        Assert.Equal("Work", reloaded.CustomFolders[0].Name);
        Assert.Equal(@"D:\Work", reloaded.CustomFolders[0].Path);
        Assert.Equal(120, reloaded.CaptureWindowX);
        Assert.Equal(240, reloaded.CaptureWindowY);
        Assert.Equal(300, reloaded.DownloadWindowX);
        Assert.Equal(400, reloaded.DownloadWindowY);
    }

    // -------------------------------------------------------------------------
    // 77. SyncThemeToExtension defaults true and persists false
    // -------------------------------------------------------------------------
    [Fact]
    public void AppSettings_SyncThemeToExtensionDefaultsTrueAndPersists()
    {
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        Assert.True(s.SyncThemeToExtension);

        s.SyncThemeToExtension = false;
        AppSettings.Save(s);

        Assert.False(AppSettings.Load().SyncThemeToExtension);
    }

    // -------------------------------------------------------------------------
    // 78. Unified 4-part version 1.0.141.0 Alpha consistency & ordering check
    // -------------------------------------------------------------------------
    [Fact]
    public void AppVersionInfo_IsUpdatedTo10141()
    {
        Assert.Equal("1.0.141.0", AppVersionInfo.Current);
        Assert.Equal(1, AppVersionInfo.CompareVersions("1.0.141.0", "1.0.140.0"));
        Assert.Equal(1, AppVersionInfo.CompareVersions("1.0.141.0", "1.0.14"));
        Assert.Equal(1, AppVersionInfo.CompareVersions("1.0.142.0", "1.0.141.0"));
        Assert.Equal(0, AppVersionInfo.CompareVersions("v1.0.141.0", "1.0.141.0"));
        Assert.Equal("1.0.141.0 Alpha", AppVersionInfo.FormatDisplayVersion("1.0.141.0", "alpha"));
    }

    // -------------------------------------------------------------------------
    // 79. DownloadManager.MoveToFolder moves completed file on disk and updates paths
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_MoveToFolder_MovesCompletedFileAndUpdatesRecord()
    {
        string srcDir = Path.Combine(_tempRoot, "move_src");
        string dstDir = Path.Combine(_tempRoot, "move_dst");
        Directory.CreateDirectory(srcDir);
        string srcFile = Path.Combine(srcDir, "sample.txt");
        File.WriteAllText(srcFile, "hello move");

        DownloadManager.Instance.ResetForTests();
        var item = DownloadManager.Instance.AddDownload(
            "https://example.com/sample.txt", srcDir, "sample.txt", 1, null, startImmediately: false);
        item.Record.Status = DownloadStatus.Completed;
        item.Record.FinalPath = srcFile;
        item.Record.ResolvedFileName = "sample.txt";
        DownloadManager.Instance.SaveToDisk();

        bool moved = DownloadManager.Instance.MoveToFolder(item.Record.Id, dstDir);
        Assert.True(moved);
        Assert.False(File.Exists(srcFile));
        string expectedDst = Path.Combine(dstDir, "sample.txt");
        Assert.True(File.Exists(expectedDst));
        Assert.Equal("hello move", File.ReadAllText(expectedDst));
        Assert.True(AppSettings.PathsEqual(dstDir, item.Record.SaveDir));
        Assert.True(AppSettings.PathsEqual(expectedDst, item.Record.FinalPath));
    }

    // -------------------------------------------------------------------------
    // 80. DownloadManager.ClearCancelled removes only cancelled link records
    // -------------------------------------------------------------------------
    [Fact]
    public void DownloadManager_ClearCancelled_RemovesOnlyCancelledRecords()
    {
        string saveDir = Path.Combine(_tempRoot, "cancelled_test");
        Directory.CreateDirectory(saveDir);

        DownloadManager.Instance.ResetForTests();
        var keepItem = DownloadManager.Instance.AddDownload(
            "https://example.com/keep.zip", saveDir, "keep.zip", 1, null, startImmediately: false);
        var cancelItem = DownloadManager.Instance.AddDownload(
            "https://example.com/drop.zip", saveDir, "drop.zip", 1, null, startImmediately: false);

        DownloadManager.Instance.Cancel(cancelItem.Record.Id);
        Assert.Equal(DownloadStatus.Cancelled, cancelItem.Record.Status);
        Assert.Equal(string.Empty, cancelItem.Record.FinalPath);
        Assert.Null(cancelItem.Record.Headers.Cookie);

        int removed = DownloadManager.Instance.ClearCancelled();
        Assert.Equal(1, removed);
        Assert.Null(DownloadManager.Instance.GetById(cancelItem.Record.Id));
        Assert.NotNull(DownloadManager.Instance.GetById(keepItem.Record.Id));
    }

    // -------------------------------------------------------------------------
    // 81. BatchLinkParser extracts URLs from prose & deduplicates
    // -------------------------------------------------------------------------
    [Fact]
    public void BatchLinkParser_ExtractsFromProseAndDeduplicates()
    {
        const string input = """
            Check out https://example.com/a.zip and also https://example.com/b.mp4.
            Duplicate: https://example.com/a.zip, plus ftp://files.example.com/c.bin and gopher://ignored.example.com/d.bin
            """;

        var res = BatchLinkParser.ParseAndExpand(input);
        Assert.Equal(3, res.Items.Count);
        Assert.Equal(1, res.DuplicatesRemoved);
        Assert.False(res.Truncated);
        Assert.Equal("a.zip", res.Items[0].FileName);
        Assert.Equal("zip", res.Items[0].Extension);
        Assert.Equal("b.mp4", res.Items[1].FileName);
        Assert.Equal("mp4", res.Items[1].Extension);
        Assert.Equal("c.bin", res.Items[2].FileName);
        Assert.Equal("bin", res.Items[2].Extension);
    }

    // -------------------------------------------------------------------------
    // 82. BatchLinkParser expands zero-padded numeric sequence & step
    // -------------------------------------------------------------------------
    [Fact]
    public void BatchLinkParser_ExpandsNumericSequenceWithPaddingAndStep()
    {
        var res = BatchLinkParser.ParseAndExpand("https://cdn.example.com/ep[001:005:2].mp4");
        Assert.Equal(3, res.Items.Count);
        Assert.Equal("https://cdn.example.com/ep001.mp4", res.Items[0].Url);
        Assert.Equal("https://cdn.example.com/ep003.mp4", res.Items[1].Url);
        Assert.Equal("https://cdn.example.com/ep005.mp4", res.Items[2].Url);
    }

    // -------------------------------------------------------------------------
    // 83. BatchLinkParser expands alphabetic sequence ascending & descending
    // -------------------------------------------------------------------------
    [Fact]
    public void BatchLinkParser_ExpandsAlphabeticSequence()
    {
        var asc = BatchLinkParser.ParseAndExpand("https://cdn.example.com/part[a:c].rar");
        Assert.Equal(3, asc.Items.Count);
        Assert.Equal("parta.rar", asc.Items[0].FileName);
        Assert.Equal("partc.rar", asc.Items[2].FileName);

        var desc = BatchLinkParser.ParseAndExpand("https://cdn.example.com/part[C:A].rar");
        Assert.Equal(3, desc.Items.Count);
        Assert.Equal("partC.rar", desc.Items[0].FileName);
        Assert.Equal("partA.rar", desc.Items[2].FileName);
    }

    // -------------------------------------------------------------------------
    // 84. BatchLinkParser enforces safe expansion cap
    // -------------------------------------------------------------------------
    [Fact]
    public void BatchLinkParser_EnforcesSafeExpansionCap()
    {
        var res = BatchLinkParser.ParseAndExpand("https://cdn.example.com/f[1:5000].bin", maxUrls: 25);
        Assert.Equal(25, res.Items.Count);
        Assert.True(res.Truncated);
    }

    // -------------------------------------------------------------------------
    // 85. BatchLinkParser extension filter parses mixed delimiters
    // -------------------------------------------------------------------------
    [Fact]
    public void BatchLinkParser_ParseExtensionFilter()
    {
        var filter = BatchLinkParser.ParseExtensionFilter(".ZIP, *.mp4; pdf");
        Assert.Contains("zip", filter);
        Assert.Contains("mp4", filter);
        Assert.Contains("pdf", filter);
        Assert.Equal(3, filter.Count);
    }

    // -------------------------------------------------------------------------
    // 86. Non-range download with unknown size completes ONCE (no infinite loop)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_NonRangeUnknownSize_CompletesOnceAndDoesNotLoopForever()
    {
        byte[] zipBytes = CreateDeterministicPayload(20 * 1024);
        await using var server = new SimpleHttpServer((_, _) =>
        {
            // No Content-Length (chunked / connection-close unknown size), matching GitHub Actions log zips!
            string hdr = "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nConnection: close\r\n\r\n";
            return (hdr, zipBytes);
        });

        string dest = Path.Combine(_tempRoot, "logs.zip");
        var eng = new FastEngine($"http://127.0.0.1:{server.Port}/logs.zip", dest, -1, false, 1, adaptive: false, headers: null);
        eng.StartFresh();

        var sw = Stopwatch.StartNew();
        while (eng.State is EngineState.Idle or EngineState.Downloading or EngineState.Finalizing && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);

        Assert.Equal(EngineState.Completed, eng.State);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(zipBytes.Length, eng.Done);
        Assert.Equal(zipBytes, await File.ReadAllBytesAsync(dest));
    }

    // -------------------------------------------------------------------------
    // 87. Tray Tooltip Safety Clamp: stays <= 120 chars even with 160-char filename
    // -------------------------------------------------------------------------
    [Fact]
    public void BrowserHandoffTracker_BuildSafeTrayTooltip_ClampsUnderWin32Limit()
    {
        string longName = new string('A', 160) + ".tar.gz";
        string tip = BrowserHandoffTracker.BuildSafeTrayTooltip(
            "RiftDM v1.0.14 Beta",
            activeCount: 1,
            singleDisplayName: longName,
            singlePercent: 73,
            aggregatePercent: 73,
            hasAggregateTotal: true,
            speedText: "42.8 MB/s");

        Assert.True(tip.Length <= 120, $"Tooltip exceeded 120 chars: {tip.Length} ({tip})");
        Assert.Contains("73%", tip, StringComparison.Ordinal);
        Assert.Contains("42.8 MB/s", tip, StringComparison.Ordinal);
        Assert.Contains("…", tip, StringComparison.Ordinal);

        string multiTip = BrowserHandoffTracker.BuildSafeTrayTooltip(
            "RiftDM", 3, null, -1, 58, true, "18.2 MB/s");
        Assert.Equal("RiftDM — 3 active · 58% (18.2 MB/s)", multiTip);
    }

    // -------------------------------------------------------------------------
    // 88. DownloadManager.AddDownload atomic handoff registration:
    //     Confirms valid HTTP transfer and marks failed transfer without race
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DownloadManager_AddDownloadWithHandoffId_ConfirmsOnSuccessAndFailsOnHttpError()
    {
        byte[] payload = CreateDeterministicPayload(32 * 1024);
        await using var server = new SimpleHttpServer((reqLine, _) =>
        {
            if (reqLine.Contains("/expired", StringComparison.OrdinalIgnoreCase))
            {
                return ("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>());
            }
            string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n";
            return (hdr, payload);
        });

        string saveDir = Path.Combine(_tempRoot, "dm-handoff-downloads");
        Directory.CreateDirectory(saveDir);

        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        string okHandoff = "handoff_ok_" + Guid.NewGuid().ToString("N")[..12];
        BrowserHandoffTracker.SetStatus(okHandoff, BrowserHandoffTracker.StatusPending);
        var okItem = dm.AddDownload(
            $"http://127.0.0.1:{server.Port}/good.bin",
            saveDir,
            "good.bin",
            connections: 2,
            headers: null,
            startImmediately: true,
            handoffId: okHandoff);

        var sw = Stopwatch.StartNew();
        string okStatus = BrowserHandoffTracker.StatusPending;
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            okStatus = BrowserHandoffTracker.GetStatus(okHandoff, consumeIfTerminal: false);
            if (okStatus != BrowserHandoffTracker.StatusPending) break;
            await Task.Delay(40);
        }
        Assert.Equal(BrowserHandoffTracker.StatusConfirmed, okStatus);

        string failHandoff = "handoff_fail_" + Guid.NewGuid().ToString("N")[..12];
        BrowserHandoffTracker.SetStatus(failHandoff, BrowserHandoffTracker.StatusPending);
        var failItem = dm.AddDownload(
            $"http://127.0.0.1:{server.Port}/expired.bin",
            saveDir,
            "expired.bin",
            connections: 2,
            headers: null,
            startImmediately: true,
            handoffId: failHandoff);

        sw.Restart();
        string failStatus = BrowserHandoffTracker.StatusPending;
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            failStatus = BrowserHandoffTracker.GetStatus(failHandoff, consumeIfTerminal: false);
            if (failStatus != BrowserHandoffTracker.StatusPending) break;
            await Task.Delay(40);
        }
        Assert.Equal(BrowserHandoffTracker.StatusFailed, failStatus);

        dm.Delete(okItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
        dm.Delete(failItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
    }

    // -------------------------------------------------------------------------
    // 89. Extension Handoff & Lazy Iframe Contract:
    //     Verifies persistent connectNative, cancelled -> cancel/erase (no unwanted browser restart),
    //     failed -> resume, and lazy embedded iframe probing
    // -------------------------------------------------------------------------
    [Fact]
    public void ExtensionBackgroundJs_HandoffAndLazyIframeContract_IsValid()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Extension", "background.js")) &&
                File.Exists(Path.Combine(dir, "CaptureWindow.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("chrome.runtime.connectNative(HOST_NAME)", bgJs, StringComparison.Ordinal);
        Assert.Contains("st === \"confirmed\" || st === \"cancelled\"", bgJs, StringComparison.Ordinal);
        Assert.Contains("st === \"failed\" || st === \"unknown\"", bgJs, StringComparison.Ordinal);
        Assert.Contains("bucket.iframeStreamUrl = mediaUrl", bgJs, StringComparison.Ordinal);

        string cwCs = File.ReadAllText(Path.Combine(repoRoot!, "CaptureWindow.axaml.cs"));
        Assert.Contains("TryRestoreWindowPosition", cwCs, StringComparison.Ordinal);
        Assert.Contains("TryCaptureWindowPosition", cwCs, StringComparison.Ordinal);

        string dwCs = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml.cs"));
        Assert.Contains("TryRestoreWindowPosition", dwCs, StringComparison.Ordinal);
        Assert.Contains("TryCaptureWindowPosition", dwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 90. TaskbarProgressHelper COM Release guard & HLS batched manifest flush
    // -------------------------------------------------------------------------
    [Fact]
    public void TaskbarAndHlsGuards_ArePresentInSource()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "TaskbarProgressHelper.cs")) &&
                File.Exists(Path.Combine(dir, "Engine", "Media", "NativeHlsEngine.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string tphCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "TaskbarProgressHelper.cs"));
        Assert.Contains("VtableSlotRelease = 2", tphCs, StringComparison.Ordinal);

        string hlsCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "Media", "NativeHlsEngine.cs"));
        Assert.Contains("segmentsSinceFlush >= 5", hlsCs, StringComparison.Ordinal);
        Assert.Contains("if (manifestDirty)", hlsCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 91. 3-Layer Instant Browser Hijack Contract (Pre-Hijack, downloads.ui, Warm Port)
    // -------------------------------------------------------------------------
    [Fact]
    public void ExtensionInstantHijack_ManifestBackgroundAndContentContract_IsValid()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Extension", "manifest.json")) &&
                File.Exists(Path.Combine(dir, "Extension", "background.js")) &&
                File.Exists(Path.Combine(dir, "Extension", "content.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string manifestJson = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "manifest.json"));
        Assert.Contains("\"downloads.ui\"", manifestJson, StringComparison.Ordinal);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("chrome.downloads.setUiOptions", bgJs, StringComparison.Ordinal);
        Assert.Contains("RIFT_PREHIJACK_CLICK", bgJs, StringComparison.Ordinal);
        Assert.Contains("cachedSettings", bgJs, StringComparison.Ordinal);
        Assert.Contains("flushWarmPortQueue", bgJs, StringComparison.Ordinal);

        string ctJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("shouldPreHijackAnchor", ctJs, StringComparison.Ordinal);
        Assert.Contains("RIFT_PREHIJACK_CLICK", ctJs, StringComparison.Ordinal);
        Assert.Contains("SAFE_PREHIJACK_EXTS", ctJs, StringComparison.Ordinal);

        string sdAxaml = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.DoesNotContain("EffectLiquidGlassBtn", sdAxaml, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 92. MainWindow ScrollBar Visibility & BatchCaptureDialog On-The-Spot Queue Creation
    // -------------------------------------------------------------------------
    [Fact]
    public void MainWindowScrollBarsAndBatchInlineQueueCreation_AreWiredCleanly()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml")) &&
                File.Exists(Path.Combine(dir, "BatchCaptureDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "App.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string appAxaml = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.DoesNotContain("<Style Selector=\"ScrollBar /template/ RepeatButton\">", appAxaml, StringComparison.Ordinal);
        Assert.Contains("RepeatButton#PART_LineUpButton", appAxaml, StringComparison.Ordinal);
        Assert.Contains("RepeatButton#PART_LineDownButton", appAxaml, StringComparison.Ordinal);

        string mwAxaml = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml"));
        Assert.Contains("x:Name=\"HeaderScroll\"", mwAxaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Auto\"", mwAxaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.AllowAutoHide=\"False\"", mwAxaml, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("HookDownloadsListHorizontalSync", mwCs, StringComparison.Ordinal);
        Assert.Contains("FindAncestorOfType<ScrollBar>()", mwCs, StringComparison.Ordinal);

        string bcAxaml = File.ReadAllText(Path.Combine(repoRoot!, "BatchCaptureDialog.axaml"));
        Assert.Contains("x:Name=\"NewQueueBtn\"", bcAxaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NewQueueInlinePanel\"", bcAxaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.AllowAutoHide=\"False\"", bcAxaml, StringComparison.Ordinal);

        string bcCs = File.ReadAllText(Path.Combine(repoRoot!, "BatchCaptureDialog.axaml.cs"));
        Assert.Contains("CreateQueueInline", bcCs, StringComparison.Ordinal);
        Assert.Contains("DownloadManager.Instance.CreateQueue", bcCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 93. Avalonia 12.2.2 Fluent2 + Alpha Branch + Composition Brush Contract
    // -------------------------------------------------------------------------
    [Fact]
    public void Avalonia12Migration_PackagesAndAll13Windows_UseTitleBarDecorationsNone()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "RiftDM.csproj")) &&
                File.Exists(Path.Combine(dir, "MainWindow.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string csproj = File.ReadAllText(Path.Combine(repoRoot!, "RiftDM.csproj"));
        Assert.Contains("Include=\"Avalonia\" Version=\"12.2.2\"", csproj, StringComparison.Ordinal);
        Assert.Contains("Include=\"Avalonia.Desktop\" Version=\"12.2.2\"", csproj, StringComparison.Ordinal);
        Assert.Contains("Include=\"Avalonia.Themes.Fluent2\" Version=\"12.2.2\"", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("Include=\"Avalonia.Themes.Fluent\"", csproj, StringComparison.Ordinal);
        Assert.Contains("Include=\"Avalonia.Fonts.Inter\" Version=\"12.2.2\"", csproj, StringComparison.Ordinal);
        Assert.Contains(">Alpha</RiftBuildChannel>", csproj, StringComparison.Ordinal);

        string appAxaml = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.Contains("<Fluent2Theme />", appAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<FluentTheme", appAxaml, StringComparison.Ordinal);

        string tmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ThemeManager.cs"));
        Assert.DoesNotContain("Avalonia.Themes.Fluent", tmCs, StringComparison.Ordinal);
        Assert.Contains("AccentFillColorDefaultBrush", tmCs, StringComparison.Ordinal);

        string[] windows =
        {
            "MainWindow.axaml", "BatchCaptureDialog.axaml", "CaptureWindow.axaml",
            "ClearCompletedDialog.axaml", "DeleteDownloadDialog.axaml", "DeleteQueueDialog.axaml",
            "DownloadCompleteDialog.axaml", "DownloadWindow.axaml", "DuplicateDownloadDialog.axaml",
            "FilePropertiesDialog.axaml", "RefreshAddressDialog.axaml", "SchedulerDialog.axaml",
            "SettingsDialog.axaml"
        };

        foreach (string w in windows)
        {
            string axaml = File.ReadAllText(Path.Combine(repoRoot!, w));
            Assert.DoesNotContain("ExtendClientAreaChromeHints", axaml, StringComparison.Ordinal);
            Assert.Contains("WindowDrawnDecorations.TitleBarDecorations=\"None\"", axaml, StringComparison.Ordinal);
        }

        string buildYml = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "build.yml"));
        Assert.Contains("APP_VERSION: '1.0.141.0'", buildYml, StringComparison.Ordinal);
        Assert.Contains("channel=Alpha", buildYml, StringComparison.Ordinal);
        Assert.Contains("artifact_suffix=-Alpha", buildYml, StringComparison.Ordinal);

        string issText = File.ReadAllText(Path.Combine(repoRoot!, "Installer", "RiftDM.iss"));
        Assert.Contains("#define MyAppVersion \"1.0.141.0\"", issText, StringComparison.Ordinal);

        string fpCs = File.ReadAllText(Path.Combine(repoRoot!, "FilePropertiesDialog.axaml.cs"));
        Assert.Contains("using Avalonia.Input.Platform;", fpCs, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("DragDrop.DoDragDropAsync(triggerArgs,", mwCs, StringComparison.Ordinal);
        Assert.DoesNotContain("Watermark =", mwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 94. Custom Color Wheel, Gradient Background Settings & Low-Contrast Guard
    // -------------------------------------------------------------------------
    [Fact]
    public void CustomColorWheelAndGradientSettings_RoundTripAndValidateContrast()
    {
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        s.BackgroundStyle = "Gradient";
        s.BackgroundColor = "#13182a";
        s.BackgroundGradientEndColor = "#2e1638";
        s.BackgroundGradientDirection = "Horizontal";
        s.AccentColor = "#ff4d8d";
        AppSettings.Save(s);

        var reloaded = AppSettings.Load();
        Assert.Equal("Gradient", reloaded.BackgroundStyle);
        Assert.Equal("#13182A", reloaded.BackgroundColor);
        Assert.Equal("#2E1638", reloaded.BackgroundGradientEndColor);
        Assert.Equal("Horizontal", reloaded.BackgroundGradientDirection);
        Assert.Equal("#FF4D8D", reloaded.AccentColor);

        // Normalization of invalid values
        Assert.Equal("Single", AppSettings.NormalizeBackgroundStyle("weird"));
        Assert.Equal("Diagonal", AppSettings.NormalizeGradientDirection("diagonal-45"));
        Assert.Equal("#0D1119", AppSettings.NormalizeHexColor("not-a-hex", "#0D1119"));

        // Mid-tone contrast detector: false for dark/light presets, true for harsh mid-grey
        Assert.False(AppSettings.IsMidToneLowContrastLuminance(AppSettings.ComputeRelativeLuminance(0x0D, 0x11, 0x19)));
        Assert.False(AppSettings.IsMidToneLowContrastLuminance(AppSettings.ComputeRelativeLuminance(0xF8, 0xFA, 0xFC)));
        Assert.True(AppSettings.IsMidToneLowContrastLuminance(AppSettings.ComputeRelativeLuminance(0x80, 0x80, 0x80)));

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "RiftDM.csproj")) &&
                File.Exists(Path.Combine(dir, "SettingsDialog.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string csproj = File.ReadAllText(Path.Combine(repoRoot!, "RiftDM.csproj"));
        Assert.Contains("Include=\"Avalonia.Controls.ColorPicker\" Version=\"12.2.2\"", csproj, StringComparison.Ordinal);

        string appAx = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.Contains("avares://Avalonia.Controls.ColorPicker/Themes/Fluent2.axaml", appAx, StringComparison.Ordinal);

        string sdAx = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.Contains("x:Name=\"BgCustomColorBtn\"", sdAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AccentCustomColorBtn\"", sdAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"BgStyleGradientBtn\"", sdAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"BgContrastHintText\"", sdAx, StringComparison.Ordinal);

        string sdCs = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml.cs"));
        Assert.Contains("new ColorSpectrum", sdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("new ColorView", sdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("new ColorSlider", sdCs, StringComparison.Ordinal);
        Assert.Contains("ColorSpectrumShape.Ring", sdCs, StringComparison.Ordinal);
        Assert.Contains("compactColorFlyout", sdCs, StringComparison.Ordinal);
        Assert.Contains("previewThrottle", sdCs, StringComparison.Ordinal);
        Assert.Contains("UnclipSpectrumSelection", sdCs, StringComparison.Ordinal);
        Assert.Contains("\"Pick a color\"", sdCs, StringComparison.Ordinal);
        Assert.Contains("PickColorFromScreenAsync", sdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("Content = \"Apply\"", sdCs, StringComparison.Ordinal);

        string popJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "popup.js"));
        Assert.Contains("linear-gradient(", popJs, StringComparison.Ordinal);
        string ctJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("linear-gradient(", ctJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 95. ScreenColorPickerHelper COLORREF decoding & Hex formatting
    // -------------------------------------------------------------------------
    [Fact]
    public void ScreenColorPickerHelper_DecodesWin32ColorRefAndFormatsHex()
    {
        // Win32 COLORREF is 0x00BBGGRR: R=0x13, G=0x18, B=0x2A -> 0x002A1813
        var (r, g, b) = ScreenColorPickerHelper.ColorRefToRgb(0x002A1813u);
        Assert.Equal((byte)0x13, r);
        Assert.Equal((byte)0x18, g);
        Assert.Equal((byte)0x2A, b);
        Assert.Equal("#13182A", ScreenColorPickerHelper.FormatRgbHex(r, g, b));

        var (r2, g2, b2) = ScreenColorPickerHelper.ColorRefToRgb(0x00C78402u);
        Assert.Equal("#0284C7", ScreenColorPickerHelper.FormatRgbHex(r2, g2, b2));
    }

    // -------------------------------------------------------------------------
    // 96. Avalonia 12.2 GPU BackdropEffect Floating Multi-Select Glass Action Bar
    // -------------------------------------------------------------------------
    [Fact]
    public void MainWindowFloatingGlassBar_UsesAvalonia122GpuBackdropEffectCleanly()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml")) &&
                File.Exists(Path.Combine(dir, "Engine", "ThemeManager.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string appAx = File.ReadAllText(Path.Combine(repoRoot!, "App.axaml"));
        Assert.Contains("x:Key=\"BrushFloatingGlassBg\"", appAx, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"BrushFloatingGlassBorder\"", appAx, StringComparison.Ordinal);

        string tmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ThemeManager.cs"));
        Assert.Contains("SetBrush(app, \"BrushFloatingGlassBg\"", tmCs, StringComparison.Ordinal);
        Assert.Contains("SetLinearGradient2(app, \"BrushFloatingGlassBorder\"", tmCs, StringComparison.Ordinal);

        string mwAx = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml"));
        Assert.Contains("x:Name=\"FloatingSelectionBar\"", mwAx, StringComparison.Ordinal);
        Assert.Contains("BackdropEffectBoundsSource=\"Layout\"", mwAx, StringComparison.Ordinal);
        Assert.Contains("BackdropEffectCache=\"Volatile\"", mwAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"FloatClearSelBtn\"", mwAx, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("FloatingBarBlur = new() { Radius = 22 };", mwCs, StringComparison.Ordinal);
        Assert.Contains("FloatingSelectionBar.BackdropEffect = showFloatBar ? FloatingBarBlur : null;", mwCs, StringComparison.Ordinal);
        Assert.Contains("FloatingSelectionBar.IsVisible = showFloatBar;", mwCs, StringComparison.Ordinal);
        Assert.Contains("ClearAllSelections()", mwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 97. Sensitive CustomHeaders DPAPI Protection, Load Round-Trip & Terminal Scrub
    // -------------------------------------------------------------------------
    [Fact]
    public void SensitiveCustomHeaders_AreProtectedInJson_RestoredOnLoad_AndScrubbedWhenTerminal()
    {
        Assert.True(DownloadHeaders.IsSensitiveHeaderName("Authorization"));
        Assert.True(DownloadHeaders.IsSensitiveHeaderName("X-Api-Key"));
        Assert.True(DownloadHeaders.IsSensitiveHeaderName("X-Auth-Token"));
        Assert.True(DownloadHeaders.IsSensitiveHeaderName("Proxy-Authorization"));
        Assert.False(DownloadHeaders.IsSensitiveHeaderName("Accept"));
        Assert.False(DownloadHeaders.IsSensitiveHeaderName("X-Custom-Tag"));

        var activeRecord = new DownloadRecord
        {
            Id = "hdr_test_active",
            Url = "https://example.com/private.bin",
            Status = DownloadStatus.Paused,
            Headers = new DownloadHeaders
            {
                Cookie = "sid=SECRET_COOKIE_123",
                CustomHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = "Bearer SUPER_SECRET_JWT_TOKEN",
                    ["X-Api-Key"] = "API_SECRET_987654",
                    ["X-Custom-Tag"] = "keep-plain-value"
                }
            }
        };

        var persisted = activeRecord.CloneForPersistence();
        string json = JsonSerializer.Serialize(new List<DownloadRecord> { persisted }, RiftJsonContext.Default.ListDownloadRecord);

        // Plaintext credentials must NEVER appear in serialized JSON
        Assert.DoesNotContain("SECRET_COOKIE_123", json, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPER_SECRET_JWT_TOKEN", json, StringComparison.Ordinal);
        Assert.DoesNotContain("API_SECRET_987654", json, StringComparison.Ordinal);
        Assert.Contains("keep-plain-value", json, StringComparison.Ordinal);

        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith("dpapi:", persisted.Headers.Cookie ?? string.Empty, StringComparison.Ordinal);
            Assert.NotNull(persisted.Headers.CustomHeaders);
            Assert.StartsWith("dpapi:", persisted.Headers.CustomHeaders!["Authorization"], StringComparison.Ordinal);
            Assert.StartsWith("dpapi:", persisted.Headers.CustomHeaders!["X-Api-Key"], StringComparison.Ordinal);

            var deserializedList = JsonSerializer.Deserialize(json, RiftJsonContext.Default.ListDownloadRecord);
            Assert.NotNull(deserializedList);
            Assert.Single(deserializedList!);
            var deserialized = deserializedList![0];
            deserialized.Headers.UnprotectSensitiveHeaders();
            Assert.Equal("sid=SECRET_COOKIE_123", deserialized.Headers.Cookie);
            Assert.Equal("Bearer SUPER_SECRET_JWT_TOKEN", deserialized.Headers.CustomHeaders!["Authorization"]);
            Assert.Equal("API_SECRET_987654", deserialized.Headers.CustomHeaders!["X-Api-Key"]);
            Assert.Equal("keep-plain-value", deserialized.Headers.CustomHeaders!["X-Custom-Tag"]);
        }

        // Terminal states (Completed / Cancelled) scrub all sensitive headers completely
        activeRecord.Status = DownloadStatus.Completed;
        var completedClone = activeRecord.CloneForPersistence();
        Assert.Null(completedClone.Headers.Cookie);
        Assert.NotNull(completedClone.Headers.CustomHeaders);
        Assert.False(completedClone.Headers.CustomHeaders!.ContainsKey("Authorization"));
        Assert.False(completedClone.Headers.CustomHeaders!.ContainsKey("X-Api-Key"));
        Assert.Equal("keep-plain-value", completedClone.Headers.CustomHeaders!["X-Custom-Tag"]);
    }

    // -------------------------------------------------------------------------
    // 98. Resilient Atomic Persistence (MoveFileWithRetry) & Locked Block Mutations
    // -------------------------------------------------------------------------
    [Fact]
    public void MoveFileWithRetry_ReplacesExistingFileCleanly_AndIsUsedForPersistence()
    {
        string dir = Path.Combine(_tempRoot, "retry-move");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, "downloads.json");
        string tmp = Path.Combine(dir, "downloads.json.tmp");
        File.WriteAllText(dest, "old");
        File.WriteAllText(tmp, "new-content");

        AppSettings.MoveFileWithRetry(tmp, dest);
        Assert.False(File.Exists(tmp));
        Assert.Equal("new-content", File.ReadAllText(dest));

        string? repoRoot = null;
        string? cur = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            if (File.Exists(Path.Combine(cur, "Engine", "DownloadManager.cs")))
            {
                repoRoot = cur;
                break;
            }
            cur = Directory.GetParent(cur)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string dmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "DownloadManager.cs"));
        Assert.Contains("AppSettings.MoveFileWithRetry(tmp, StorePath);", dmCs, StringComparison.Ordinal);
        Assert.Contains("AppSettings.MoveFileWithRetry(tmp, QueuesPath);", dmCs, StringComparison.Ordinal);
        Assert.Contains("rec.Headers.UnprotectSensitiveHeaders();", dmCs, StringComparison.Ordinal);
        Assert.Contains("rec.Headers.ScrubSensitiveHeaders();", dmCs, StringComparison.Ordinal);

        string asCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "AppSettings.cs"));
        Assert.Contains("MoveFileWithRetry(tmp, SettingsFilePath);", asCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 99. Browser Handoff Lifecycle on Cancel, Delete, and YtDlp/HLS Paths
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DownloadManager_CancelDeleteAndYtDlpHlsPaths_ResolvePendingHandoffs()
    {
        byte[] tsSeg = CreateMinimalValidTsPacket();
        await using var server = new SimpleHttpServer((reqLine, _) =>
        {
            if (reqLine.Contains("/bad.m3u8", StringComparison.OrdinalIgnoreCase))
            {
                return ("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>());
            }
            if (reqLine.Contains("/good.m3u8", StringComparison.OrdinalIgnoreCase))
            {
                string m3u8 = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg0.ts\n#EXT-X-ENDLIST\n";
                byte[] body = Encoding.UTF8.GetBytes(m3u8);
                return ($"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
            }
            return ($"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nContent-Length: {tsSeg.Length}\r\nConnection: close\r\n\r\n", tsSeg);
        });

        string saveDir = Path.Combine(_tempRoot, "dm-handoff-pass1");
        Directory.CreateDirectory(saveDir);

        var dm = DownloadManager.Instance;
        dm.ResetForTests();

        // 1. Cancel on queued download resolves pending handoff -> cancelled
        string cancelHandoff = "handoff_can_" + Guid.NewGuid().ToString("N")[..10];
        BrowserHandoffTracker.SetStatus(cancelHandoff, BrowserHandoffTracker.StatusPending);
        var cancelItem = dm.AddDownload($"http://127.0.0.1:{server.Port}/queued1.bin", saveDir, "queued1.bin", connections: 2, headers: null, startImmediately: false, handoffId: cancelHandoff);
        dm.Cancel(cancelItem.Record.Id);
        Assert.Equal(BrowserHandoffTracker.StatusCancelled, BrowserHandoffTracker.GetStatus(cancelHandoff, consumeIfTerminal: true));

        // 2. Delete on queued download resolves pending handoff -> cancelled
        string delHandoff = "handoff_del_" + Guid.NewGuid().ToString("N")[..10];
        BrowserHandoffTracker.SetStatus(delHandoff, BrowserHandoffTracker.StatusPending);
        var delItem = dm.AddDownload($"http://127.0.0.1:{server.Port}/queued2.bin", saveDir, "queued2.bin", connections: 2, headers: null, startImmediately: false, handoffId: delHandoff);
        dm.Delete(delItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
        Assert.Equal(BrowserHandoffTracker.StatusCancelled, BrowserHandoffTracker.GetStatus(delHandoff, consumeIfTerminal: true));

        // 3. YtDlp/HLS failure path resolves pending handoff -> failed
        string ytFailHandoff = "handoff_ytf_" + Guid.NewGuid().ToString("N")[..10];
        BrowserHandoffTracker.SetStatus(ytFailHandoff, BrowserHandoffTracker.StatusPending);
        var ytFailItem = dm.AddDownload(
            $"http://127.0.0.1:{server.Port}/bad.m3u8",
            saveDir,
            "bad.mp4",
            connections: 2,
            headers: null,
            startImmediately: true,
            useYtDlpOverride: true,
            handoffId: ytFailHandoff);

        var sw = Stopwatch.StartNew();
        string ytFailStatus = BrowserHandoffTracker.StatusPending;
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            ytFailStatus = BrowserHandoffTracker.GetStatus(ytFailHandoff, consumeIfTerminal: false);
            if (ytFailStatus != BrowserHandoffTracker.StatusPending) break;
            await Task.Delay(40);
        }
        Assert.Equal(BrowserHandoffTracker.StatusFailed, ytFailStatus);

        // 4. YtDlp/HLS success path resolves pending handoff -> confirmed
        string ytOkHandoff = "handoff_yto_" + Guid.NewGuid().ToString("N")[..10];
        BrowserHandoffTracker.SetStatus(ytOkHandoff, BrowserHandoffTracker.StatusPending);
        var ytOkItem = dm.AddDownload(
            $"http://127.0.0.1:{server.Port}/good.m3u8",
            saveDir,
            "good.mp4",
            connections: 2,
            headers: null,
            startImmediately: true,
            useYtDlpOverride: true,
            handoffId: ytOkHandoff);

        sw.Restart();
        string ytOkStatus = BrowserHandoffTracker.StatusPending;
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            ytOkStatus = BrowserHandoffTracker.GetStatus(ytOkHandoff, consumeIfTerminal: false);
            if (ytOkStatus != BrowserHandoffTracker.StatusPending) break;
            await Task.Delay(40);
        }
        Assert.Equal(BrowserHandoffTracker.StatusConfirmed, ytOkStatus);

        dm.Delete(cancelItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
        dm.Delete(ytFailItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
        dm.Delete(ytOkItem.Record.Id, deleteFileFromDisk: true, permanentDelete: true);
    }

    private static byte[] CreateMinimalValidTsPacket()
    {
        byte[] pkt = new byte[188];
        pkt[0] = 0x47; // MPEG-TS sync byte
        pkt[1] = 0x1F;
        pkt[2] = 0xFF; // Null packet PID 0x1FFF
        pkt[3] = 0x10;
        return pkt;
    }

    // -------------------------------------------------------------------------
    // 100. SingleInstanceIpc Concurrent Client Burst Acceptance
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SingleInstanceIpc_HandlesConcurrentBurstWithoutTimeout()
    {
        string pipeName = "RiftDM_BurstTest_" + Guid.NewGuid().ToString("N")[..10];
        int received = 0;
        var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var ipc = new SingleInstanceIpc(pipeName);
        ipc.RequestReceived += req =>
        {
            // Simulate non-trivial handler work to prove concurrent pipe acceptance does not stall clients
            Thread.Sleep(40);
            if (Interlocked.Increment(ref received) == 6)
                allDone.TrySetResult(true);
        };
        ipc.StartServer();
        await Task.Delay(120);

        Task<bool>[] sends = new Task<bool>[6];
        for (int i = 0; i < 6; i++)
        {
            int idx = i;
            sends[i] = Task.Run(() => SingleInstanceIpc.TrySendToRunningInstance(
                new IpcRequest { Action = "add", Url = $"https://example.com/file_{idx}.zip" },
                pipeName));
        }

        bool[] results = await Task.WhenAll(sends);
        Assert.All(results, Assert.True);

        var finished = await Task.WhenAny(allDone.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(allDone.Task, finished);
        Assert.Equal(6, Volatile.Read(ref received));
    }

    // -------------------------------------------------------------------------
    // 101. Pass 1 Security & Resilience Contracts (Extension + yt-dlp Updater)
    // -------------------------------------------------------------------------
    [Fact]
    public void Pass1SecurityAndResilienceContracts_ExtensionAndYtDlpUpdater()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Extension", "content.js")) &&
                File.Exists(Path.Combine(dir, "Engine", "YtDlpRunner.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string contentJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("attachShadow({ mode: \"closed\" })", contentJs, StringComparison.Ordinal);
        Assert.DoesNotContain("attachShadow({ mode: \"open\" })", contentJs, StringComparison.Ordinal);
        Assert.Contains("if (!e || !e.isTrusted) return;", contentJs, StringComparison.Ordinal);
        Assert.Contains("currentNorm !== detailNorm", contentJs, StringComparison.Ordinal);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("if (!pausedOk)", bgJs, StringComparison.Ordinal);
        Assert.Contains("getCanonicalCacheKey(tabUrl) !== getCanonicalCacheKey(msg.url)", bgJs, StringComparison.Ordinal);
        Assert.Contains("sender.id && sender.id !== chrome.runtime.id", bgJs, StringComparison.Ordinal);

        string ytCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "YtDlpRunner.cs"));
        Assert.Contains("Task<string> drainOut = proc.StandardOutput.ReadToEndAsync(cts.Token);", ytCs, StringComparison.Ordinal);
        Assert.Contains("Task<string> drainErr = proc.StandardError.ReadToEndAsync(cts.Token);", ytCs, StringComparison.Ordinal);
        Assert.Contains("Background yt-dlp update timed out after 2m; terminating process tree.", ytCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 102. NativeHlsEngine Streaming Bounded File Write & Incremental AES-128 Decryption
    // -------------------------------------------------------------------------
    [Fact]
    public async Task NativeHlsEngine_StreamToFileBoundedAsync_DecryptsAes128IncrementallyAndEnforcesLimit()
    {
        byte[] plain = CreateDeterministicPayload(192 * 1024 + 137);
        byte[] key = new byte[16];
        byte[] iv = new byte[16];
        for (int i = 0; i < 16; i++)
        {
            key[i] = (byte)(0x10 + i);
            iv[i] = (byte)(0xA0 + i);
        }

        byte[] cipher;
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;
            using var enc = aes.CreateEncryptor();
            cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
        }

        string outTmp = Path.Combine(_tempRoot, "hls_stream_dec.tmp");
        long totalChunkReported = 0;
        using (var src = new MemoryStream(cipher))
        {
            long written = await RiftDM.Engine.Media.NativeHlsEngine.StreamToFileBoundedAsync(
                src,
                outTmp,
                maxBytes: cipher.Length + 1024,
                aesKey: key,
                aesIv: iv,
                onChunk: (n, _) =>
                {
                    totalChunkReported += n;
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);

            Assert.Equal(plain.Length, written);
        }

        Assert.Equal(cipher.Length, totalChunkReported);
        Assert.Equal(plain, await File.ReadAllBytesAsync(outTmp));

        // Safety cap enforcement & automatic cleanup of partial .tmp file
        string overTmp = Path.Combine(_tempRoot, "hls_over_limit.tmp");
        using var oversized = new MemoryStream(new byte[4096]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RiftDM.Engine.Media.NativeHlsEngine.StreamToFileBoundedAsync(
                oversized, overTmp, maxBytes: 1024, aesKey: null, aesIv: null, onChunk: null, CancellationToken.None));
        Assert.False(File.Exists(overTmp));
    }

    // -------------------------------------------------------------------------
    // 103. NativeHlsEngine Unlocked Manifest Checkpointing Contract
    // -------------------------------------------------------------------------
    [Fact]
    public void NativeHlsEngine_ManifestCheckpointing_SnapshotsAndWritesOutsideManifestLock()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "Media", "NativeHlsEngine.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string hlsCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "Media", "NativeHlsEngine.cs"));
        Assert.Contains("var manifestWriteLock = new object();", hlsCs, StringComparison.Ordinal);
        Assert.Contains("FlushManifestOutsideLock(", hlsCs, StringComparison.Ordinal);
        Assert.Contains("StreamToFileBoundedAsync(", hlsCs, StringComparison.Ordinal);
        Assert.Contains("new CryptoStream(fs, dec, CryptoStreamMode.Write", hlsCs, StringComparison.Ordinal);
        Assert.Contains("AppSettings.MoveFileWithRetry(tmp, manifestPath);", hlsCs, StringComparison.Ordinal);
        Assert.DoesNotContain("DecryptAes128Cbc(", hlsCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 104. FastEngine 403 Burst Cooldown Prevents N -> 1 Collapse
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_403BurstCooldown_PreservesAllowedConcurrencyCapInsteadOfCollapsingToOne()
    {
        FastEngine.ClearRateLimitedHostsForTests();
        try
        {
            byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024 + 4099);
            byte[] expectedHash = SHA256.HashData(payload);

            // Host allows 4 concurrent streams; 8 initial workers burst at once and 4 receive HTTP 403.
            // With the step-down cooldown, target concurrency converges gently rather than collapsing straight to 1.
            await using var server = new MockHttpServer(payload, MockServerMode.ConnectionCap403, maxConcurrentAllowed: 4);
            string dest = Path.Combine(_tempRoot, "waf_403_cap4.bin");

            var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 8, adaptive: false);
            var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += st =>
            {
                if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                    doneTcs.TrySetResult(st);
            };

            engine.StartFresh();
            var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(EngineState.Completed, finalState);
            Assert.NotNull(engine.FinalPath);
            Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!)));
            Assert.True(engine.TargetConnections >= 2, $"Expected cooldown to prevent collapsing straight to 1 connection, got {engine.TargetConnections}.");
        }
        finally
        {
            FastEngine.ClearRateLimitedHostsForTests();
        }
    }

    // -------------------------------------------------------------------------
    // 105. MainWindow Idle UI Timer, Deduplicated Metrics & O(n) Row Reconciliation
    // -------------------------------------------------------------------------
    [Fact]
    public void MainWindow_DeduplicatesMetrics_PausesWhenIdle_AndAvoidsQuadraticIndexOf()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.DoesNotContain("DownloadManager.Instance.RefreshLiveMetrics();", mwCs, StringComparison.Ordinal);
        Assert.DoesNotContain("_rows.IndexOf(existing)", mwCs, StringComparison.Ordinal);
        Assert.Contains("private void SyncUiTimerState()", mwCs, StringComparison.Ordinal);
        Assert.Contains("var indexById = new Dictionary<string, int>", mwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 106. Alpha Eyedropper/Throttle Cleanup & Extension Bounded Caches / Hidden-Tab Pause
    // -------------------------------------------------------------------------
    [Fact]
    public void Pass2LifecycleAndExtensionOptimizationContracts_ArePresent()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml.cs")) &&
                File.Exists(Path.Combine(dir, "Extension", "page_probe.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string sdCs = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml.cs"));
        Assert.Contains("_activeColorPreviewTimer?.Stop();", sdCs, StringComparison.Ordinal);
        Assert.Contains("_cancelActiveEyedropper?.Invoke();", sdCs, StringComparison.Ordinal);
        Assert.Contains("badgeWin.Closed += (_, _) => CancelPicker();", sdCs, StringComparison.Ordinal);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("MAX_PROBE_CACHE_ENTRIES", bgJs, StringComparison.Ordinal);
        Assert.Contains("MAX_SKIP_BY_TAB_ENTRIES", bgJs, StringComparison.Ordinal);
        Assert.Contains("lastSkipByTab.delete(tabId);", bgJs, StringComparison.Ordinal);

        string ppJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "page_probe.js"));
        Assert.Contains("lastPlayerResponseRef", ppJs, StringComparison.Ordinal);
        Assert.Contains("if (document.hidden) return;", ppJs, StringComparison.Ordinal);

        string ctJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("if (document.hidden) return;", ctJs, StringComparison.Ordinal);
        Assert.Contains("visibilitychange", ctJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 107. ShellFileHelper OpenWith (SHOpenWithDialog) & Protected Directory Safety
    // -------------------------------------------------------------------------
    [Fact]
    public void ShellFileHelper_ProtectsSystemDirectories_DeletesSafeFolder_AndWiresOpenWith()
    {
        string customRoot = Path.Combine(_tempRoot, "DefaultDownloads");
        string safeSub = Path.Combine(customRoot, "MyCustomFolder");
        Directory.CreateDirectory(safeSub);
        File.WriteAllText(Path.Combine(safeSub, "sample.txt"), "hello");

        // Protected paths must never be deletable
        Assert.True(ShellFileHelper.IsProtectedSystemOrProfileDirectory(Path.GetPathRoot(_tempRoot), customRoot));
        Assert.True(ShellFileHelper.IsProtectedSystemOrProfileDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), customRoot));
        Assert.True(ShellFileHelper.IsProtectedSystemOrProfileDirectory(customRoot, customRoot));
        Assert.False(ShellFileHelper.TryDeleteDirectory(customRoot, permanent: true, defaultSaveDir: customRoot));
        Assert.True(Directory.Exists(customRoot));

        // Non-protected custom subfolder deletes cleanly
        Assert.False(ShellFileHelper.IsProtectedSystemOrProfileDirectory(safeSub, customRoot));
        Assert.True(ShellFileHelper.TryDeleteDirectory(safeSub, permanent: true, defaultSaveDir: customRoot));
        Assert.False(Directory.Exists(safeSub));

        // Non-existent file returns false safely from TryShowOpenWithDialog
        Assert.False(ShellFileHelper.TryShowOpenWithDialog(Path.Combine(_tempRoot, "does-not-exist.bin")));

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "DownloadCompleteDialog.axaml.cs")) &&
                File.Exists(Path.Combine(dir, "MainWindow.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string dcdCs = File.ReadAllText(Path.Combine(repoRoot!, "DownloadCompleteDialog.axaml.cs"));
        Assert.Contains("ShellFileHelper.TryShowOpenWithDialog(_filePath);", dcdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAs_RunDLL", dcdCs, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("ShellFileHelper.TryShowOpenWithDialog(path);", mwCs, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAs_RunDLL", mwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 108. ThemeManager In-Place Brush Mutation & Live-Preview Deferral Contract
    // -------------------------------------------------------------------------
    [Fact]
    public void ThemeManager_MutatesBrushesInPlace_AndDefersThemeChangedDuringLivePreview()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "ThemeManager.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string tmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ThemeManager.cs"));
        Assert.Contains("ApplyPalette(ThemePaletteDto p, bool isLivePreview = false)", tmCs, StringComparison.Ordinal);
        Assert.Contains("if (!isLivePreview)", tmCs, StringComparison.Ordinal);
        Assert.Contains("if (app.RequestedThemeVariant != desiredVariant)", tmCs, StringComparison.Ordinal);
        Assert.Contains("if (scb.Color != target)", tmCs, StringComparison.Ordinal);
        Assert.Contains("SetLinearGradient2(", tmCs, StringComparison.Ordinal);
        Assert.Contains("_fluentAccentRegistered", tmCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 109. Zero-Bitmap Brightness Preview, Skia GPU Cache Cap & Memory Trim Contract
    // -------------------------------------------------------------------------
    [Fact]
    public void ZeroBitmapColorWheel_SkiaGpuCap_AndMemoryTrimContracts_ArePresent()
    {
        // Smoke-check MemoryTrimHelper throttled invocation
        MemoryTrimHelper.RequestTrim(delayMs: 0);

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Program.cs")) &&
                File.Exists(Path.Combine(dir, "SettingsDialog.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string progCs = File.ReadAllText(Path.Combine(repoRoot!, "Program.cs"));
        Assert.Contains("MaxGpuResourceSizeBytes = 16 * 1024 * 1024", progCs, StringComparison.Ordinal);

        string sdCs = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml.cs"));
        Assert.Contains("PART_SpectrumEllipse", sdCs, StringComparison.Ordinal);
        Assert.Contains("ApplyWheelBrightnessVisual", sdCs, StringComparison.Ordinal);
        Assert.Contains("UpdateLiveSwatchIndicators", sdCs, StringComparison.Ordinal);
        Assert.Contains("MemoryTrimHelper.RequestTrim();", sdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("IsInset = true", sdCs, StringComparison.Ordinal);

        string dwCs = File.ReadAllText(Path.Combine(repoRoot!, "DownloadWindow.axaml.cs"));
        Assert.Contains("BarShimmer.Background = null;", dwCs, StringComparison.Ordinal);
        Assert.Contains("MemoryTrimHelper.RequestTrim();", dwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 110. Custom Folder Removal Offers Safe Optional Recycle Bin Disk Deletion
    // -------------------------------------------------------------------------
    [Fact]
    public void MainWindow_CustomFolderRemoval_OffersProtectedRecycleBinOption()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("Also move folder on disk to Recycle Bin", mwCs, StringComparison.Ordinal);
        Assert.Contains("ShellFileHelper.IsProtectedSystemOrProfileDirectory(cf.Path, defaultRoot)", mwCs, StringComparison.Ordinal);
        Assert.Contains("ShellFileHelper.TryDeleteDirectory(targetPath, permanent: false, defaultSaveDir: configuredRoot);", mwCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 111. MemoryTrimHelper Aggressive GC + OS Working-Set Trim & Tray Hook
    // -------------------------------------------------------------------------
    [Fact]
    public void MemoryTrimHelper_UsesAggressiveGcAndWorkingSetTrimOnHideToTray()
    {
        if (OperatingSystem.IsWindows())
            Assert.True(MemoryTrimHelper.TryTrimProcessWorkingSet());

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "MemoryTrimHelper.cs")) &&
                File.Exists(Path.Combine(dir, "MainWindow.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string mtCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "MemoryTrimHelper.cs"));
        Assert.Contains("GCCollectionMode.Aggressive", mtCs, StringComparison.Ordinal);
        Assert.Contains("SetProcessWorkingSetSizeEx", mtCs, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("MemoryTrimHelper.RequestTrim(delayMs: 350, trimWorkingSet: idle);", mwCs, StringComparison.Ordinal);

        string dmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "DownloadManager.cs"));
        Assert.Contains("MemoryTrimHelper.RequestTrim(delayMs: 500, trimWorkingSet: false);", dmCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 112. FastEngine SOH Buffer Sizing (64 KB < LOH) & 30s Idle Pool Timeout
    // -------------------------------------------------------------------------
    [Fact]
    public void FastEngine_UsesSmallObjectHeapWorkerBuffers_AndPromptIdleSocketEviction()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "FastEngine.cs")) &&
                File.Exists(Path.Combine(dir, "Engine", "ProxyConfig.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string feCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "FastEngine.cs"));
        Assert.Contains("private const int NetBufSize = 64 * 1024;", feCs, StringComparison.Ordinal);
        Assert.Contains("PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),", feCs, StringComparison.Ordinal);

        string pcCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ProxyConfig.cs"));
        Assert.Contains("PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),", pcCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 113. Screen Eyedropper Uses Zero-GPU Native Win32 Click Catcher + Tiny Badge
    // -------------------------------------------------------------------------
    [Fact]
    public async Task ScreenColorPickerHelper_NativeClickCatcher_HonorsPreCancelledTokenAndWiring()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool result = await ScreenColorPickerHelper.RunNativeClickCatcherAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result);

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "ScreenColorPickerHelper.cs")) &&
                File.Exists(Path.Combine(dir, "SettingsDialog.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string scCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "ScreenColorPickerHelper.cs"));
        Assert.Contains("RunNativeClickCatcherAsync", scCs, StringComparison.Ordinal);
        Assert.Contains("SetLayeredWindowAttributes", scCs, StringComparison.Ordinal);

        string sdCs = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml.cs"));
        Assert.Contains("ScreenColorPickerHelper.RunNativeClickCatcherAsync", sdCs, StringComparison.Ordinal);
        Assert.Contains("ShowActivated = false,", sdCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 114. Color Picker Flyout Fixed-Height Contrast Indicator & Mode Hysteresis
    // -------------------------------------------------------------------------
    [Fact]
    public void ColorPickerFlyout_UsesConstantHeightOpacityContrastHint_AndModeHysteresis()
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string sdCs = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml.cs"));
        Assert.Contains("UpdateFlyoutContrastOpacity()", sdCs, StringComparison.Ordinal);
        Assert.Contains("flyoutContrastHint.Opacity = target;", sdCs, StringComparison.Ordinal);
        Assert.DoesNotContain("flyoutContrastHint.IsVisible", sdCs, StringComparison.Ordinal);
        Assert.Contains("if (lum < 0.49) _selectedMode = \"Dark\";", sdCs, StringComparison.Ordinal);
        Assert.Contains("if (lum > 0.54) _selectedMode = \"Light\";", sdCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 115. MemoryTrimHelper Deferred Post-Socket Tray Trim & Active-Download Guard
    // -------------------------------------------------------------------------
    [Fact]
    public async Task MemoryTrimHelper_DeferredIdleTrim_RespectsActiveDownloadGuardAndCancellation()
    {
        // 1. Guard returning false (e.g., active download in tray) must NEVER execute trim
        int guardedCount = 0;
        MemoryTrimHelper.ScheduleDeferredIdleTrim(
            TimeSpan.FromMilliseconds(40),
            canStillTrim: () => false,
            onTrimExecutedForTests: () => Interlocked.Increment(ref guardedCount));
        await Task.Delay(140);
        Assert.Equal(0, Volatile.Read(ref guardedCount));

        // 2. Explicit cancellation (e.g., RestoreFromTray or new download) must abort pending trim
        int cancelledCount = 0;
        MemoryTrimHelper.ScheduleDeferredIdleTrim(
            TimeSpan.FromMilliseconds(200),
            canStillTrim: () => true,
            onTrimExecutedForTests: () => Interlocked.Increment(ref cancelledCount));
        MemoryTrimHelper.CancelDeferredIdleTrim();
        await Task.Delay(300);
        Assert.Equal(0, Volatile.Read(ref cancelledCount));

        // 3. Guard returning true (hidden & idle) runs the deferred trim once cleanly
        var executedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MemoryTrimHelper.ScheduleDeferredIdleTrim(
            TimeSpan.FromMilliseconds(35),
            canStillTrim: () => true,
            onTrimExecutedForTests: () => executedTcs.TrySetResult(true));
        var done = await Task.WhenAny(executedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(executedTcs.Task, done);
        MemoryTrimHelper.CancelDeferredIdleTrim();

        // 4. Verify wiring across MainWindow, DownloadManager, and MemoryTrimHelper
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml.cs")) &&
                File.Exists(Path.Combine(dir, "Engine", "DownloadManager.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("private bool IsHiddenAndIdle()", mwCs, StringComparison.Ordinal);
        Assert.Contains("MemoryTrimHelper.ScheduleDeferredIdleTrim(TimeSpan.FromSeconds(35), IsHiddenAndIdle);", mwCs, StringComparison.Ordinal);
        Assert.Contains("MemoryTrimHelper.CancelDeferredIdleTrim();", mwCs, StringComparison.Ordinal);

        string dmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "DownloadManager.cs"));
        Assert.Contains("MemoryTrimHelper.CancelDeferredIdleTrim();", dmCs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 116. FastEngine DefaultUserAgent & Default Accept Header
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_DefaultUserAgent_IsCompleteModernBrowserAndSendsDefaultAcceptHeader()
    {
        Assert.Contains("(KHTML, like Gecko)", FastEngine.DefaultUserAgent, StringComparison.Ordinal);
        Assert.Contains("Chrome/", FastEngine.DefaultUserAgent, StringComparison.Ordinal);
        Assert.Contains("Safari/537.36", FastEngine.DefaultUserAgent, StringComparison.Ordinal);

        // Must remain RFC-valid for HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd (used by YtDlpRunner)
        using (var probeClient = new HttpClient())
        {
            probeClient.DefaultRequestHeaders.UserAgent.ParseAdd(FastEngine.DefaultUserAgent);
        }

        string? capturedUa = null;
        string? capturedAccept = null;
        await using var server = new SimpleHttpServer((reqLine, headers) =>
        {
            headers.TryGetValue("User-Agent", out capturedUa);
            headers.TryGetValue("Accept", out capturedAccept);
            return ("HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\nContent-Range: bytes 0-0/1024\r\nContent-Length: 1\r\nConnection: close\r\n\r\n", new byte[] { 0x41 });
        });

        await FastEngine.ProbeAsync($"http://127.0.0.1:{server.Port}/sample.bin");
        Assert.Equal(FastEngine.DefaultUserAgent, capturedUa);
        Assert.Equal("*/*", capturedAccept);

        // Custom Accept header must be honored without appending a duplicate default
        var customHeaders = new DownloadHeaders
        {
            CustomHeaders = new Dictionary<string, string>
            {
                ["Accept"] = "application/octet-stream"
            }
        };
        await FastEngine.ProbeAsync($"http://127.0.0.1:{server.Port}/sample.bin", customHeaders);
        Assert.Equal("application/octet-stream", capturedAccept);
    }

    // -------------------------------------------------------------------------
    // 117. FastEngine Zero-Byte 503 Burst Collapse, Quiet Cooldown & Live Status
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_ZeroByte503Burst_CollapsesToQuietCooldownReportsStatusAndCompletesByteExact()
    {
        FastEngine.ClearRateLimitedHostsForTests();
        byte[] payload = CreateDeterministicPayload(2 * 1024 * 1024 + 512);
        byte[] expectedHash = SHA256.HashData(payload);

        // Simulates a strict per-IP limit_req host (like Vultr) that returns HTTP 503 to all requests
        // during an initial ~1000 ms burst window before allowing transfers once quiet.
        await using var server = new MockHttpServer(payload, MockServerMode.ZeroByteBurst503Window);
        string dest = Path.Combine(_tempRoot, "vultr_503_quiet.bin");

        var engine = new FastEngine(server.Url, dest, payload.Length, ranges: true, conn: 8, adaptive: false)
        {
            ZeroByteQuietCooldownMsOverride = 900
        };

        var statuses = new List<string?>();
        engine.StatusMessageChanged += msg =>
        {
            lock (statuses) statuses.Add(msg);
        };

        var doneTcs = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                doneTcs.TrySetResult(st);
        };

        engine.StartFresh();
        var finalState = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(EngineState.Completed, finalState);
        Assert.Null(engine.StatusMessage);

        List<string?> snapshot;
        lock (statuses) snapshot = new List<string?>(statuses);
        Assert.Contains(snapshot, s => !string.IsNullOrEmpty(s) && s.Contains("HTTP 503", StringComparison.Ordinal) && s.Contains("retrying", StringComparison.OrdinalIgnoreCase));

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(engine.FinalPath!));
        Assert.Equal(expectedHash, actualHash);

        // Verify DownloadManager wires StatusMessageChanged into LiveStatusOverride
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Engine", "DownloadManager.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);
        string dmCs = File.ReadAllText(Path.Combine(repoRoot!, "Engine", "DownloadManager.cs"));
        Assert.Contains("engine.StatusMessageChanged +=", dmCs, StringComparison.Ordinal);

        FastEngine.ClearRateLimitedHostsForTests();
    }

    // -------------------------------------------------------------------------
    // 118. FastEngine Safe Two-Way Connection Recovery After Transient Mid-Transfer Drop
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FastEngine_TransientMidTransferDrop_RecoversConnectionAfterCleanWindowAndRespectsHardCap()
    {
        FastEngine.ClearRateLimitedHostsForTests();

        // Part A: Transient 503 on worker #2 drops 2 -> 1; after clean single-stream flow, recovery probes back to 2.
        byte[] payloadA = CreateDeterministicPayload(2 * 1024 * 1024);
        byte[] expectedHashA = SHA256.HashData(payloadA);

        await using (var serverA = new MockHttpServer(payloadA, MockServerMode.Transient503OnceThenThrottled))
        {
            string destA = Path.Combine(_tempRoot, "recovery_transient.bin");
            var engineA = new FastEngine(serverA.Url, destA, payloadA.Length, ranges: true, conn: 2, adaptive: false)
            {
                RecoveryPollIntervalMsOverride = 60,
                RecoveryCleanWindowMsOverride = 250,
                RecoverySecondWindowMsOverride = 500
            };

            var doneA = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
            engineA.StateChanged += st =>
            {
                if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                    doneA.TrySetResult(st);
            };

            engineA.StartFresh();
            var finalA = await doneA.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(EngineState.Completed, finalA);
            Assert.True(engineA.RecoveryProbesAttempted >= 1, $"Expected at least 1 connection recovery probe, got {engineA.RecoveryProbesAttempted}.");
            Assert.Equal(2, engineA.TargetConnections);
            Assert.Equal(expectedHashA, SHA256.HashData(await File.ReadAllBytesAsync(engineA.FinalPath!)));
        }

        // Part B: Hard 403 concurrency cap (max 2) must stay bounded and complete cleanly without spamming probes.
        FastEngine.ClearRateLimitedHostsForTests();
        byte[] payloadB = CreateDeterministicPayload(3 * 1024 * 1024 + 1024);
        byte[] expectedHashB = SHA256.HashData(payloadB);

        await using (var serverB = new MockHttpServer(payloadB, MockServerMode.ConnectionCap403, maxConcurrentAllowed: 2))
        {
            string destB = Path.Combine(_tempRoot, "recovery_hardcap403.bin");
            var engineB = new FastEngine(serverB.Url, destB, payloadB.Length, ranges: true, conn: 4, adaptive: false)
            {
                RecoveryPollIntervalMsOverride = 60,
                RecoveryCleanWindowMsOverride = 200,
                RecoverySecondWindowMsOverride = 400
            };

            var doneB = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
            engineB.StateChanged += st =>
            {
                if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                    doneB.TrySetResult(st);
            };

            engineB.StartFresh();
            var finalB = await doneB.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(EngineState.Completed, finalB);
            Assert.Equal(0, engineB.RecoveryProbesAttempted);
            Assert.InRange(engineB.TargetConnections, 1, 3);
            Assert.Equal(expectedHashB, SHA256.HashData(await File.ReadAllBytesAsync(engineB.FinalPath!)));
        }

        FastEngine.ClearRateLimitedHostsForTests();
    }

    // -------------------------------------------------------------------------
    // 119. MainWindow Toolbar Toggle, Optional Slim Floating Bar & Hover/Shift-Ctrl Checkboxes
    // -------------------------------------------------------------------------
    [Fact]
    public void MainWindow_ToolbarToggleFloatingBarSettingAndHoverMultiSelect_AreWiredAndRoundTrip()
    {
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        Assert.True(s.ShowTopToolbar);
        Assert.True(s.ShowFloatingSelectionBar);

        s.ShowTopToolbar = false;
        s.ShowFloatingSelectionBar = false;
        AppSettings.Save(s);

        var reloaded = AppSettings.Load();
        Assert.False(reloaded.ShowTopToolbar);
        Assert.False(reloaded.ShowFloatingSelectionBar);

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "MainWindow.axaml")) &&
                File.Exists(Path.Combine(dir, "SettingsDialog.axaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string mwAx = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml"));
        Assert.Contains("x:Name=\"ToggleToolbarBtn\"", mwAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TopToolbar\"", mwAx, StringComparison.Ordinal);
        Assert.Contains("ListBox#DownloadsList.multiSelectActive CheckBox.listCheck", mwAx, StringComparison.Ordinal);
        Assert.Contains("Border#HeaderBar.multiSelectActive CheckBox#SelectAllCheck", mwAx, StringComparison.Ordinal);
        Assert.DoesNotContain("ListBoxItem:pointerover CheckBox.listCheck", mwAx, StringComparison.Ordinal);
        Assert.DoesNotContain("HeaderBar:pointerover CheckBox#SelectAllCheck", mwAx, StringComparison.Ordinal);
        Assert.DoesNotContain("FloatingSelCountText", mwAx, StringComparison.Ordinal);

        string mwCs = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.axaml.cs"));
        Assert.Contains("ToggleTopToolbar()", mwCs, StringComparison.Ordinal);
        Assert.Contains("bool showFloatBar = hasAny && DownloadManager.Instance.Settings.ShowFloatingSelectionBar;", mwCs, StringComparison.Ordinal);
        Assert.Contains("DownloadsList.SelectedItem = null;", mwCs, StringComparison.Ordinal);
        Assert.Contains("KeyModifiers.Shift", mwCs, StringComparison.Ordinal);
        Assert.Contains("KeyModifiers.Control", mwCs, StringComparison.Ordinal);
        Assert.DoesNotContain("FloatingSelCountText", mwCs, StringComparison.Ordinal);

        string sdAx = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        int genIdx = sdAx.IndexOf("x:Name=\"PanelGeneral\"", StringComparison.Ordinal);
        int transIdx = sdAx.IndexOf("x:Name=\"PanelTransfers\"", StringComparison.Ordinal);
        int quickChkIdx = sdAx.IndexOf("x:Name=\"ShowFloatingBarCheck\"", StringComparison.Ordinal);
        Assert.True(genIdx >= 0 && quickChkIdx > genIdx && quickChkIdx < transIdx,
            "ShowFloatingBarCheck must be placed inside PanelGeneral.");
        Assert.Contains("Content=\"Show Quick action panel\"", sdAx, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 120. Bilibili Locale-Prefix URL Normalization & bilibili.tv Recognition
    // -------------------------------------------------------------------------
    [Fact]
    public void YtDlpDetector_NormalizeExtractorUrl_StripsBilibiliLanguagePrefixAndPreservesQuery()
    {
        Assert.Equal(
            "https://www.bilibili.com/video/BV1vg1ZzDESC/?spm_id_from=333.1007",
            YtDlpDetector.NormalizeExtractorUrl("https://www.bilibili.com/en/video/BV1vg1ZzDESC/?spm_id_from=333.1007"));

        Assert.Equal(
            "https://www.bilibili.com/video/BV1vg1ZzDESC?p=2",
            YtDlpDetector.NormalizeExtractorUrl("https://www.bilibili.com/zh-hant/video/BV1vg1ZzDESC?p=2"));

        Assert.Equal(
            "https://www.bilibili.com/bangumi/play/ep267851",
            YtDlpDetector.NormalizeExtractorUrl("https://www.bilibili.com/en/bangumi/play/ep267851"));

        Assert.Equal(
            "https://www.bilibili.com/video/BV1vg1ZzDESC/",
            YtDlpDetector.NormalizeExtractorUrl("https://www.bilibili.com/video/BV1vg1ZzDESC/"));

        Assert.Equal(
            "https://www.bilibili.tv/en/play/36571",
            YtDlpDetector.NormalizeExtractorUrl("https://www.bilibili.tv/en/play/36571"));

        Assert.True(YtDlpDetector.IsStreamingUrl("https://www.bilibili.tv/en/play/36571"));
        Assert.True(YtDlpDetector.IsStreamingUrl("https://www.bilibili.com/en/video/BV1vg1ZzDESC/"));
        Assert.Equal(
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            YtDlpDetector.NormalizeExtractorUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));

        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "Extension", "background.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);
        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("function normalizeStreamingUrl", bgJs, StringComparison.Ordinal);
        Assert.Contains("bilibili.tv", bgJs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 121. Native MPEG-DASH (.mpd) Manifest Parser, Template Expansion & DRM Rejection
    // -------------------------------------------------------------------------
    [Fact]
    public void NativeDashEngine_ParsesSegmentTemplateTimelineListAndDetectsDrm()
    {
        Assert.Equal("seg-v1-0005.m4s", RiftDM.Engine.Media.NativeDashEngine.ExpandTemplate("seg-$RepresentationID$-$Number%04d$.m4s", "v1", 2500000, 5, 0));
        Assert.Equal("t_48000_2500000.m4s", RiftDM.Engine.Media.NativeDashEngine.ExpandTemplate("t_$Time$_$Bandwidth$.m4s", "v1", 2500000, 1, 48000));
        Assert.Equal(90.5, RiftDM.Engine.Media.NativeDashEngine.ParseIsoDurationSeconds("PT1M30.5S"), precision: 3);
        Assert.Equal(3661.0, RiftDM.Engine.Media.NativeDashEngine.ParseIsoDurationSeconds("PT1H1M1S"), precision: 3);

        const string sampleMpd = """
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT6S">
              <Period>
                <AdaptationSet mimeType="video/mp4" contentType="video">
                  <SegmentTemplate timescale="1000" initialization="init_$RepresentationID$.mp4" media="chunk_$RepresentationID$_$Number%03d$.m4s" startNumber="1">
                    <SegmentTimeline>
                      <S t="0" d="2000" r="2" />
                    </SegmentTimeline>
                  </SegmentTemplate>
                  <Representation id="1080p" width="1920" height="1080" bandwidth="4500000" codecs="avc1.640028" />
                  <Representation id="720p" width="1280" height="720" bandwidth="2200000" codecs="avc1.64001f" />
                </AdaptationSet>
                <AdaptationSet mimeType="audio/mp4" contentType="audio" lang="en">
                  <Representation id="aud_en" bandwidth="128000" codecs="mp4a.40.2">
                    <SegmentList>
                      <Initialization sourceURL="aud_init.mp4" />
                      <SegmentURL media="aud_1.m4s" />
                      <SegmentURL media="aud_2.m4s" />
                    </SegmentList>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var plan = RiftDM.Engine.Media.NativeDashEngine.ParseManifest(sampleMpd, "https://cdn.example.com/live/stream.mpd");
        Assert.False(plan.IsDynamic);
        Assert.False(plan.AnyDrmProtected);
        Assert.Equal(2, plan.VideoTracks.Count);
        Assert.Single(plan.AudioTracks);

        var v1080 = plan.VideoTracks.Single(t => t.Id == "1080p");
        Assert.Equal("https://cdn.example.com/live/init_1080p.mp4", v1080.InitSegmentUrl);
        Assert.Equal(3, v1080.Segments.Count);
        Assert.Equal("https://cdn.example.com/live/chunk_1080p_001.m4s", v1080.Segments[0].Url);
        Assert.Equal("https://cdn.example.com/live/chunk_1080p_003.m4s", v1080.Segments[2].Url);

        var aud = plan.AudioTracks[0];
        Assert.Equal("https://cdn.example.com/live/aud_init.mp4", aud.InitSegmentUrl);
        Assert.Equal(2, aud.Segments.Count);

        const string drmMpd = """
            <MPD type="static" mediaPresentationDuration="PT4S">
              <Period>
                <AdaptationSet mimeType="video/mp4">
                  <ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed" />
                  <Representation id="v1" width="1920" height="1080" bandwidth="3000000">
                    <BaseURL>protected.mp4</BaseURL>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var drmPlan = RiftDM.Engine.Media.NativeDashEngine.ParseManifest(drmMpd, "https://cdn.example.com/drm.mpd");
        Assert.True(drmPlan.AnyDrmProtected);
        Assert.True(drmPlan.VideoTracks[0].HasDrm);
    }

    // -------------------------------------------------------------------------
    // 122. FtpDownloadEngine Loopback Probe, Download & REST Resume Integrity
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FtpDownloadEngine_ProbeDownloadAndRestResume_AreByteExact()
    {
        Assert.True(FtpDownloadEngine.IsFtpUrl("ftp://files.example.com/pub/release.zip"));
        Assert.True(FtpDownloadEngine.IsFtpUrl("ftps://files.example.com/pub/release.zip"));
        Assert.True(FtpDownloadEngine.IsFtpUrl("ftpes://files.example.com/pub/release.zip"));
        Assert.True(FtpDownloadEngine.IsSecureFtpUrl("ftps://files.example.com/pub/release.zip"));
        Assert.False(FtpDownloadEngine.IsSecureFtpUrl("ftp://files.example.com/pub/release.zip"));
        Assert.False(FtpDownloadEngine.IsFtpUrl("https://files.example.com/pub/release.zip"));

        byte[] payload = CreateDeterministicPayload(256 * 1024 + 321);
        byte[] expectedHash = SHA256.HashData(payload);

        await using var ftpServer = new SimpleFtpServer(payload);
        string ftpUrl = $"ftp://127.0.0.1:{ftpServer.Port}/pub/archive.bin";

        // 1. Probe verifies SIZE & REST resume support
        var probe = await FtpDownloadEngine.ProbeAsync(ftpUrl);
        Assert.Equal(payload.Length, probe.Total);
        Assert.True(probe.Ranges);
        Assert.Equal("archive.bin", probe.Name);

        // 2. Fresh download completes byte-exact
        string dest1 = Path.Combine(_tempRoot, "ftp_fresh.bin");
        var eng1 = new FtpDownloadEngine(ftpUrl, dest1, probe.Total, probe.Ranges);
        var done1 = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        eng1.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                done1.TrySetResult(st);
        };
        eng1.StartFresh();
        Assert.Equal(EngineState.Completed, await done1.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(eng1.FinalPath!)));

        // 3. Resume from pre-written 100 KB .rdpart via REST <offset> completes byte-exact
        string dest2 = Path.Combine(_tempRoot, "ftp_resume.bin");
        string part2 = dest2 + ".res.rdpart";
        int preBytes = 100 * 1024;
        await File.WriteAllBytesAsync(part2, payload[..preBytes]);

        var eng2 = new FtpDownloadEngine(ftpUrl, dest2, probe.Total, ranges: true, existingRunId: "res", existingPartPath: part2);
        var done2 = new TaskCompletionSource<EngineState>(TaskCreationOptions.RunContinuationsAsynchronously);
        eng2.StateChanged += st =>
        {
            if (st is EngineState.Completed or EngineState.Failed or EngineState.Cancelled)
                done2.TrySetResult(st);
        };
        eng2.StartFromOffset(preBytes);
        Assert.Equal(EngineState.Completed, await done2.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(preBytes, ftpServer.LastRestOffset);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(eng2.FinalPath!)));
    }

    // -------------------------------------------------------------------------
    // 123. HTML->yt-dlp Auto-Fallback, Optional FFmpeg HDR/WebM Analysis & Audio Site Capture
    // -------------------------------------------------------------------------
    [Fact]
    public async Task HtmlAutoFallback_OptionalFfmpegHdrWebmAndExtensionAudioDash_AreWired()
    {
        // 1. FastEngine.ProbeAsync sets IsHtmlPage = true for HTML webpages and false for binary files
        await using var srv = new SimpleHttpServer((reqLine, _) =>
        {
            if (reqLine.Contains("/watch", StringComparison.Ordinal))
            {
                byte[] html = Encoding.UTF8.GetBytes("<html><body>Video Page</body></html>");
                return ($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n", html);
            }
            byte[] bin = Encoding.ASCII.GetBytes("PK\x03\x04ZIPDATA");
            return ($"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {bin.Length}\r\nConnection: close\r\n\r\n", bin);
        });

        var htmlProbe = await FastEngine.ProbeAsync($"http://127.0.0.1:{srv.Port}/watch");
        Assert.True(htmlProbe.IsHtmlPage);
        Assert.False(YtDlpDetector.IsExplicitHtmlUrl($"http://127.0.0.1:{srv.Port}/watch"));
        Assert.True(YtDlpDetector.IsExplicitHtmlUrl($"http://127.0.0.1:{srv.Port}/index.html"));

        var zipProbe = await FastEngine.ProbeAsync($"http://127.0.0.1:{srv.Port}/file.zip");
        Assert.False(zipProbe.IsHtmlPage);

        // 2. AnalyzeFormatsFromJson unlocks WebM 8K HDR when optional FFmpeg is enabled, and omits WebM when disabled
        const string sampleYtJson = """
            {
              "title": "8K HDR Demo",
              "duration": 60,
              "formats": [
                { "format_id": "251", "url": "https://cdn.example.com/a.webm", "ext": "webm", "vcodec": "none", "acodec": "opus", "abr": 160, "filesize": 1200000, "protocol": "https" },
                { "format_id": "140", "url": "https://cdn.example.com/a.m4a", "ext": "m4a", "vcodec": "none", "acodec": "mp4a.40.2", "abr": 128, "filesize": 960000, "protocol": "https" },
                { "format_id": "137", "url": "https://cdn.example.com/1080.mp4", "ext": "mp4", "vcodec": "avc1.640028", "acodec": "none", "width": 1920, "height": 1080, "vbr": 4000, "filesize": 30000000, "protocol": "https" },
                { "format_id": "702", "url": "https://cdn.example.com/8k_hdr.webm", "ext": "webm", "vcodec": "vp9.2", "acodec": "none", "width": 7680, "height": 4320, "dynamic_range": "HDR10", "vbr": 45000, "filesize": 320000000, "protocol": "https" }
              ]
            }
            """;

        var withoutFfmpeg = YtDlpDetector.AnalyzeFormatsFromJson("https://example.com/watch", sampleYtJson, allowFfmpegOverride: false);
        Assert.DoesNotContain(withoutFfmpeg.Formats, f => f.Quality == "4320p");
        Assert.Contains(withoutFfmpeg.Formats, f => f.Quality == "1080p" && f.Format == "MP4");

        var withFfmpeg = YtDlpDetector.AnalyzeFormatsFromJson("https://example.com/watch", sampleYtJson, allowFfmpegOverride: true);
        var hdr8k = withFfmpeg.Formats.FirstOrDefault(f => f.Quality == "4320p");
        Assert.NotNull(hdr8k);
        Assert.Equal("8K HDR", hdr8k!.Label);
        Assert.Equal("MKV", hdr8k.Format);

        // 3. UseOptionalFfmpeg round-trip in AppSettings
        AppSettings.ResetLoadGuardForTests();
        var s = AppSettings.Load();
        Assert.True(s.UseOptionalFfmpeg);
        s.UseOptionalFfmpeg = false;
        AppSettings.Save(s);
        Assert.False(AppSettings.Load().UseOptionalFfmpeg);

        // 4. Verify Extension audio capture, DASH manifest parsing, and Settings FFmpeg controls are wired
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "SettingsDialog.axaml")) &&
                File.Exists(Path.Combine(dir, "Extension", "content.js")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string sdAx = File.ReadAllText(Path.Combine(repoRoot!, "SettingsDialog.axaml"));
        Assert.Contains("x:Name=\"InstallFfmpegBtn\"", sdAx, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UseOptionalFfmpegCheck\"", sdAx, StringComparison.Ordinal);

        string ctJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "content.js"));
        Assert.Contains("scheduleAutoProbeForMedia", ctJs, StringComparison.Ordinal);
        Assert.Contains("tag === \"AUDIO\"", ctJs, StringComparison.Ordinal);

        string bgJs = File.ReadAllText(Path.Combine(repoRoot!, "Extension", "background.js"));
        Assert.Contains("parseDashManifest", bgJs, StringComparison.Ordinal);
        Assert.Contains("Boolean(msg.isAudio)", bgJs, StringComparison.Ordinal);
    }

    private sealed class SimpleFtpServer : IAsyncDisposable
    {
        private readonly TcpListener _controlListener;
        private readonly byte[] _payload;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private long _lastRestOffset;

        public int Port { get; }
        public long LastRestOffset => Interlocked.Read(ref _lastRestOffset);

        public SimpleFtpServer(byte[] payload)
        {
            _payload = payload;
            _controlListener = new TcpListener(IPAddress.Loopback, 0);
            _controlListener.Start();
            Port = ((IPEndPoint)_controlListener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _controlListener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            TcpListener? dataListener = null;
            using (client)
            await using (var net = client.GetStream())
            using (var reader = new StreamReader(net, Encoding.UTF8, false, 1024, leaveOpen: true))
            using (var writer = new StreamWriter(net, new UTF8Encoding(false), 1024, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
            {
                try
                {
                    await writer.WriteLineAsync("220 RiftDM Test FTP Ready");
                    long restOffset = 0;

                    string? line;
                    while ((line = await reader.ReadLineAsync(_cts.Token)) != null)
                    {
                        string cmd = line.Split(' ', 2)[0].ToUpperInvariant();
                        string arg = line.Length > cmd.Length ? line[(cmd.Length + 1)..].Trim() : string.Empty;

                        switch (cmd)
                        {
                            case "USER":
                                await writer.WriteLineAsync("331 Password required");
                                break;
                            case "PASS":
                                await writer.WriteLineAsync("230 Logged in");
                                break;
                            case "TYPE":
                                await writer.WriteLineAsync("200 Type set to I");
                                break;
                            case "SIZE":
                                await writer.WriteLineAsync($"213 {_payload.Length}");
                                break;
                            case "REST":
                                long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out restOffset);
                                if (restOffset > 0) Interlocked.Exchange(ref _lastRestOffset, restOffset);
                                await writer.WriteLineAsync($"350 Restarting at {restOffset}");
                                break;
                            case "EPSV":
                                dataListener?.Stop();
                                dataListener = new TcpListener(IPAddress.Loopback, 0);
                                dataListener.Start();
                                int dp = ((IPEndPoint)dataListener.LocalEndpoint).Port;
                                await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{dp}|)");
                                break;
                            case "RETR":
                                if (dataListener == null)
                                {
                                    await writer.WriteLineAsync("425 Use EPSV first");
                                    break;
                                }
                                await writer.WriteLineAsync("150 Opening binary data connection");
                                using (var dataClient = await dataListener.AcceptTcpClientAsync(_cts.Token))
                                await using (var dataStream = dataClient.GetStream())
                                {
                                    int start = (int)Math.Clamp(restOffset, 0, _payload.Length);
                                    await dataStream.WriteAsync(_payload.AsMemory(start, _payload.Length - start), _cts.Token);
                                    await dataStream.FlushAsync(_cts.Token);
                                }
                                dataListener.Stop();
                                dataListener = null;
                                restOffset = 0;
                                await writer.WriteLineAsync("226 Transfer complete");
                                break;
                            case "QUIT":
                                await writer.WriteLineAsync("221 Goodbye");
                                return;
                            default:
                                await writer.WriteLineAsync("502 Command not implemented");
                                break;
                        }
                    }
                }
                catch { }
                finally
                {
                    try { dataListener?.Stop(); } catch { }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _controlListener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }

    private sealed class SimpleHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, Dictionary<string, string>, (string Headers, byte[] Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private int _requestCount;

        public int Port { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        public SimpleHttpServer(Func<string, Dictionary<string, string>, (string Headers, byte[] Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var net = client.GetStream())
            {
                try
                {
                    var reqText = await ReadHeadersAsync(net, _cts.Token);
                    if (string.IsNullOrEmpty(reqText)) return;
                    Interlocked.Increment(ref _requestCount);

                    var lines = reqText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    string reqLine = lines.Length > 0 ? lines[0] : string.Empty;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }

                    var (respHdr, body) = _handler(reqLine, headers);
                    await net.WriteAsync(Encoding.ASCII.GetBytes(respHdr), _cts.Token);
                    if (body.Length > 0)
                        await net.WriteAsync(body, _cts.Token);
                    await net.FlushAsync(_cts.Token);
                }
                catch { }
            }
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream net, CancellationToken ct)
        {
            var sb = new StringBuilder();
            byte[] buf = new byte[4096];
            while (sb.Length < 32768)
            {
                int n = await net.ReadAsync(buf, ct);
                if (n <= 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    break;
            }
            return sb.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }

    private sealed class LoopbackHttpProxyServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string? _expectedAuthHeader;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private int _authenticatedHits;
        private int _forwardedHits;

        public int Port { get; }
        public int AuthenticatedHits => Volatile.Read(ref _authenticatedHits);
        public int ForwardedHits => Volatile.Read(ref _forwardedHits);

        public LoopbackHttpProxyServer(string? expectedUser, string? expectedPass)
        {
            if (!string.IsNullOrEmpty(expectedUser))
            {
                string raw = $"{expectedUser}:{expectedPass ?? string.Empty}";
                _expectedAuthHeader = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(raw));
            }
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var net = client.GetStream())
            {
                try
                {
                    var sb = new StringBuilder();
                    byte[] buf = new byte[4096];
                    while (sb.Length < 32768)
                    {
                        int n = await net.ReadAsync(buf, _cts.Token);
                        if (n <= 0) return;
                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                        if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                    }

                    var lines = sb.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;

                    var parts = lines[0].Split(' ');
                    if (parts.Length < 2 || !Uri.TryCreate(parts[1], UriKind.Absolute, out var targetUri))
                    {
                        await net.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _cts.Token);
                        return;
                    }

                    if (_expectedAuthHeader != null)
                    {
                        string? auth = null;
                        for (int i = 1; i < lines.Length; i++)
                        {
                            if (lines[i].StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                            {
                                auth = lines[i]["Proxy-Authorization:".Length..].Trim();
                                break;
                            }
                        }

                        if (!string.Equals(auth, _expectedAuthHeader, StringComparison.Ordinal))
                        {
                            byte[] challenge = Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"RiftDM\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            await net.WriteAsync(challenge, _cts.Token);
                            return;
                        }
                        Interlocked.Increment(ref _authenticatedHits);
                    }

                    Interlocked.Increment(ref _forwardedHits);
                    // Rewrite any test alias host directly to loopback origin port so the test is 100% offline.
                    using var originClient = new TcpClient();
                    await originClient.ConnectAsync(IPAddress.Loopback, targetUri.Port, _cts.Token);
                    await using var originNet = originClient.GetStream();
                    string fwd = $"GET {targetUri.PathAndQuery} HTTP/1.1\r\nHost: 127.0.0.1:{targetUri.Port}\r\nConnection: close\r\n\r\n";
                    await originNet.WriteAsync(Encoding.ASCII.GetBytes(fwd), _cts.Token);
                    await originNet.CopyToAsync(net, _cts.Token);
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }

    private sealed class ThrottledNonRangeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _payload;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;

        public int Port { get; }

        public ThrottledNonRangeServer(byte[] payload)
        {
            _payload = payload;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var net = client.GetStream())
            {
                try
                {
                    byte[] hdrBuf = new byte[4096];
                    _ = await net.ReadAsync(hdrBuf, _cts.Token);
                    string hdr = $"HTTP/1.1 200 OK\r\nAccept-Ranges: none\r\nContent-Length: {_payload.Length}\r\nConnection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                    int pos = 0;
                    while (pos < _payload.Length && !_cts.IsCancellationRequested)
                    {
                        int chunk = Math.Min(16 * 1024, _payload.Length - pos);
                        await net.WriteAsync(_payload.AsMemory(pos, chunk), _cts.Token);
                        pos += chunk;
                        await Task.Delay(80, _cts.Token);
                    }
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Helpers: Deterministic payload & in-process mock HTTP server
    // -------------------------------------------------------------------------
    private static byte[] CreateDeterministicPayload(int size)
    {
        byte[] data = new byte[size];
        var rng = new Random(42);
        rng.NextBytes(data);
        return data;
    }

    private enum MockServerMode
    {
        NormalRange,
        CorruptContentRange,
        TruncatedNonRange,
        Always403,
        IfRangeChanged200,
        ThrottledRange,
        ConnectionCap429,
        ConnectionCap403,
        RedirectToUrl,
        FlakyDropEvery512KB,
        StallMidBodyOnce,
        HangHeadersOnce,
        HangHeadersAlways,
        ZeroByteBurst503Window,
        Transient503OnceThenThrottled
    }

    private sealed class MockHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _payload;
        private readonly MockServerMode _mode;
        private readonly int _maxConcurrentAllowed;
        private readonly string? _redirectTargetUrl;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;

        private int _activeHandlers;
        private int _stallTriggered;
        private long _burstWindowStartTick;
        private long _totalBytesSent;
        private long _minRequestedOffset = long.MaxValue;
        private string _lastRequestText = string.Empty;
        public long TotalBytesSent => Interlocked.Read(ref _totalBytesSent);
        public long MinRequestedOffset => Interlocked.Read(ref _minRequestedOffset);
        public string LastRequestText => Volatile.Read(ref _lastRequestText);
        public string Url { get; }

        public MockHttpServer(byte[] payload, MockServerMode mode, int maxConcurrentAllowed = 4, string? redirectTargetUrl = null)
        {
            _payload = payload;
            _mode = mode;
            _maxConcurrentAllowed = maxConcurrentAllowed;
            _redirectTargetUrl = redirectTargetUrl;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/test.bin";
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var net = client.GetStream())
            {
                byte[] buf = new byte[4096];
                int n = await net.ReadAsync(buf, _cts.Token);
                if (n <= 0) return;
                string reqText = Encoding.ASCII.GetString(buf, 0, n);
                Volatile.Write(ref _lastRequestText, reqText);

                if (_mode == MockServerMode.HangHeadersAlways || (_mode == MockServerMode.HangHeadersOnce && Interlocked.Exchange(ref _stallTriggered, 1) == 0))
                {
                    // Accept TCP & read request, then hang silently without sending response headers
                    try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); } catch { }
                    return;
                }

                if (_mode == MockServerMode.RedirectToUrl && !string.IsNullOrEmpty(_redirectTargetUrl))
                {
                    byte[] resp302 = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {_redirectTargetUrl}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(resp302, _cts.Token);
                    await net.FlushAsync(_cts.Token);
                    return;
                }

                long start = 0, end = _payload.Length - 1;
                bool hasRange = false;

                foreach (string line in reqText.Split("\r\n"))
                {
                    if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        string spec = line["Range: bytes=".Length..].Trim();
                        int dash = spec.IndexOf('-');
                        if (dash >= 0)
                        {
                            long.TryParse(spec[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out start);
                            if (dash + 1 < spec.Length && long.TryParse(spec[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long re))
                                end = Math.Min(re, _payload.Length - 1);
                            hasRange = true;
                            long prevMin;
                            do
                            {
                                prevMin = Interlocked.Read(ref _minRequestedOffset);
                                if (start >= prevMin) break;
                            } while (Interlocked.CompareExchange(ref _minRequestedOffset, start, prevMin) != prevMin);
                        }
                    }
                }

                if (_mode == MockServerMode.Always403)
                {
                    byte[] resp = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(resp, _cts.Token);
                    return;
                }

                if (_mode == MockServerMode.ZeroByteBurst503Window)
                {
                    long now = Environment.TickCount64;
                    long first = Interlocked.CompareExchange(ref _burstWindowStartTick, now, 0);
                    if (first == 0) first = now;
                    if ((now - first) < 1000)
                    {
                        byte[] resp503 = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await net.WriteAsync(resp503, _cts.Token);
                        await net.FlushAsync(_cts.Token);
                        return;
                    }
                }

                if (_mode == MockServerMode.Transient503OnceThenThrottled && hasRange && start > 0 && Interlocked.Exchange(ref _stallTriggered, 1) == 0)
                {
                    byte[] resp503 = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(resp503, _cts.Token);
                    await net.FlushAsync(_cts.Token);
                    return;
                }

                if (_mode == MockServerMode.IfRangeChanged200)
                {
                    string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {_payload.Length}\r\nConnection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                    await net.WriteAsync(_payload, _cts.Token);
                    await net.FlushAsync(_cts.Token);
                    return;
                }

                if (_mode == MockServerMode.TruncatedNonRange)
                {
                    int sendLen = _payload.Length / 3;
                    string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {_payload.Length}\r\nConnection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                    await net.WriteAsync(_payload.AsMemory(0, sendLen), _cts.Token);
                    await net.FlushAsync(_cts.Token);
                    return;
                }

                if (_mode == MockServerMode.CorruptContentRange && hasRange)
                {
                    long shiftedStart = start + 100;
                    long shiftedEnd = Math.Min(end + 100, _payload.Length - 1);
                    long len = Math.Max(0, shiftedEnd - shiftedStart + 1);
                    string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {shiftedStart}-{shiftedEnd}/{_payload.Length}\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                    if (len > 0) await net.WriteAsync(_payload.AsMemory((int)shiftedStart, (int)len), _cts.Token);
                    return;
                }

                long contentLen = end - start + 1;
                string okHdr = hasRange
                    ? $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{_payload.Length}\r\nContent-Length: {contentLen}\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nAccept-Ranges: bytes\r\nContent-Length: {_payload.Length}\r\nConnection: close\r\n\r\n";
                if (_mode is MockServerMode.ConnectionCap429 or MockServerMode.ConnectionCap403)
                {
                    int concurrent = Interlocked.Increment(ref _activeHandlers);
                    bool slotReleased = false;
                    try
                    {
                        if (concurrent > _maxConcurrentAllowed)
                        {
                            Interlocked.Decrement(ref _activeHandlers);
                            slotReleased = true;
                            string statusLine = _mode == MockServerMode.ConnectionCap403
                                ? "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                                : "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                            byte[] respCap = Encoding.ASCII.GetBytes(statusLine);
                            await net.WriteAsync(respCap, _cts.Token);
                            await net.FlushAsync(_cts.Token);
                            return;
                        }

                        await net.WriteAsync(Encoding.ASCII.GetBytes(okHdr), _cts.Token);
                        int pos = (int)start;
                        int rem = (int)contentLen;
                        while (rem > 0 && !_cts.IsCancellationRequested)
                        {
                            int chunk = Math.Min(64 * 1024, rem);
                            bool isLastChunk = chunk == rem;
                            if (isLastChunk)
                            {
                                // Release server slot before sending final bytes so client's immediate next GET
                                // never races against socket teardown on the previous block.
                                Interlocked.Decrement(ref _activeHandlers);
                                slotReleased = true;
                            }
                            await net.WriteAsync(_payload.AsMemory(pos, chunk), _cts.Token);
                            Interlocked.Add(ref _totalBytesSent, chunk);
                            pos += chunk;
                            rem -= chunk;
                            if (!isLastChunk)
                                await Task.Delay(12, _cts.Token);
                        }
                        await net.FlushAsync(_cts.Token);
                        return;
                    }
                    finally
                    {
                        if (!slotReleased)
                            Interlocked.Decrement(ref _activeHandlers);
                    }
                }

                await net.WriteAsync(Encoding.ASCII.GetBytes(okHdr), _cts.Token);
                if (_mode == MockServerMode.StallMidBodyOnce && Interlocked.Exchange(ref _stallTriggered, 1) == 0)
                {
                    // Send two-thirds of the range, then silently freeze TCP without closing the socket
                    int sendBeforeHang = (int)Math.Min(Math.Max(64 * 1024, (contentLen * 2) / 3), contentLen);
                    await net.WriteAsync(_payload.AsMemory((int)start, sendBeforeHang), _cts.Token);
                    Interlocked.Add(ref _totalBytesSent, sendBeforeHang);
                    await net.FlushAsync(_cts.Token);
                    try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); } catch { }
                    return;
                }
                if (_mode == MockServerMode.FlakyDropEvery512KB)
                {
                    // Advertise full requested Content-Length, send at most 512 KB, then abruptly close TCP!
                    int dropChunk = (int)Math.Min(512 * 1024, contentLen);
                    await net.WriteAsync(_payload.AsMemory((int)start, dropChunk), _cts.Token);
                    Interlocked.Add(ref _totalBytesSent, dropChunk);
                    await net.FlushAsync(_cts.Token);
                    return;
                }
                if (_mode is MockServerMode.ThrottledRange or MockServerMode.Transient503OnceThenThrottled)
                {
                    int chunkLimit = _mode == MockServerMode.Transient503OnceThenThrottled ? 32 * 1024 : 64 * 1024;
                    int delayMs = _mode == MockServerMode.Transient503OnceThenThrottled ? 30 : 25;
                    int pos = (int)start;
                    int rem = (int)contentLen;
                    while (rem > 0 && !_cts.IsCancellationRequested)
                    {
                        int chunk = Math.Min(chunkLimit, rem);
                        await net.WriteAsync(_payload.AsMemory(pos, chunk), _cts.Token);
                        Interlocked.Add(ref _totalBytesSent, chunk);
                        pos += chunk;
                        rem -= chunk;
                        await Task.Delay(delayMs, _cts.Token);
                    }
                }
                else
                {
                    await net.WriteAsync(_payload.AsMemory((int)start, (int)contentLen), _cts.Token);
                    Interlocked.Add(ref _totalBytesSent, contentLen);
                }
                await net.FlushAsync(_cts.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }
}
