using Imazen.Abstractions.Blobs;
using Imazen.Abstractions.Blobs.LegacyProviders;
using Imazen.Abstractions.Logging;
using Imazen.Abstractions.Resulting;
using Microsoft.Extensions.Logging;

namespace Imageflow.Server.Storage.RemoteReader
{
    /// <summary>
    /// Unlike RemoteReaderService, this does not require signing of requests.  
    /// You map prefixes to domains + base paths. 
    /// /// </summary>
    public class DomainProxyService : IBlobWrapperProviderZoned, IBlobWrapperProvider
    {
        private readonly IHttpClientFactory httpFactory;
        private readonly DomainProxyServiceOptions _options;
        private readonly IReLogger logger;
        private readonly RemoteRedirectPolicy _redirectPolicy;

        private readonly List<DomainProxyPrefix> _mappings = new List<DomainProxyPrefix>();

        private LatencyTrackingZone _defaultZone;

        public DomainProxyService(DomainProxyServiceOptions options, 
        IHttpClientFactory httpFactory, IReLoggerFactory loggerFactory)
        {
            _options = options;
            this.httpFactory = httpFactory;
            this.logger = loggerFactory.CreateReLogger("DomainProxyService");
            _redirectPolicy = options.RedirectPolicy ?? new RemoteRedirectPolicy
            {
                MaxRedirects = 5,
                RequireHttps = true,
                AllowSameHostRedirects = true
            };
            _mappings = options.Prefixes.ToList();
            _mappings.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));

            foreach (var mapping in _mappings)
            {
                if (!Uri.TryCreate(mapping.RemoteUriBase, UriKind.Absolute, out var baseUri) || !_redirectPolicy.IsAllowedScheme(baseUri))
                {
                    var expected = _redirectPolicy.RequireHttps ? "https://" : "http:// or https://";
                    throw new ArgumentException($"RemoteUriBase must be an absolute {expected} URI. Found: {mapping.RemoteUriBase}");
                }
                mapping.Zone = new LatencyTrackingZone($"remote:{mapping.RemoteUriBase}", 1000, true);
            }
            _defaultZone = new LatencyTrackingZone("remote:default", 1000, true);
        }

        public string UniqueName => "DomainProxyService";

        public IEnumerable<BlobWrapperPrefixZone> GetPrefixesAndZones()
        {
            return _mappings.Select(p => new BlobWrapperPrefixZone(p.Prefix, p.Zone ?? _defaultZone));
        }

        public LatencyTrackingZone GetLatencyZone(string virtualPath)
        {
            var prefix = GetPrefix(virtualPath);
            if (prefix == null)
            {
                return _defaultZone;
            }
            return prefix.Zone ?? _defaultZone;
        }

        private DomainProxyPrefix? GetPrefix(string virtualPath)
        {
            return _mappings.FirstOrDefault(p => virtualPath.StartsWith(
                p.Prefix,
                p.IgnorePrefixCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        }

        public IEnumerable<string> GetPrefixes()
        {
            return _mappings.Select(p => p.Prefix);
        }

        public bool SupportsPath(string virtualPath)
        {
            return GetPrefix(virtualPath) != null;
        }

        public async Task<CodeResult<IBlobWrapper>> Fetch(string virtualPath)
        {
            var prefix = GetPrefix(virtualPath);
            if (prefix == null) return CodeResult<IBlobWrapper>.Err(HttpStatus.NotFound.WithMessage($"No prefix found for {virtualPath}"));

            var baseStr = prefix.RemoteUriBase.TrimEnd('/') + "/";
            var relPath = virtualPath.Substring(prefix.Prefix.Length);
            if (relPath.StartsWith("/", StringComparison.Ordinal) ||
                relPath.StartsWith("\\", StringComparison.Ordinal) ||
                !Uri.TryCreate(baseStr, UriKind.Absolute, out var baseUri) ||
                !Uri.TryCreate(baseUri, relPath, out var targetUri) ||
                !targetUri.IsAbsoluteUri ||
                !targetUri.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
                !targetUri.Scheme.Equals(baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                targetUri.Port != baseUri.Port)
            {
                logger?.LogWarning("DomainProxy rejected invalid or host-escaping path {VirtualPath} for base {RemoteUriBase}", virtualPath, prefix.RemoteUriBase);
                return CodeResult<IBlobWrapper>.Err(HttpStatus.Forbidden.WithMessage($"DomainProxy path \"{virtualPath}\" is not permitted."));
            }

            var url = targetUri.AbsoluteUri;
            var defaultClientName = _options.UseRegisteredSafeDefaultClient
                ? RemoteHttpFetcher.DefaultDomainProxySafeClientName
                : (_options.DefaultHttpClientName ?? "default");
            var clientName = prefix.HttpClientName ?? defaultClientName;

            HttpResponseMessage? resp = null;
            try
            {
                resp = await RemoteHttpFetcher.SendWithRedirectsAsync(
                    targetUri,
                    isSignedRequest: false,
                    _redirectPolicy,
                    _ => httpFactory.CreateClient(clientName),
                    msg => logger?.LogWarning("{Message}", msg)).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    logger?.LogWarning(
                        "DomainProxy blob {VirtualPath} not found. The remote {Url} responded with status: {StatusCode}",
                        virtualPath, url, resp.StatusCode);
                    return CodeResult<IBlobWrapper>.Err(HttpStatus.NotFound.WithMessage($"DomainProxy blob \"{virtualPath}\" not found. The remote \"{url}\" responded with status: {resp.StatusCode}"));
                }

                var attrs = new BlobAttributes()
                {
                    ContentType = resp.Content.Headers.ContentType?.MediaType,
                    EstimatedBlobByteCount = resp.Content.Headers.ContentLength,
                    LastModifiedDateUtc = resp.Content.Headers.LastModified,
                    Etag = resp.Headers.ETag?.ToString()
                };

                var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);

                var result = CodeResult<IBlobWrapper>.Ok(new BlobWrapper(prefix.Zone ?? _defaultZone,
                    new StreamBlob(attrs, stream, logger?.WithReScopeData("virtualPath", virtualPath), resp)));
                resp = null; // Ownership transferred to StreamBlob
                return result;
            }
            catch (BlobMissingException)
            {
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                logger?.LogWarning(ex, "DomainProxy blocked request or redirect for {Url} ({VirtualPath})", url, virtualPath);
                return CodeResult<IBlobWrapper>.Err(HttpStatus.Forbidden.WithMessage(ex.Message));
            }
            catch (HttpRequestException ex) when (ex.InnerException is UnauthorizedAccessException uex)
            {
                logger?.LogWarning(uex, "DomainProxy blocked request or redirect for {Url} ({VirtualPath})", url, virtualPath);
                return CodeResult<IBlobWrapper>.Err(HttpStatus.Forbidden.WithMessage(uex.Message));
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "DomainProxy blob error retrieving {Url} for {VirtualPath}", url,
                    virtualPath);
                return CodeResult<IBlobWrapper>.Err(HttpStatus.ServerError
                .WithMessage($"DomainProxy blob error retrieving \"{url}\" for \"{virtualPath}\".")
                .WithAppend(ex.Message));
            }
            finally
            {
                resp?.Dispose();
            }
        
        }





    }
}
