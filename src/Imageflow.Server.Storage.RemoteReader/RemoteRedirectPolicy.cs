#nullable enable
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

        public int MaxRedirects { get; set; } = 5;
        public bool RequireHttps { get; set; }
        public bool BlockPrivateNetworks { get; set; }
        public bool AllowAllSignedRedirects { get; set; }
        public bool AllowSameHostRedirects { get; set; }

        public List<string> AllowedDomains { get; set; } = new List<string>();
        public List<string> AllowedRedirectDomains { get; set; } = new List<string>();
        public List<string> BlockedDomains { get; set; } = new List<string>();
        public List<string> BlockedRedirectDomains { get; set; } = new List<string>();

        public List<string> AllowedRegexes { get; set; } = new List<string>();
        public List<string> AllowedRedirectRegexes { get; set; } = new List<string>();
        public List<string> BlockedRegexes { get; set; } = new List<string>();
        public List<string> BlockedRedirectRegexes { get; set; } = new List<string>();

        public Func<RemoteRedirectContext, bool?>? AuthorizeRequest { get; set; }

        internal Func<string, CancellationToken, Task<IPAddress[]>>? DnsResolver { get; set; }

        public bool IsAllowedScheme(Uri? uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (RequireHttps)
                return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        internal bool Evaluate(RemoteRedirectContext context, out string? denyReason)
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
                var hasInitialAllowList = (AllowedDomains?.Count ?? 0) > 0 || (AllowedRegexes?.Count ?? 0) > 0;
                allowed = !hasInitialAllowList || MatchesAnyDomain(AllowedDomains, host) || MatchesAnyRegex(AllowedRegexes, url, matchOnTimeout: false);
            }
            else
            {
                allowed =
                    (context.IsSignedRequest && AllowAllSignedRedirects) ||
                    (AllowSameHostRedirects && host.Equals(context.OriginalUri.Host, StringComparison.OrdinalIgnoreCase)) ||
                    MatchesAnyDomain(AllowedRedirectDomains, host) ||
                    MatchesAnyDomain(AllowedDomains, host) ||
                    MatchesAnyRegex(AllowedRedirectRegexes, url, matchOnTimeout: false) ||
                    MatchesAnyRegex(AllowedRegexes, url, matchOnTimeout: false);
            }

            if (allowed)
            {
                if (MatchesAnyDomain(BlockedDomains, host) ||
                    MatchesAnyRegex(BlockedRegexes, url, matchOnTimeout: true) ||
                    (context.IsRedirect && (MatchesAnyDomain(BlockedRedirectDomains, host) || MatchesAnyRegex(BlockedRedirectRegexes, url, matchOnTimeout: true))))
                {
                    allowed = false;
                }
            }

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

        private static bool MatchesAnyDomain(List<string>? domains, string host)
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

        private static bool MatchesAnyRegex(List<string>? patterns, string url, bool matchOnTimeout)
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
