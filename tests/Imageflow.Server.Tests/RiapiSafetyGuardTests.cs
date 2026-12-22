using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Imageflow.Server.Tests
{
    public class RiapiSafetyGuardTests
    {
        private static async Task<IHost> StartServerAsync(TempContentRoot contentRoot, Action<ImageflowMiddlewareOptions> configure = null)
        {
            var hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseTestServer();
                    webHost.Configure(app =>
                    {
                        var options = new ImageflowMiddlewareOptions()
                            .SetMapWebRoot(false)
                            .MapPath("/", Path.Combine(contentRoot.PhysicalPath, "images"));
                        configure?.Invoke(options);
                        app.UseImageflow(options);
                    });
                });

            return await hostBuilder.StartAsync();
        }

        [Fact]
        public async Task LongUrlWithReferrersUtmsAndNonRiapiCommas_IsAllowed()
        {
            using var contentRoot = new TempContentRoot()
                .AddResource("images/logo.png", "TestFiles.imazen_400.png");
            using var host = await StartServerAsync(contentRoot);
            using var client = host.GetTestClient();

            // Simulate a very long real-world URL with referrers, UTM tags, and even 50 commas in a non-RIAPI param.
            var longRef = "https://referrer.example.com/" + new string('a', 2000) + "?tags=" + string.Join(",", Enumerable.Range(1, 50));
            var longUtm = new string('b', 1500);
            var url = $"/logo.png?w=64&crop=10,10,200,200&ref={Uri.EscapeDataString(longRef)}&utm_campaign={longUtm}";

            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        }

        [Theory]
        [InlineData("crop")]
        [InlineData("c")]
        [InlineData("s.roundcorners")]
        [InlineData("c.gravity")]
        [InlineData("anchor")]
        public async Task ExcessiveCommaListInRiapiKey_ReturnsBadRequest(string key)
        {
            using var contentRoot = new TempContentRoot()
                .AddResource("images/logo.png", "TestFiles.imazen_400.png");
            using var host = await StartServerAsync(contentRoot);
            using var client = host.GetTestClient();

            var attack = string.Join(",", Enumerable.Repeat("1", 25));
            using var response = await client.GetAsync($"/logo.png?w=64&{key}={attack}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task ValidRiapiListsAndGifOutput_Succeed()
        {
            using var contentRoot = new TempContentRoot()
                .AddResource("images/logo.png", "TestFiles.imazen_400.png");
            using var host = await StartServerAsync(contentRoot);
            using var client = host.GetTestClient();

            using var response = await client.GetAsync("/logo.png?w=64&crop=10,10,200,200&s.roundcorners=5,5,5,5&anchor=50,50&format=gif");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/gif", response.Content.Headers.ContentType?.MediaType);
        }

        [Fact]
        public async Task MaxInputBytes_RejectsOversizedSourceWith413()
        {
            using var contentRoot = new TempContentRoot()
                .AddResource("images/logo.png", "TestFiles.imazen_400.png");
            using var host = await StartServerAsync(contentRoot, opts => opts.SetMaxInputBytes(100));
            using var client = host.GetTestClient();

            using var response = await client.GetAsync("/logo.png?w=64");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }
    }
}
