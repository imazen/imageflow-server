using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Imageflow.Server.Storage.RemoteReader
{
    public sealed class RemoteRedirectContext
    {
        public RemoteRedirectContext(Uri uri, Uri originalUri, bool isSignedRequest, bool isRedirect, int redirectDepth)
        {
            Uri = uri ?? throw new ArgumentNullException(nameof(uri));
            OriginalUri = originalUri ?? throw new ArgumentNullException(nameof(originalUri));
            IsSignedRequest = isSignedRequest;
            IsRedirect = isRedirect;
            RedirectDepth = redirectDepth;
        }

        public Uri Uri { get; }
        public Uri OriginalUri { get; }
        public bool IsSignedRequest { get; }
        public bool IsRedirect { get; }
        public int RedirectDepth { get; }
    }

    public class RemoteRedirectPolicy
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// Maximum number of HTTP redirects to follow. Default is 5. Set to 0 to disable redirects.
        /// </summary>
        public int MaxRedirects { get; set; } = 5;

        /// <summary>
        /// When true, only https:// URLs are permitted on initial requests and every redirect hop
        /// (blocks http:// and https -> http downgrades). Default is false.
        /// </summary>
        public bool RequireHttps { get; set; }

        /// <summary>
        /// When true, blocks requests and redirects whose host is or resolves to a non-public/reserved
        /// IPv4 or IPv6 address (RFC 6890: loopback, RFC 1918 LAN, CGNAT, link-local / cloud metadata,
        /// IPv6 ULA, IPv4-mapped IPv6, NAT64, 6to4, Teredo, multicast, etc.).
        /// Default is false for backwards compatibility with intranet deployments.
        /// </summary>
        public bool BlockPrivateNetworks { get; set; }

        /// <summary>
        /// For signed requests (RemoteReaderService): whether redirects to arbitrary HTTP/HTTPS URLs are
        /// permitted without matching AllowedDomains / AllowedRedirectDomains / AuthorizeRequest.
        /// Default is false so signing an initial URL does not grant open-redirect SSRF.
        /// </summary>
        public bool AllowAllSignedRedirects { get; set; }

        /// <summary>
        /// When true, allows redirects whose target host equals the initial request host (case-insensitive)
        /// without requiring that host to be duplicated in AllowedRedirectDomains.
        /// </summary>
        public bool AllowSameHostRedirects { get; set; }

        /// <summary>
        /// Allowed domains (exact or *.domain) for both initial requests and redirect targets.
        /// </summary>
        public List<string> AllowedDomains { get; set; } = new List<string>();

        /// <summary>
        /// Allowed domains (exact or *.domain) for redirect targets only.
        /// </summary>
        public List<string> AllowedRedirectDomains { get; set; } = new List<string>();

        /// <summary>
        /// Denied domains (exact or *.domain) for both initial requests and redirect targets.
        /// Overrides allow lists, AllowSameHostRedirects, and AllowAllSignedRedirects.
        /// </summary>
        public List<string> BlockedDomains { get; set; } = new List<string>();

        /// <summary>
        /// Denied domains (exact or *.domain) for redirect targets only.
        /// Overrides allow lists, AllowSameHostRedirects, and AllowAllSignedRedirects.
        /// </summary>
        public List<string> BlockedRedirectDomains { get; set; } = new List<string>();

        /// <summary>
        /// Allowed regex patterns (matched with 200ms timeout, fail-closed) for initial requests and redirects.
        /// </summary>
        public List<string> AllowedRegexes { get; set; } = new List<string>();

        /// <summary>
        /// Allowed regex patterns (matched with 200ms timeout, fail-closed) for redirect targets only.
        /// </summary>
        public List<string> AllowedRedirectRegexes { get; set; } = new List<string>();

        /// <summary>
        /// Denied regex patterns (matched with 200ms timeout, fail-closed) for initial requests and redirects.
        /// </summary>
        public List<string> BlockedRegexes { get; set; } = new List<string>();

        /// <summary>
        /// Denied regex patterns (matched with 200ms timeout, fail-closed) for redirect targets only.
        /// </summary>
        public List<string> BlockedRedirectRegexes { get; set; } = new List<string>();

        /// <summary>
        /// Optional callback invoked on the initial request and every redirect hop.
        /// Return false to deny, true to allow, or null to defer to declarative rules.
        /// </summary>
        public Func<RemoteRedirectContext, bool?> AuthorizeRequest { get; set; }

        internal Func<string, CancellationToken, Task<IPAddress[]>> DnsResolver { get; set; }

        public bool IsAllowedScheme(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (RequireHttps)
                return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        internal bool Evaluate(RemoteRedirectContext context, out string denyReason)
        {
            var uri = context.Uri;
            if (!IsAllowedScheme(uri))
            {
                denyReason = RequireHttps
                    ? $"Only https:// URLs are permitted (got scheme '{uri?.Scheme}')."
                    : $"Only http:// and https:// URLs are permitted (got scheme '{uri?.Scheme}').";
                return false;
            }

            if (BlockPrivateNetworks && RemoteIpValidator.IsPrivateIpLiteral(uri))
            {
                denyReason = $"Private or reserved IP address is not permitted: '{uri.DnsSafeHost}'.";
                return false;
            }

            var host = uri.Host;
            var url = uri.AbsoluteUri;

            bool allowed;
            if (!context.IsRedirect)
            {
                // Initial request:
                // - If signed (RemoteReaderService): allowed unless AllowedDomains/AllowedRegexes are explicitly configured,
                //   in which case the initial URL must also match them.
                // - If unsigned (e.g. DomainProxyService): initial URL was built from configured prefix -> allowed by default
                //   unless restricted by AllowedDomains/AllowedRegexes.
                var hasInitialAllowList = (AllowedDomains?.Count ?? 0) > 0 || (AllowedRegexes?.Count ?? 0) > 0;
                allowed = !hasInitialAllowList || MatchesAnyDomain(AllowedDomains, host) || MatchesAnyRegex(AllowedRegexes, url, matchOnTimeout: false);
            }
            else
            {
                // Redirect hop: deny by default! Must be explicitly allowed via:
                // - AllowAllSignedRedirects (only when IsSignedRequest == true)
                // - AllowSameHostRedirects (target host == original host)
                // - AllowedDomains / AllowedRedirectDomains
                // - AllowedRegexes / AllowedRedirectRegexes
                allowed =
                    (context.IsSignedRequest && AllowAllSignedRedirects) ||
                    (AllowSameHostRedirects && host.Equals(context.OriginalUri.Host, StringComparison.OrdinalIgnoreCase)) ||
                    MatchesAnyDomain(AllowedRedirectDomains, host) ||
                    MatchesAnyDomain(AllowedDomains, host) ||
                    MatchesAnyRegex(AllowedRedirectRegexes, url, matchOnTimeout: false) ||
                    MatchesAnyRegex(AllowedRegexes, url, matchOnTimeout: false);
            }

            // Explicit blocklists override allow rules, AllowSameHostRedirects, and AllowAllSignedRedirects
            if (allowed)
            {
                if (MatchesAnyDomain(BlockedDomains, host) ||
                    MatchesAnyRegex(BlockedRegexes, url, matchOnTimeout: true) ||
                    (context.IsRedirect && (MatchesAnyDomain(BlockedRedirectDomains, host) || MatchesAnyRegex(BlockedRedirectRegexes, url, matchOnTimeout: true))))
                {
                    allowed = false;
                }
            }

            // Programmatic callback gets final say (when non-null), except scheme and private-IP checks remain enforced
            if (AuthorizeRequest != null)
            {
                var decision = AuthorizeRequest(context);
                if (decision.HasValue)
                    allowed = decision.Value;
            }

            if (!allowed)
            {
                denyReason = context.IsRedirect
                    ? $"Redirect target '{url}' (hop {context.RedirectDepth}) is not permitted by RemoteRedirectPolicy."
                    : $"Remote URL '{url}' is not permitted by RemoteRedirectPolicy.";
                return false;
            }

            denyReason = null;
            return true;
        }

        private static bool MatchesAnyDomain(List<string> domains, string host)
        {
            if (domains == null || domains.Count == 0 || string.IsNullOrEmpty(host)) return false;
            foreach (var pattern in domains)
            {
                if (string.IsNullOrWhiteSpace(pattern)) continue;
                var p = pattern.Trim();
                if (p.StartsWith("*.", StringComparison.OrdinalIgnoreCase))
                {
                    if (host.EndsWith(p.Substring(1), StringComparison.OrdinalIgnoreCase)) return true;
                }
                else
                {
                    if (host.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }

            return false;
        }

        private static bool MatchesAnyRegex(List<string> patterns, string url, bool matchOnTimeout)
        {
            if (patterns == null || patterns.Count == 0) return false;
            foreach (var pattern in patterns)
            {
                if (string.IsNullOrEmpty(pattern)) continue;
                try
                {
                    var r = new Regex("^" + pattern + "$",
                        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline,
                        RegexTimeout);
                    if (r.IsMatch(url)) return true;
                }
                catch (RegexMatchTimeoutException)
                {
                    if (matchOnTimeout) return true;
                }
            }

            return false;
        }
    }
}
