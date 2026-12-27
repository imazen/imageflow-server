using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Imageflow.Server.Storage.RemoteReader;
using Imazen.Abstractions.Blobs;
using Imazen.Abstractions.Blobs.LegacyProviders;
using Imazen.Abstractions.Logging;
using Imazen.Abstractions.Resulting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using BlobMissingException = Imazen.Abstractions.Blobs.LegacyProviders.BlobMissingException;

namespace Imageflow.Server.Tests
{
    internal sealed class LocalRawHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _acceptLoop;
        private readonly Func<string, (int StatusCode, string? Location, string Body)> _handler;
        private readonly object _lock = new object();
        private readonly List<string> _paths = new List<string>();

        public int Port { get; }

        public LocalRawHttpServer(Func<string, (int StatusCode, string? Location, string Body)> handler, IPAddress? bindAddress = null)
        {
            _handler = handler;
            _listener = bindAddress != null ? new TcpListener(bindAddress, 0) : TcpListener.Create(0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public string BaseUrl(string host = "127.0.0.1") => $"http://{host}:{Port}";

        public int RequestCount { get { lock (_lock) return _paths.Count; } }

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
                    var reqLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(reqLine)) return;
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false))) { }

                    var parts = reqLine.Split(' ');
                    var path = parts.Length >= 2 ? parts[1] : "/";
                    lock (_lock) _paths.Add(path);

                    var (code, loc, bodyStr) = _handler(path);
                    var body = Encoding.UTF8.GetBytes(bodyStr ?? "");
                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {code} Status\r\nConnection: close\r\n");
                    if (loc != null) sb.Append($"Location: {loc}\r\n");
                    sb.Append($"Content-Type: text/plain\r\nContent-Length: {body.Length}\r\n\r\n");
                    var hdr = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(hdr, 0, hdr.Length).ConfigureAwait(false);
                    if (body.Length > 0) await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(1000); } catch { }
            _cts.Dispose();
        }
    }

    public class RemoteReaderRedirectTests
    {
        private const string SigningKey = "test-imageflow-signing-key-123456";

        private static (RemoteReaderService Service, ServiceProvider Provider) BuildRemoteReader(RemoteRedirectPolicy policy, bool useAutoRedirectClient = false)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddImageflowReLogStoreAndReLoggerFactoryIfMissing();
            var opts = new RemoteReaderServiceOptions
            {
                SigningKey = SigningKey,
                RedirectPolicy = policy
            }.AddPrefix("/remote/");

            if (useAutoRedirectClient)
            {
                services.AddHttpClient("auto")
                    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = true });
                opts.HttpClientSelector = _ => "auto";
            }

            services.AddImageflowRemoteReaderService(opts);
            var sp = services.BuildServiceProvider();
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobWrapperProvider>();
            return (svc, sp);
        }

        private static (DomainProxyService Service, ServiceProvider Provider) BuildDomainProxy(DomainProxyServiceOptions opts)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddImageflowDomainProxyService(opts);
            var sp = services.BuildServiceProvider();
            var svc = (DomainProxyService)sp.GetRequiredService<IBlobWrapperProvider>();
            return (svc, sp);
        }

        private static string SignedPath(string url) =>
            "/remote/" + RemoteReaderService.EncodeAndSignUrl(url, SigningKey);

        private static async Task<string> ReadWrapperAsync(CodeResult<IBlobWrapper> result)
        {
            Assert.True(result.IsOk, result.IsError ? result.Error.ToString() : "");
            using var wrapper = result.Unwrap();
            using var promise = wrapper.GetConsumableMemoryPromise();
            using var memBlob = await promise.IntoConsumableMemoryBlob();
            return Encoding.UTF8.GetString(memBlob.BorrowMemory.Span);
        }

        // =====================================================================
        // RemoteReaderService (Signed)
        // =====================================================================

        [Fact]
        public async Task RemoteReader_DefaultPolicy_BlocksSignedRedirectToUnlistedHost()
        {
            using var target = new LocalRawHttpServer(_ => (200, null, "internal-secret"));
            using var origin = new LocalRawHttpServer(_ => (302, target.BaseUrl("localhost") + "/secret", "moving"));

            var (svc, sp) = BuildRemoteReader(new RemoteRedirectPolicy());
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/a.jpg")));
                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public async Task RemoteReader_AllowAllSignedRedirects_RespectsMaxRedirectsAndBlocklist()
        {
            using var blocked = new LocalRawHttpServer(_ => (200, null, "blocked"));
            using var okTarget = new LocalRawHttpServer(_ => (200, null, "ok-body"));
            using var origin = new LocalRawHttpServer(path => path switch
            {
                "/ok.jpg" => (302, okTarget.BaseUrl("localhost") + "/final.jpg", ""),
                "/blocked.jpg" => (302, blocked.BaseUrl("blocked.invalid") + "/secret.jpg", ""),
                "/loop1.jpg" => (302, "/loop2.jpg", ""),
                "/loop2.jpg" => (302, "/loop3.jpg", ""),
                "/loop3.jpg" => (302, "/loop4.jpg", ""),
                _ => (200, null, "end")
            });

            var policy = new RemoteRedirectPolicy
            {
                MaxRedirects = 2,
                AllowAllSignedRedirects = true,
                BlockedRedirectDomains = { "blocked.invalid" }
            };
            var (svc, sp) = BuildRemoteReader(policy);
            using (sp)
            {
                Assert.Equal("ok-body", await ReadWrapperAsync(await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/ok.jpg"))));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/blocked.jpg")));
                Assert.Equal(0, blocked.RequestCount);
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/loop1.jpg")));
            }
        }

        [Theory]
        [InlineData(300)]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        [InlineData(308)]
        public async Task RemoteReader_AllRedirectStatusCodes_Enforced(int statusCode)
        {
            using var allowed = new LocalRawHttpServer(_ => (200, null, "ok-" + statusCode));
            using var denied = new LocalRawHttpServer(_ => (200, null, "no"));
            using var origin = new LocalRawHttpServer(path =>
                path == "/allow.jpg"
                    ? (statusCode, allowed.BaseUrl("localhost") + "/f.jpg", "")
                    : (statusCode, denied.BaseUrl("denied.invalid") + "/f.jpg", ""));

            var (svc, sp) = BuildRemoteReader(new RemoteRedirectPolicy { AllowedRedirectDomains = { "localhost" } });
            using (sp)
            {
                Assert.Equal("ok-" + statusCode, await ReadWrapperAsync(await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/allow.jpg"))));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/deny.jpg")));
                Assert.Equal(0, denied.RequestCount);
            }
        }

        [Fact]
        public async Task RemoteReader_DefenseInDepth_MisconfiguredAutoRedirectClientStillBlocked()
        {
            using var target = new LocalRawHttpServer(_ => (200, null, "secret"));
            using var origin = new LocalRawHttpServer(_ => (302, target.BaseUrl("localhost") + "/secret.jpg", ""));

            var (svc, sp) = BuildRemoteReader(new RemoteRedirectPolicy { AllowAllSignedRedirects = false }, useAutoRedirectClient: true);
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/a.jpg")));
            }
        }

        // =====================================================================
        // DomainProxyService (Unsigned Prefix Proxy)
        // =====================================================================

        [Fact]
        public async Task DomainProxy_AllowsSameHostRedirect_BlocksCrossHostRedirect_SupportsAllowedRedirectDomains()
        {
            using var allowedCdn = new LocalRawHttpServer(_ => (200, null, "cdn-ok"));
            using var evilTarget = new LocalRawHttpServer(_ => (200, null, "evil-secret"));
            using var origin = new LocalRawHttpServer(path => path switch
            {
                "/same.jpg" => (302, "/v2/same.jpg", ""),
                "/v2/same.jpg" => (200, null, "same-host-ok"),
                "/to-cdn.jpg" => (302, allowedCdn.BaseUrl("localhost") + "/img.jpg", ""),
                "/to-evil.jpg" => (302, evilTarget.BaseUrl("evil.invalid") + "/secret.jpg", ""),
                _ => (404, null, "not found")
            });

            var opts = new DomainProxyServiceOptions
            {
                RedirectPolicy = new RemoteRedirectPolicy
                {
                    MaxRedirects = 5,
                    RequireHttps = false,
                    AllowSameHostRedirects = true,
                    AllowedRedirectDomains = { "localhost" }
                }
            }.AddPrefix("/proxy/", origin.BaseUrl("127.0.0.1"), ignorePrefixCase: true);

            var (svc, sp) = BuildDomainProxy(opts);
            using (sp)
            {
                // Case-insensitive prefix works
                Assert.True(svc.SupportsPath("/PROXY/same.jpg"));

                // Same-host redirect -> ALLOWED
                Assert.Equal("same-host-ok", await ReadWrapperAsync(await svc.Fetch("/proxy/same.jpg")));

                // Redirect to AllowedRedirectDomains -> ALLOWED
                Assert.Equal("cdn-ok", await ReadWrapperAsync(await svc.Fetch("/proxy/to-cdn.jpg")));

                // Redirect to unlisted host -> FORBIDDEN, target never contacted
                var denied = await svc.Fetch("/proxy/to-evil.jpg");
                Assert.True(denied.IsError);
                Assert.Equal(0, evilTarget.RequestCount);
            }
        }

        [Fact]
        public async Task DomainProxy_RejectsNonHttpsByDefault_AndBlocksHostEscape()
        {
            Assert.Throws<ArgumentException>(() =>
            {
                var opts = new DomainProxyServiceOptions().AddPrefix("/p/", "http://example.com");
                BuildDomainProxy(opts);
            });

            using var origin = new LocalRawHttpServer(_ => (200, null, "ok"));
            var opts = new DomainProxyServiceOptions
            {
                RedirectPolicy = new RemoteRedirectPolicy { RequireHttps = false, AllowSameHostRedirects = true }
            }.AddPrefix("/p/", origin.BaseUrl("127.0.0.1"), ignorePrefixCase: false);

            var (svc, sp) = BuildDomainProxy(opts);
            using (sp)
            {
                // Protocol-relative and absolute-URI host escape attempts -> rejected before any HTTP call
                var escaped1 = await svc.Fetch("/p///evil.example.com/secret.jpg");
                Assert.True(escaped1.IsError);
                var escaped2 = await svc.Fetch("/p/http://evil.example.com/secret.jpg");
                Assert.True(escaped2.IsError);
                Assert.Equal(0, origin.RequestCount);
            }
        }

        // =====================================================================
        // SocketsHttpHandler.ConnectCallback (net8.0 DNS-rebinding-proof IP filter)
        // =====================================================================

        [Fact]
        public async Task SocketsHttpHandler_ConnectCallback_BlocksPrivateIpAtSocketLevel()
        {
            using var server = new LocalRawHttpServer(_ => (200, null, "should-not-reach"));

            var policy = new RemoteRedirectPolicy
            {
                BlockPrivateNetworks = true,
                DnsResolver = (host, ct) => Task.FromResult(new[] { IPAddress.Loopback })
            };

            using var handler = RemoteHttpFetcher.CreatePrimaryHandler(policy);
            var socketsHandler = Assert.IsType<SocketsHttpHandler>(handler);
            Assert.False(socketsHandler.AllowAutoRedirect);
            Assert.NotNull(socketsHandler.ConnectCallback);

            using var client = new HttpClient(socketsHandler, disposeHandler: false);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.GetAsync($"http://rebind.example.com:{server.Port}/img.jpg", TestContext.Current.CancellationToken));
            Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
            Assert.Equal(0, server.RequestCount);
        }

        [Theory]
        [InlineData("127.0.0.1", true)]
        [InlineData("10.0.0.1", true)]
        [InlineData("100.64.0.1", true)]
        [InlineData("169.254.169.254", true)]
        [InlineData("172.16.0.1", true)]
        [InlineData("192.168.1.1", true)]
        [InlineData("::1", true)]
        [InlineData("::ffff:169.254.169.254", true)]
        [InlineData("fd00:ec2::254", true)]
        [InlineData("fe80::1", true)]
        [InlineData("64:ff9b::169.254.169.254", true)]
        [InlineData("2002:7f00:0001::1", true)]
        [InlineData("8.8.8.8", false)]
        [InlineData("2606:4700:4700::1111", false)]
        [InlineData("::ffff:8.8.8.8", false)]
        public void RemoteIpValidator_ClassifiesIPv4AndIPv6(string ip, bool expectedPrivate)
        {
            Assert.Equal(expectedPrivate, RemoteIpValidator.IsPrivateOrReserved(IPAddress.Parse(ip)));
        }

        [Fact]
        public void RegexTimeout_CatastrophicBacktracking_FailsClosed()
        {
            var policy = new RemoteRedirectPolicy
            {
                AllowedRegexes = { @"http://example\.com/(a+)+b" }
            };
            var ctx = new RemoteRedirectContext(
                new Uri("http://example.com/" + new string('a', 40) + "!"),
                new Uri("http://example.com/start"),
                isSignedRequest: true,
                isRedirect: false,
                redirectDepth: 0);
            Assert.False(policy.Evaluate(ctx, out _));
        }

        [Fact]
        public async Task MissingSigningKey_DoesNotCrashStartupAndRejectsWithBlobMissing()
        {
            var errors = new List<string>();
            var services = new ServiceCollection();
            services.AddLogging(lb => lb.AddProvider(new ErrorCaptureProvider(errors)));
            services.AddImageflowReLogStoreAndReLoggerFactoryIfMissing();
            services.AddImageflowRemoteReaderService(new RemoteReaderServiceOptions { SigningKey = "" }.AddPrefix("/remote/"));

            using var sp = services.BuildServiceProvider();
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobWrapperProvider>();

            Assert.Contains(errors, e => e.Contains("SigningKey", StringComparison.OrdinalIgnoreCase));
            await Assert.ThrowsAsync<BlobMissingException>(() =>
                svc.Fetch("/remote/invalid/token?hmac=deadbeef"));
        }

        [Fact]
        public async Task NullPrimarySigningKey_WithFallbackSigningKeys_AcceptsValidSignedUrl()
        {
            using var server = new LocalRawHttpServer(_ => (200, null, "ok-fallback"));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddImageflowReLogStoreAndReLoggerFactoryIfMissing();
            services.AddImageflowRemoteReaderService(new RemoteReaderServiceOptions
            {
                SigningKey = "",
                SigningKeys = new[] { "", SigningKey },
                RedirectPolicy = new RemoteRedirectPolicy { BlockPrivateNetworks = false }
            }.AddPrefix("/remote/"));

            using var sp = services.BuildServiceProvider();
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobWrapperProvider>();
            var res = await svc.Fetch(SignedPath($"{server.BaseUrl()}/img.jpg"));
            Assert.Equal("ok-fallback", await ReadWrapperAsync(res));
        }

        private sealed class ErrorCaptureProvider : Microsoft.Extensions.Logging.ILoggerProvider
        {
            private readonly List<string> _errors;
            public ErrorCaptureProvider(List<string> errors) => _errors = errors;
            public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new ErrorLogger(_errors);
            public void Dispose() { }
            private sealed class ErrorLogger : Microsoft.Extensions.Logging.ILogger
            {
                private readonly List<string> _errors;
                public ErrorLogger(List<string> errors) => _errors = errors;
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Error;
                public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error) _errors.Add(formatter(state, exception));
                }
            }
        }
    }
}
