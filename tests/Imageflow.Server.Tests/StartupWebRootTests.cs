using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Imageflow.Server.Tests
{
    public class StartupWebRootTests
    {
        private readonly ITestOutputHelper outputHelper;

        public StartupWebRootTests(ITestOutputHelper outputHelper)
        {
            this.outputHelper = outputHelper;
        }

        private sealed class WarningCaptureProvider : ILoggerProvider
        {
            public ConcurrentBag<string> Warnings { get; } = new();
            public ILogger CreateLogger(string categoryName) => new WarningLogger(Warnings);
            public void Dispose() { }

            private sealed class WarningLogger : ILogger
            {
                private readonly ConcurrentBag<string> warnings;
                public WarningLogger(ConcurrentBag<string> warnings) => this.warnings = warnings;
                public IDisposable BeginScope<TState>(TState state) => null;
                public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                {
                    if (logLevel >= LogLevel.Warning) warnings.Add(formatter(state, exception));
                }
            }
        }

        [Fact]
        public async Task MapWebRootTrue_WithMissingWebRoot_WarnsInsteadOfCrashing()
        {
            using var contentRoot = new TempContentRoot()
                .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
            using var capture = new WarningCaptureProvider();

            using var host = await new HostBuilder()
                .ConfigureLogging(lb => lb.AddProvider(capture))
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.UseContentRoot(contentRoot.PhysicalPath);
                    webHost.Configure(app =>
                    {
                        app.UseImageflow(new ImageflowMiddlewareOptions()
                            .SetMapWebRoot(true)
                            .SetAllowCaching(false)
                            .MapPath("/mapped", System.IO.Path.Combine(contentRoot.PhysicalPath, "images")));
                    });
                })
                .StartAsync();

            using var client = host.GetTestClient();
            using var resp = await client.GetAsync("/mapped/fire.jpg?w=32");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains(capture.Warnings, w => w.Contains("WebRootPath", StringComparison.OrdinalIgnoreCase));
        }
    }
}
