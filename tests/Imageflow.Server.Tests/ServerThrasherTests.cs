using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Imageflow.Fluent;
using Imageflow.Server.HybridCache;
using Imageflow.Server.Storage.RemoteReader;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Imageflow.Server.Tests;

/// <summary>
/// High-concurrency end-to-end thrasher tests for the refactored routing/caching/imaging server pipeline,
/// targeting past production bug classes:
/// - CacheEngine / BlobTaskItem / BlobWrapper upload-queue disposal races under hot-key stampedes
/// - HybridCache eviction + Shard concurrency + disk self-healing + WriteLog recovery across restarts
/// - Multi-dependency watermark fan-out (ImagingPromise) + mid-flight client cancellations
/// - RemoteReader & DomainProxy chaos: concurrent redirects, blocked SSRF hops, TCP resets, MaxInputBytes (413)
/// - Cross-request cache corruption (Content-Type + magic bytes + native decoded width checks)
///
/// Set THRASH_MULTIPLIER=10 (or higher) locally for extended soak runs.
/// </summary>
public class ServerThrasherTests(ITestOutputHelper outputHelper)
{
    private static int Multiplier
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("THRASH_MULTIPLIER");
            return int.TryParse(raw, out var n) && n > 1 ? Math.Min(n, 50) : 1;
        }
    }

    private TempContentRoot CreateContentRoot() =>
        new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg")
            .AddResource("images/logo.png", "TestFiles.imazen_400.png");

    /// <summary>
    /// Captures Error/Critical logs and unexpected fatal exceptions (like ObjectDisposedException,
    /// SemaphoreFullException, NullReferenceException) even from background upload/eviction tasks.
    /// </summary>
    private sealed class ErrorCapturingLoggerProvider(Func<LogLevel, string, Exception?, bool>? isAllowed = null) : ILoggerProvider
    {
        public ConcurrentBag<string> UnexpectedErrors { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, UnexpectedErrors, isAllowed);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentBag<string> errors, Func<LogLevel, string, Exception?, bool>? isAllowed) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                var fatalEx = exception is ObjectDisposedException or SemaphoreFullException or NullReferenceException;
                if (!fatalEx && logLevel < LogLevel.Error) return;
                if (isAllowed != null && isAllowed(logLevel, message, exception)) return;
                errors.Add($"[{logLevel}] {category}: {message} | {exception?.GetType().Name}: {exception?.Message}");
            }
        }
    }

    private static HybridCacheOptions CreateTightEvictionCacheOptions(string cacheDir) =>
        new HybridCacheOptions(cacheDir)
        {
            // ~9 MiB is reserved for empty directory entries; 12 MiB leaves ~3 MiB usable (~1.5 MiB/shard)
            // so 20 concurrent writes fit in flight while multi-megabyte workloads still force continuous eviction.
            CacheSizeLimitInBytes = 12L * 1024 * 1024,
            MinCleanupBytes = 32 * 1024,
            MinAgeToDelete = TimeSpan.FromMilliseconds(1),
            DatabaseShards = 2,
        };

    private static void AssertValidImagePayload(byte[] bytes, string? mediaType, string requestUrl)
    {
        Assert.True(bytes.Length >= 12, $"Empty/truncated image for {requestUrl}");
        switch (mediaType)
        {
            case "image/jpeg":
                Assert.True(bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
                    $"Invalid JPEG magic for {requestUrl}");
                break;
            case "image/png":
                Assert.True(bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
                    $"Invalid PNG magic for {requestUrl}");
                break;
            case "image/webp":
                Assert.True(
                    bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
                    bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
                    $"Invalid WebP magic for {requestUrl}");
                break;
            case "image/gif":
                Assert.True(bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8',
                    $"Invalid GIF magic for {requestUrl}");
                break;
            default:
                throw new Xunit.Sdk.XunitException($"Unexpected Content-Type '{mediaType}' for {requestUrl}");
        }
    }

    [Fact]
    public async Task EndToEnd_UploadQueueBlobLifetimeAndCacheEviction_Thrash()
    {
        using var contentRoot = CreateContentRoot();
        var diskCacheDir = Path.Combine(contentRoot.PhysicalPath, "hybridcache");
        using var logCapture = new ErrorCapturingLoggerProvider((lvl, msg, ex) =>
            // Expected during intentional 400/404 test requests or Windows locked-file .moving_ handoff
            msg.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("moving", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("comma-separated", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Eviction failed", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Failed to evict", StringComparison.OrdinalIgnoreCase));

        using var host = await new HostBuilder()
            .ConfigureLogging(lb => lb.AddProvider(logCapture))
            .ConfigureServices(services =>
            {
                services.AddXunitLoggingDefaults(outputHelper);
                services.AddImageflowHybridCache(CreateTightEvictionCacheOptions(diskCacheDir));
                services.ConfigureImageflowMiddleware(new ImageflowMiddlewareOptions()
                    .SetMapWebRoot(false)
                    .SetAllowCaching(true)
                    .SetAllowDiskCaching(true)
                    .SetMaxInputBytes(2 * 1024 * 1024)
                    .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images"))
                    .AddWatermark(new NamedWatermark("imazen", "/logo.png", new WatermarkOptions())));
            })
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.Configure(app => app.UseImageflow());
            })
            .StartAsync(TestContext.Current.CancellationToken);

        using var client = host.GetTestClient();

        var formats = new[] { ("jpg", "image/jpeg"), ("png", "image/png"), ("webp", "image/webp"), ("gif", "image/gif") };
        var longRef = Uri.EscapeDataString("https://ref.example.com/" + new string('r', 1200) + "?tags=" + string.Join(",", Enumerable.Range(1, 30)));
        var excessiveCrop = string.Join(",", Enumerable.Repeat("1", 25));

        // 64 variants including larger PNGs (~40-80 KB each) so total output exceeds the ~1 MiB usable space
        // in the 10 MiB HybridCache and guarantees real eviction + UploadQueue churn during the run.
        var validCatalog = new List<(string Url, string ExpectedMime, int ExpectedWidth)>();
        for (var i = 0; i < 64; i++)
        {
            var isHeavyPng = i % 3 == 0;
            var w = isHeavyPng ? 180 + (i % 12) * 8 : 24 + (i % 15) * 6;
            var (ext, mime) = isHeavyPng ? ("png", "image/png") : formats[i % formats.Length];
            var scale = isHeavyPng ? "&scale=both" : "";
            var wm = i % 4 == 0 ? "&watermark=imazen" : "";
            var extra = i % 7 == 0 ? $"&ref={longRef}" : "";
            validCatalog.Add(($"/fire.jpg?w={w}&format={ext}{scale}{wm}{extra}", mime, w));
        }

        var workers = 20;
        var opsPerWorker = 20 * Multiplier;
        var errors = new ConcurrentBag<string>();
        var etags = new ConcurrentDictionary<string, EntityTagHeaderValue>();
        var okCount = 0;
        var verifiedDimensions = 0;
        long totalImageBytesServed = 0;

        // First wave: stampede the exact same 3 hot watermarked URLs simultaneously to stress UploadQueue + TryForkReference
        var stampedeTasks = Enumerable.Range(0, 24).Select(async i =>
        {
            var item = validCatalog[i % 3];
            using var resp = await client.GetAsync(item.Url, TestContext.Current.CancellationToken);
            if (resp.StatusCode != HttpStatusCode.OK)
                errors.Add($"Hot stampede got {(int)resp.StatusCode} for {item.Url}");
            else
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                AssertValidImagePayload(bytes, resp.Content.Headers.ContentType?.MediaType, item.Url);
            }
        }).ToArray();
        await Task.WhenAll(stampedeTasks);

        // Second wave: sustained Zipfian read/write/eviction/watermark/error storm
        var tasks = Enumerable.Range(0, workers).Select(workerId => Task.Run(async () =>
        {
            var rng = new Random(1000 + workerId);
            for (var step = 0; step < opsPerWorker; step++)
            {
                var roll = rng.Next(100);
                if (roll < 5)
                {
                    using var resp = await client.GetAsync($"/missing_{step % 5}.jpg?w=32", TestContext.Current.CancellationToken);
                    if (resp.StatusCode != HttpStatusCode.NotFound)
                        errors.Add($"Expected 404, got {(int)resp.StatusCode}");
                }
                else if (roll < 10)
                {
                    using var resp = await client.GetAsync($"/fire.jpg?w=32&crop={excessiveCrop}", TestContext.Current.CancellationToken);
                    if (resp.StatusCode != HttpStatusCode.BadRequest)
                        errors.Add($"Expected 400 for excessive crop list, got {(int)resp.StatusCode}");
                }
                else
                {
                    var idx = rng.Next(100) < 60 ? rng.Next(6) : rng.Next(validCatalog.Count);
                    var item = validCatalog[idx];

                    using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                    if (roll >= 85 && etags.TryGetValue(item.Url, out var tag))
                        req.Headers.IfNoneMatch.Add(tag);

                    using var resp = await client.SendAsync(req, TestContext.Current.CancellationToken);
                    if (resp.StatusCode == HttpStatusCode.NotModified)
                        continue;

                    if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        errors.Add($"Expected 200 for {item.Url}, got {(int)resp.StatusCode}");
                        continue;
                    }

                    var mime = resp.Content.Headers.ContentType?.MediaType;
                    if (mime != item.ExpectedMime)
                    {
                        errors.Add($"MIME mismatch for {item.Url}: expected {item.ExpectedMime}, got {mime}");
                        continue;
                    }

                    var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                    AssertValidImagePayload(bytes, mime, item.Url);
                    Interlocked.Add(ref totalImageBytesServed, bytes.Length);

                    if (resp.Headers.ETag != null)
                        etags[item.Url] = resp.Headers.ETag;

                    if ((step + workerId) % 12 == 0)
                    {
                        var info = await ImageJob.GetImageInfoAsync(
                            MemorySource.Borrow(bytes, MemoryLifetimePromise.MemoryValidUntilAfterJobDisposed),
                            SourceLifetime.NowOwnedAndDisposedByTask,
                            TestContext.Current.CancellationToken);
                        if (info.ImageWidth != item.ExpectedWidth)
                            errors.Add($"Width mismatch for {item.Url}: expected {item.ExpectedWidth}, got {info.ImageWidth}");
                        Interlocked.Increment(ref verifiedDimensions);
                    }

                    Interlocked.Increment(ref okCount);
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(tasks);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(stopCts.Token);

        var dbDir = Path.Combine(diskCacheDir, "db");
        var cachedBlobBytes = Directory.Exists(diskCacheDir)
            ? Directory.GetFiles(diskCacheDir, "*", SearchOption.AllDirectories)
                .Where(f => !f.StartsWith(dbDir, StringComparison.OrdinalIgnoreCase))
                .Sum(f => new FileInfo(f).Length)
            : 0L;

        Assert.Empty(errors);
        Assert.Empty(logCapture.UnexpectedErrors);
        Assert.True(okCount > 150, $"Expected >150 successful image responses, got {okCount}");
        Assert.True(totalImageBytesServed > 2L * 1024 * 1024, $"Expected >2 MiB served to guarantee eviction pressure, got {totalImageBytesServed}");
        Assert.True(cachedBlobBytes <= 6L * 1024 * 1024, $"Disk cache blobs exceeded expected eviction bound: {cachedBlobBytes} bytes");
        Assert.True(verifiedDimensions > 0);
    }

    [Fact]
    public async Task EndToEnd_ClientCancellationAndWatermarkStampede_NoPoisonedCacheOrDeadlocks()
    {
        using var contentRoot = CreateContentRoot();
        var diskCacheDir = Path.Combine(contentRoot.PhysicalPath, "hybridcache-cancel");

        using var host = await new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddXunitLoggingDefaults(outputHelper);
                services.AddImageflowHybridCache(CreateTightEvictionCacheOptions(diskCacheDir));
                services.ConfigureImageflowMiddleware(new ImageflowMiddlewareOptions()
                    .SetMapWebRoot(false)
                    .SetAllowCaching(true)
                    .SetAllowDiskCaching(true)
                    .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images"))
                    .AddWatermark(new NamedWatermark("imazen", "/logo.png", new WatermarkOptions()))
                    .AddWatermark(new NamedWatermark("broken", "/missing_watermark.png", new WatermarkOptions())));
            })
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.Configure(app => app.UseImageflow());
            })
            .StartAsync(TestContext.Current.CancellationToken);

        using var client = host.GetTestClient();

        var urls = Enumerable.Range(1, 10)
            .Select(i => (Url: $"/fire.jpg?w={20 + i * 8}&format={(i % 2 == 0 ? "webp" : "jpg")}&watermark=imazen",
                          Mime: i % 2 == 0 ? "image/webp" : "image/jpeg",
                          Width: 20 + i * 8))
            .ToArray();

        var errors = new ConcurrentBag<string>();
        var workers = 16;
        var opsPerWorker = 10 * Multiplier;

        var tasks = Enumerable.Range(0, workers).Select(workerId => Task.Run(async () =>
        {
            var rng = new Random(2000 + workerId);
            for (var step = 0; step < opsPerWorker; step++)
            {
                if (step % 9 == 0)
                {
                    // Multi-dependency failure cleanup path (broken watermark -> 404, must dispose primary blob cleanly)
                    using var resp = await client.GetAsync("/fire.jpg?w=32&watermark=broken", TestContext.Current.CancellationToken);
                    if (resp.StatusCode != HttpStatusCode.NotFound)
                        errors.Add($"Broken watermark expected 404, got {(int)resp.StatusCode}");
                    continue;
                }

                var item = urls[rng.Next(urls.Length)];
                var shouldCancel = workerId % 2 == 0;

                if (shouldCancel)
                {
                    using var cts = new CancellationTokenSource(rng.Next(1, 20));
                    try
                    {
                        using var resp = await client.GetAsync(item.Url, cts.Token);
                        if (resp.StatusCode == HttpStatusCode.OK)
                        {
                            var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                            AssertValidImagePayload(bytes, resp.Content.Headers.ContentType?.MediaType, item.Url);
                        }
                        else if ((int)resp.StatusCode >= 500)
                        {
                            errors.Add($"5xx ({(int)resp.StatusCode}) during cancel storm for {item.Url}");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected
                    }
                }
                else
                {
                    using var resp = await client.GetAsync(item.Url, TestContext.Current.CancellationToken);
                    if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        errors.Add($"Non-cancelled client got {(int)resp.StatusCode} for {item.Url}");
                        continue;
                    }
                    var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                    AssertValidImagePayload(bytes, resp.Content.Headers.ContentType?.MediaType, item.Url);
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(tasks);

        foreach (var item in urls)
        {
            using var resp = await client.GetAsync(item.Url, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(item.Mime, resp.Content.Headers.ContentType?.MediaType);
            var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
            AssertValidImagePayload(bytes, item.Mime, item.Url);
            var info = await ImageJob.GetImageInfoAsync(
                MemorySource.Borrow(bytes, MemoryLifetimePromise.MemoryValidUntilAfterJobDisposed),
                SourceLifetime.NowOwnedAndDisposedByTask,
                TestContext.Current.CancellationToken);
            Assert.Equal(item.Width, info.ImageWidth);
        }

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(stopCts.Token);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task EndToEnd_DiskCacheSelfHealing_AndRestartRecovery()
    {
        using var contentRoot = CreateContentRoot();
        var diskCacheDir = Path.Combine(contentRoot.PhysicalPath, "hybridcache-restart");

        IHost CreateHost() =>
            new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddXunitLoggingDefaults(outputHelper);
                    services.AddImageflowHybridCache(new HybridCacheOptions(diskCacheDir)
                    {
                        CacheSizeLimitInBytes = 32L * 1024 * 1024,
                        MinCleanupBytes = 64 * 1024,
                        MinAgeToDelete = TimeSpan.FromMilliseconds(1),
                        DatabaseShards = 2,
                    });
                    services.ConfigureImageflowMiddleware(new ImageflowMiddlewareOptions()
                        .SetMapWebRoot(false)
                        .SetAllowCaching(true)
                        .SetAllowDiskCaching(true)
                        .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images")));
                })
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app => app.UseImageflow());
                })
                .Build();

        var urls = Enumerable.Range(1, 12)
            .Select(i => (Url: $"/fire.jpg?w={16 + i * 5}&format=jpg", Width: 16 + i * 5))
            .ToArray();

        using (var host1 = CreateHost())
        {
            await host1.StartAsync(TestContext.Current.CancellationToken);
            using var client1 = host1.GetTestClient();

            foreach (var item in urls)
            {
                using var resp = await client1.GetAsync(item.Url, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }

            var errors = new ConcurrentBag<string>();
            var deleter = Task.Run(async () =>
            {
                for (var round = 0; round < 5 * Multiplier; round++)
                {
                    var dbDir = Path.Combine(diskCacheDir, "db");
                    foreach (var file in Directory.GetFiles(diskCacheDir, "*", SearchOption.AllDirectories))
                    {
                        if (file.StartsWith(dbDir, StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(file); } catch { /* active reader */ }
                    }
                    await Task.Delay(5);
                }
            }, TestContext.Current.CancellationToken);

            var readers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
            {
                for (var i = 0; i < 12 * Multiplier; i++)
                {
                    var item = urls[(w + i) % urls.Length];
                    using var resp = await client1.GetAsync(item.Url, TestContext.Current.CancellationToken);
                    if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        errors.Add($"Cycle1 got {(int)resp.StatusCode} for {item.Url}");
                        continue;
                    }
                    var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                    AssertValidImagePayload(bytes, "image/jpeg", item.Url);
                }
            }, TestContext.Current.CancellationToken)).ToArray();

            await Task.WhenAll(readers.Append(deleter));
            Assert.Empty(errors);

            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host1.StopAsync(stopCts.Token);

            // Fast shutdown must not leave behind half-written temp files
            var leftoverTmpFiles = Directory.GetFiles(diskCacheDir, "*.tmp", SearchOption.AllDirectories);
            Assert.Empty(leftoverTmpFiles);
        }

        using (var host2 = CreateHost())
        {
            await host2.StartAsync(TestContext.Current.CancellationToken);
            using var client2 = host2.GetTestClient();

            var cycle2Tasks = urls.Select(async item =>
            {
                using var resp = await client2.GetAsync(item.Url, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var bytes = await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                AssertValidImagePayload(bytes, "image/jpeg", item.Url);
                var info = await ImageJob.GetImageInfoAsync(
                    MemorySource.Borrow(bytes, MemoryLifetimePromise.MemoryValidUntilAfterJobDisposed),
                    SourceLifetime.NowOwnedAndDisposedByTask,
                    TestContext.Current.CancellationToken);
                Assert.Equal(item.Width, info.ImageWidth);
            }).ToArray();

            await Task.WhenAll(cycle2Tasks);

            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host2.StopAsync(stopCts.Token);
        }
    }

    [Fact]
    public async Task EndToEnd_RemoteReaderAndDomainProxyChaos_ConcurrentRedirectsResetsAndMaxInputBytes()
    {
        using var contentRoot = CreateContentRoot();
        var diskCacheDir = Path.Combine(contentRoot.PhysicalPath, "hybridcache-remote");
        var validPng = contentRoot.GetResourceBytes("TestFiles.imazen_400.png");
        var oversizedPayload = new byte[validPng.Length + 64 * 1024];
        Buffer.BlockCopy(validPng, 0, oversizedPayload, 0, validPng.Length);

        using var blockedServer = new BinaryChaosHttpServer(_ => (200, null, "image/png", validPng, false));
        using var allowedCdn = new BinaryChaosHttpServer(path => path switch
        {
            "/img.png" => (200, null, "image/png", validPng, false),
            "/huge.png" => (200, null, "image/png", oversizedPayload, false),
            _ => (404, null, "text/plain", Encoding.ASCII.GetBytes("nope"), false)
        });
        using var origin = new BinaryChaosHttpServer(path => path switch
        {
            "/ok.png" => (302, allowedCdn.BaseUrl("localhost") + "/img.png", null, Array.Empty<byte>(), false),
            "/huge.png" => (302, allowedCdn.BaseUrl("localhost") + "/huge.png", null, Array.Empty<byte>(), false),
            "/blocked.png" => (302, blockedServer.BaseUrl("blocked.invalid") + "/secret.png", null, Array.Empty<byte>(), false),
            "/loop1.png" => (302, "/loop2.png", null, Array.Empty<byte>(), false),
            "/loop2.png" => (302, "/loop3.png", null, Array.Empty<byte>(), false),
            "/loop3.png" => (302, "/loop1.png", null, Array.Empty<byte>(), false),
            "/reset.png" => (0, null, null, Array.Empty<byte>(), true),
            _ => (404, null, "text/plain", Encoding.ASCII.GetBytes("missing"), false)
        });

        var signingKey = "thrasher-signing-key-2026";
        var policy = new RemoteRedirectPolicy
        {
            MaxRedirects = 2,
            RequireHttps = false,
            BlockPrivateNetworks = false,
            AllowedRedirectDomains = { "localhost" },
            BlockedRedirectDomains = { "blocked.invalid" },
        };

        var remoteOpts = new RemoteReaderServiceOptions
        {
            SigningKey = signingKey,
            RedirectPolicy = policy
        }.AddPrefix("/remote/");

        var proxyOpts = new DomainProxyServiceOptions
        {
            RedirectPolicy = policy
        }.AddPrefix("/proxy/", origin.BaseUrl("127.0.0.1"), ignorePrefixCase: true);

        using var host = await new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddXunitLoggingDefaults(outputHelper);
                services.AddImageflowHybridCache(CreateTightEvictionCacheOptions(diskCacheDir));
                services.AddImageflowRemoteReaderService(remoteOpts);
                services.AddImageflowDomainProxyService(proxyOpts);
                services.ConfigureImageflowMiddleware(new ImageflowMiddlewareOptions()
                    .SetMapWebRoot(false)
                    .SetAllowCaching(true)
                    .SetAllowDiskCaching(true)
                    .SetMaxInputBytes(validPng.Length + 4096)
                    .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images")));
            })
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.Configure(app => app.UseImageflow());
            })
            .StartAsync(TestContext.Current.CancellationToken);

        using var client = host.GetTestClient();

        string Signed(string upstream, string query = "w=24&format=png") =>
            "/remote/" + RemoteReaderService.EncodeAndSignUrl(upstream, signingKey) + "?" + query;

        var remoteOk = Signed(origin.BaseUrl("127.0.0.1") + "/ok.png");
        var remoteHuge = Signed(origin.BaseUrl("127.0.0.1") + "/huge.png");
        var remoteBlocked = Signed(origin.BaseUrl("127.0.0.1") + "/blocked.png");
        var remoteLoop = Signed(origin.BaseUrl("127.0.0.1") + "/loop1.png");
        var remoteReset = Signed(origin.BaseUrl("127.0.0.1") + "/reset.png");

        var proxyOk = "/proxy/ok.png?w=24&format=png";
        var proxyHuge = "/proxy/huge.png?w=24&format=png";
        var proxyBlocked = "/proxy/blocked.png?w=24&format=png";

        var errors = new ConcurrentBag<string>();
        var okCount = 0;
        var tooLargeCount = 0;

        var tasks = Enumerable.Range(0, 12).Select(workerId => Task.Run(async () =>
        {
            for (var step = 0; step < 10 * Multiplier; step++)
            {
                switch ((workerId + step) % 8)
                {
                    case 0:
                    case 5:
                    {
                        var url = (workerId + step) % 8 == 0 ? remoteOk : proxyOk;
                        using var resp = await client.GetAsync(url, TestContext.Current.CancellationToken);
                        if (resp.StatusCode != HttpStatusCode.OK)
                            errors.Add($"Allowed redirect ({url}) returned {(int)resp.StatusCode}");
                        else
                        {
                            AssertValidImagePayload(await resp.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken), "image/png", url);
                            Interlocked.Increment(ref okCount);
                        }
                        break;
                    }
                    case 1:
                    case 6:
                    {
                        var url = (workerId + step) % 8 == 1 ? remoteHuge : proxyHuge;
                        using var resp = await client.GetAsync(url, TestContext.Current.CancellationToken);
                        if (resp.StatusCode != HttpStatusCode.RequestEntityTooLarge)
                            errors.Add($"Oversized image ({url}) expected 413, got {(int)resp.StatusCode}");
                        else
                            Interlocked.Increment(ref tooLargeCount);
                        break;
                    }
                    case 2:
                    case 7:
                    {
                        var url = (workerId + step) % 8 == 2 ? remoteBlocked : proxyBlocked;
                        using var resp = await client.GetAsync(url, TestContext.Current.CancellationToken);
                        if (resp.StatusCode == HttpStatusCode.OK || (int)resp.StatusCode >= 500)
                            errors.Add($"Blocked redirect ({url}) expected 4xx, got {(int)resp.StatusCode}");
                        break;
                    }
                    case 3:
                        using (var resp = await client.GetAsync(remoteLoop, TestContext.Current.CancellationToken))
                        {
                            if (resp.StatusCode == HttpStatusCode.OK || (int)resp.StatusCode >= 500)
                                errors.Add($"Redirect loop expected 4xx, got {(int)resp.StatusCode}");
                        }
                        break;
                    case 4:
                        using (var resp = await client.GetAsync(remoteReset, TestContext.Current.CancellationToken))
                        {
                            if (resp.StatusCode == HttpStatusCode.OK)
                                errors.Add("TCP reset upstream unexpectedly returned 200");
                        }
                        break;
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(tasks);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(stopCts.Token);

        Assert.Empty(errors);
        Assert.Equal(0, blockedServer.RequestCount);
        Assert.True(okCount > 0);
        Assert.True(tooLargeCount > 0);
    }

    private sealed class BinaryChaosHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<string, (int Status, string? Location, string? ContentType, byte[] Body, bool Reset)> _handler;
        private int _requestCount;

        public int Port { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);
        public string BaseUrl(string host = "127.0.0.1") => $"http://{host}:{Port}";

        public BinaryChaosHttpServer(Func<string, (int Status, string? Location, string? ContentType, byte[] Body, bool Reset)> handler)
        {
            _handler = handler;
            _listener = TcpListener.Create(0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(requestLine)) return;
                    var parts = requestLine.Split(' ');
                    var path = parts.Length >= 2 ? parts[1] : "/";
                    while (true)
                    {
                        var line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (string.IsNullOrEmpty(line)) break;
                    }

                    Interlocked.Increment(ref _requestCount);
                    var (status, location, contentType, body, reset) = _handler(path);
                    if (reset)
                    {
                        client.LingerState = new LingerOption(true, 0);
                        return;
                    }

                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {status} OK\r\n");
                    if (!string.IsNullOrEmpty(location)) sb.Append($"Location: {location}\r\n");
                    sb.Append($"Content-Type: {contentType ?? "application/octet-stream"}\r\n");
                    sb.Append($"Content-Length: {body.Length}\r\n");
                    sb.Append("Connection: close\r\n\r\n");
                    var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headerBytes).ConfigureAwait(false);
                    if (body.Length > 0)
                        await stream.WriteAsync(body).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore client disconnects during chaos
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
