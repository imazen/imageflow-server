using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Imageflow.Server.Storage.RemoteReader
{
    internal static class RemoteHttpFetcher
    {
        internal const string DefaultSafeClientName = "Imageflow.Server.Storage.RemoteReader.DefaultSafe";

        public static HttpMessageHandler CreatePrimaryHandler(RemoteRedirectPolicy policy)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));

#if NET5_0_OR_GREATER
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            if (policy.BlockPrivateNetworks)
            {
                handler.ConnectCallback = async (context, cancellationToken) =>
                {
                    var addresses = await RemoteIpValidator.ResolveAndValidateAsync(
                        context.DnsEndPoint.Host,
                        policy.DnsResolver,
                        cancellationToken).ConfigureAwait(false);

                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                };
            }

            return handler;
#else
            return new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
#endif
        }

        public static bool IsRedirectResponse(HttpStatusCode statusCode, Uri location)
        {
            var code = (int)statusCode;
            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) return true;
            if (code == 300 && location != null) return true;
            return false;
        }

        public static async Task<HttpResponseMessage> SendWithRedirectsAsync(
            Uri initialUri,
            bool isSignedRequest,
            RemoteRedirectPolicy policy,
            Func<Uri, HttpClient> clientFactory,
            Action<string> logWarning = null,
            CancellationToken cancellationToken = default)
        {
            if (initialUri == null) throw new ArgumentNullException(nameof(initialUri));
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (clientFactory == null) throw new ArgumentNullException(nameof(clientFactory));

            var maxRedirects = policy.MaxRedirects < 0 ? 0 : policy.MaxRedirects;
            var currentUri = initialUri;
            var redirectCount = 0;

            // Validate initial URL
            var initialContext = new RemoteRedirectContext(currentUri, initialUri, isSignedRequest, isRedirect: false, redirectDepth: 0);
            if (!policy.Evaluate(initialContext, out var initialDenyReason))
            {
                throw new UnauthorizedAccessException(initialDenyReason ?? "Remote URL is not permitted.");
            }

            while (true)
            {
                if (policy.BlockPrivateNetworks)
                {
                    await RemoteIpValidator.ResolveAndValidateAsync(
                        currentUri.DnsSafeHost,
                        policy.DnsResolver,
                        cancellationToken).ConfigureAwait(false);
                }

                var client = clientFactory(currentUri);
                var resp = await client.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                // Defense-in-depth: if a custom HttpClient had AllowAutoRedirect=true and silently redirected,
                // validate the final request URI against the policy.
                var effectiveUri = resp.RequestMessage?.RequestUri;
                if (effectiveUri != null && !Uri.Equals(effectiveUri, currentUri))
                {
                    logWarning?.Invoke(
                        $"HttpClient automatically redirected '{currentUri}' to '{effectiveUri}'. Configure AllowAutoRedirect = false (or call ConfigureImageflowRemoteReaderPolicy) so every intermediate hop is validated.");

                    if (redirectCount + 1 > maxRedirects)
                    {
                        resp.Dispose();
                        throw new HttpRequestException(maxRedirects == 0
                            ? "Redirects are not allowed."
                            : $"Maximum number of redirects ({maxRedirects}) exceeded.");
                    }

                    var autoCtx = new RemoteRedirectContext(effectiveUri, initialUri, isSignedRequest, isRedirect: true, redirectDepth: redirectCount + 1);
                    if (!policy.Evaluate(autoCtx, out var autoDenyReason))
                    {
                        resp.Dispose();
                        throw new UnauthorizedAccessException(autoDenyReason ?? "Redirect target is not permitted.");
                    }

                    if (policy.BlockPrivateNetworks)
                    {
                        try
                        {
                            await RemoteIpValidator.ResolveAndValidateAsync(
                                effectiveUri.DnsSafeHost,
                                policy.DnsResolver,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            resp.Dispose();
                            throw;
                        }
                    }

                    return resp;
                }

                var location = resp.Headers.Location;
                if (IsRedirectResponse(resp.StatusCode, location))
                {
                    // Also check raw Location header string if Headers.Location wasn't parsed as Uri
                    string rawLocation = location?.OriginalString;
                    if (string.IsNullOrEmpty(rawLocation) && resp.Headers.TryGetValues("Location", out var locValues))
                    {
                        foreach (var v in locValues)
                        {
                            rawLocation = v;
                            break;
                        }
                    }

                    resp.Dispose();
                    redirectCount++;

                    if (redirectCount > maxRedirects)
                    {
                        throw new HttpRequestException(maxRedirects == 0
                            ? "Redirects are not allowed."
                            : $"Maximum number of redirects ({maxRedirects}) exceeded.");
                    }

                    if (string.IsNullOrEmpty(rawLocation))
                    {
                        throw new HttpRequestException("Redirect response did not contain a Location header.");
                    }

                    if (!Uri.TryCreate(currentUri, rawLocation, out var nextUri) || !nextUri.IsAbsoluteUri)
                    {
                        throw new HttpRequestException($"Invalid redirect Location header: '{rawLocation}'.");
                    }

                    var redirectCtx = new RemoteRedirectContext(nextUri, initialUri, isSignedRequest, isRedirect: true, redirectDepth: redirectCount);
                    if (!policy.Evaluate(redirectCtx, out var denyReason))
                    {
                        throw new UnauthorizedAccessException(denyReason ?? "Redirect target is not permitted.");
                    }

                    currentUri = nextUri;
                    continue;
                }

                return resp;
            }
        }
    }
}
