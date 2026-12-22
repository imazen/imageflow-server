using Imazen.Common.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Net.Http;

namespace Imageflow.Server.Storage.RemoteReader
{
    public static class RemoteReaderServiceExtensions
    {
        public static IServiceCollection AddImageflowRemoteReaderService(this IServiceCollection services
            , RemoteReaderServiceOptions options
            )
        {
            var policy = options.RedirectPolicy ?? new RemoteRedirectPolicy();
            if (options.HttpClientSelector == null ||
                ReferenceEquals(options.HttpClientSelector, RemoteReaderServiceOptions.DefaultHttpClientSelector))
            {
                options.UseRegisteredSafeDefaultClient = true;
                services.AddHttpClient(RemoteHttpFetcher.DefaultSafeClientName)
                    .ConfigureImageflowRemoteReaderPolicy(policy);
            }

            services.AddSingleton<IBlobProvider>((container) =>
            {
                var logger = container.GetRequiredService<ILogger<RemoteReaderService>>();
                var http = container.GetRequiredService<IHttpClientFactory>();
                return new RemoteReaderService(options, logger, http);
            });

            return services;
        }

        /// <summary>
        /// Configures the named HttpClient's primary handler with AllowAutoRedirect = false and
        /// (on .NET 5+) a SocketsHttpHandler.ConnectCallback enforcing <see cref="RemoteRedirectPolicy.BlockPrivateNetworks"/>.
        /// </summary>
        public static IHttpClientBuilder ConfigureImageflowRemoteReaderPolicy(
            this IHttpClientBuilder builder,
            RemoteRedirectPolicy policy)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            return builder.ConfigurePrimaryHttpMessageHandler(() => RemoteHttpFetcher.CreatePrimaryHandler(policy));
        }
    }
}
