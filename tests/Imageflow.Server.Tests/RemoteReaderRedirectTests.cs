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
using Imazen.Common.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Imageflow.Server.Tests
{
    internal sealed class LocalRawHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _acceptLoop;
        private readonly Func<string, (int StatusCode, string Location, string Body)> _handler;
        private readonly object _lock = new object();
        private readonly List<string> _paths = new List<string>();

        public int Port { get; }

        public LocalRawHttpServer(Func<string, (int StatusCode, string Location, string Body)> handler, IPAddress bindAddress = null)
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
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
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

        private static (RemoteReaderService Service, ServiceProvider Provider) BuildService(RemoteRedirectPolicy policy, bool useAutoRedirectClient = false)
        {
            var services = new ServiceCollection();
            services.AddLogging();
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
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobProvider>();
            return (svc, sp);
        }

        private static string SignedPath(string url) =>
            "/remote/" + RemoteReaderService.EncodeAndSignUrl(url, SigningKey);

        private static string ReadBlob(IBlobData blob)
        {
            using (blob)
            using (var s = blob.OpenRead())
            using (var r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        [Fact]
        public async Task DefaultPolicy_BlocksSignedRedirectToUnlistedHost_NeverContactsTarget()
        {
            using var target = new LocalRawHttpServer(_ => (200, null, "internal-secret"));
            using var origin = new LocalRawHttpServer(_ => (302, target.BaseUrl("localhost") + "/secret", "moving"));

            var (svc, sp) = BuildService(new RemoteRedirectPolicy());
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/a.jpg")));
                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public async Task AllowAllSignedRedirects_FollowsRedirects_RespectsMaxRedirectsAndBlocklist()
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
            var (svc, sp) = BuildService(policy);
            using (sp)
            {
                var blob = await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/ok.jpg"));
                Assert.Equal("ok-body", ReadBlob(blob));

                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/blocked.jpg")));
                Assert.Equal(0, blocked.RequestCount);

                // 3 hops exceeds MaxRedirects = 2
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/loop1.jpg")));
            }
        }

        [Fact]
        public async Task MaxRedirectsZero_BlocksAllRedirects_AllowsDirect200()
        {
            using var target = new LocalRawHttpServer(_ => (200, null, "target"));
            using var origin = new LocalRawHttpServer(path =>
                path == "/redir.jpg" ? (302, target.BaseUrl("localhost") + "/t.jpg", "") : (200, null, "direct-ok"));

            var (svc, sp) = BuildService(new RemoteRedirectPolicy { MaxRedirects = 0, AllowAllSignedRedirects = true });
            using (sp)
            {
                Assert.Equal("direct-ok", ReadBlob(await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/direct.jpg"))));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/redir.jpg")));
                Assert.Equal(0, target.RequestCount);
            }
        }

        [Theory]
        [InlineData(300)]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        [InlineData(308)]
        public async Task AllRedirectStatusCodes_FollowedWhenAllowedAndDeniedWhenNotAllowed(int statusCode)
        {
            using var allowed = new LocalRawHttpServer(_ => (200, null, "ok-" + statusCode));
            using var denied = new LocalRawHttpServer(_ => (200, null, "no"));
            using var origin = new LocalRawHttpServer(path =>
                path == "/allow.jpg"
                    ? (statusCode, allowed.BaseUrl("localhost") + "/f.jpg", "")
                    : (statusCode, denied.BaseUrl("denied.invalid") + "/f.jpg", ""));

            var policy = new RemoteRedirectPolicy { AllowedRedirectDomains = { "localhost" } };
            var (svc, sp) = BuildService(policy);
            using (sp)
            {
                Assert.Equal("ok-" + statusCode, ReadBlob(await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/allow.jpg"))));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/deny.jpg")));
                Assert.Equal(0, denied.RequestCount);
            }
        }

        [Fact]
        public async Task SameHostRedirects_AllowedWhenEnabled_BlockedAcrossHosts()
        {
            using var other = new LocalRawHttpServer(_ => (200, null, "other"));
            using var origin = new LocalRawHttpServer(path => path switch
            {
                "/same.jpg" => (302, "/final.jpg", ""),
                "/other.jpg" => (302, other.BaseUrl("localhost") + "/x.jpg", ""),
                _ => (200, null, "same-ok")
            });

            var (svc, sp) = BuildService(new RemoteRedirectPolicy { AllowSameHostRedirects = true });
            using (sp)
            {
                Assert.Equal("same-ok", ReadBlob(await svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/same.jpg"))));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/other.jpg")));
                Assert.Equal(0, other.RequestCount);
            }
        }

        [Fact]
        public async Task NonHttpSchemesAndRequireHttps_Enforced()
        {
            using var origin = new LocalRawHttpServer(_ => (302, "file:///C:/Windows/win.ini", ""));
            var (svc, sp) = BuildService(new RemoteRedirectPolicy { AllowAllSignedRedirects = true });
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath("file:///C:/Windows/win.ini")));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/bad.jpg")));
            }

            var (httpsSvc, sp2) = BuildService(new RemoteRedirectPolicy { RequireHttps = true, AllowAllSignedRedirects = true });
            using (sp2)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => httpsSvc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/bad.jpg")));
            }
        }

        [Fact]
        public async Task DefenseInDepth_CustomAutoRedirectClient_StillBlockedOnDisallowedTarget()
        {
            using var target = new LocalRawHttpServer(_ => (200, null, "secret"));
            using var origin = new LocalRawHttpServer(_ => (302, target.BaseUrl("localhost") + "/secret.jpg", ""));

            var (svc, sp) = BuildService(new RemoteRedirectPolicy { AllowAllSignedRedirects = false }, useAutoRedirectClient: true);
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath(origin.BaseUrl("127.0.0.1") + "/a.jpg")));
            }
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
        public async Task BlockPrivateNetworks_RejectsPrivateLiteralAndPrivateDnsResolution()
        {
            var policy = new RemoteRedirectPolicy
            {
                BlockPrivateNetworks = true,
                AllowAllSignedRedirects = true,
                DnsResolver = (host, ct) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("169.254.169.254") })
            };

            var (svc, sp) = BuildService(policy);
            using (sp)
            {
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath("http://127.0.0.1/img.jpg")));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath("http://[::ffff:169.254.169.254]/img.jpg")));
                await Assert.ThrowsAsync<BlobMissingException>(() => svc.Fetch(SignedPath("http://rebind.example.com/img.jpg")));
            }
        }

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
                client.GetAsync($"http://rebind.example.com:{server.Port}/img.jpg"));
            Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
            Assert.Equal(0, server.RequestCount);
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
            services.AddImageflowRemoteReaderService(new RemoteReaderServiceOptions().AddPrefix("/remote/"));

            using var sp = services.BuildServiceProvider();
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobProvider>();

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
            services.AddImageflowRemoteReaderService(new RemoteReaderServiceOptions
            {
                SigningKey = null,
                SigningKeys = new[] { "", SigningKey },
                RedirectPolicy = new RemoteRedirectPolicy { BlockPrivateNetworks = false }
            }.AddPrefix("/remote/"));

            using var sp = services.BuildServiceProvider();
            var svc = (RemoteReaderService)sp.GetRequiredService<IBlobProvider>();
            var blob = await svc.Fetch(SignedPath($"{server.BaseUrl()}/img.jpg"));
            using var reader = new StreamReader(blob.OpenRead());
            Assert.Equal("ok-fallback", await reader.ReadToEndAsync());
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
                public IDisposable BeginScope<TState>(TState state) => null;
                public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Error;
                public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                {
                    if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error) _errors.Add(formatter(state, exception));
                }
            }
        }
    }
}
