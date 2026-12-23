using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Imageflow.Server.Tests;

public class StartupWebRootTests(ITestOutputHelper outputHelper)
{
    private sealed class WarningCaptureProvider : ILoggerProvider
    {
        public ConcurrentBag<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => new WarningLogger(Warnings);
        public void Dispose() { }

        private sealed class WarningLogger(ConcurrentBag<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning) warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task MapWebRootTrue_WithMissingWebRoot_WarnsInsteadOfCrashing()
    {
        using var contentRoot = new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
        using var capture = new WarningCaptureProvider();

        using var host = await new HostBuilder()
            .ConfigureLogging(lb => lb.AddProvider(capture))
            .ConfigureServices(services =>
            {
                services.AddXunitLoggingDefaults(outputHelper);
                services.ConfigureImageflowMiddleware(new ImageflowMiddlewareOptions()
                    .SetMapWebRoot(true)
                    .SetAllowCaching(false)
                    .MapPath("/mapped", Path.Combine(contentRoot.PhysicalPath, "images")));
            })
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.UseContentRoot(contentRoot.PhysicalPath);
                webHost.Configure(app => app.UseImageflow());
            })
            .StartAsync(TestContext.Current.CancellationToken);

        using var client = host.GetTestClient();
        using var resp = await client.GetAsync("/mapped/fire.jpg?w=32", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains(capture.Warnings, w => w.Contains("WebRootPath", StringComparison.OrdinalIgnoreCase));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
