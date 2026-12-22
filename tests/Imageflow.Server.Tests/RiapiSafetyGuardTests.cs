using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Imageflow.Server.Tests;

public class RiapiSafetyGuardTests(ITestOutputHelper outputHelper)
{
    private async Task<IHost> StartServerAsync(TempContentRoot contentRoot, Action<ImageflowMiddlewareOptions>? configure = null)
    {
        var options = new ImageflowMiddlewareOptions()
            .SetMapWebRoot(false)
            .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images"));
        configure?.Invoke(options);

        var hostBuilder = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddXunitLoggingDefaults(outputHelper);
                services.ConfigureImageflowMiddleware(options);
            })
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.Configure(app => app.UseImageflow());
            });

        return await hostBuilder.StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LongUrlWithReferrerUtmsAndNonRiapiCommas_Succeeds()
    {
        using var contentRoot = new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
        using var host = await StartServerAsync(contentRoot);
        using var client = host.GetTestClient();

        var longReferrer = Uri.EscapeDataString("https://referrer.example.com/" + new string('a', 2000) + "?tags=" + string.Join(",", Enumerable.Range(1, 50)));
        var longUtm = new string('b', 1500);
        var url = $"/fire.jpg?w=32&h=32&crop=0,0,100,100&ref={longReferrer}&utm_campaign={longUtm}";

        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(bytes);
    }

    [Theory]
    [InlineData("crop")]
    [InlineData("anchor")]
    public async Task ExcessiveCommaListInRiapiKey_Returns400(string key)
    {
        using var contentRoot = new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
        using var host = await StartServerAsync(contentRoot);
        using var client = host.GetTestClient();

        var excessiveList = string.Join(",", Enumerable.Repeat("1", 25));
        using var response = await client.GetAsync($"/fire.jpg?w=32&{key}={excessiveList}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GifOutput_RemainsSupported()
    {
        using var contentRoot = new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
        using var host = await StartServerAsync(contentRoot);
        using var client = host.GetTestClient();

        using var response = await client.GetAsync("/fire.jpg?w=16&format=gif", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/gif", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task MaxInputBytes_RejectsOversizedSourceWith413()
    {
        using var contentRoot = new TempContentRoot(outputHelper)
            .AddResource("images/fire.jpg", "TestFiles.fire-umbrella-small.jpg");
        using var host = await StartServerAsync(contentRoot, opt => opt.SetMaxInputBytes(100));
        using var client = host.GetTestClient();

        using var response = await client.GetAsync("/fire.jpg?w=16", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }
}
