using System;
using System.Collections.Generic;

namespace Imageflow.Server.Storage.RemoteReader
{
    public class RemoteReaderServiceOptions
    {
        internal readonly List<string> Prefixes = new List<string>();
        public string SigningKey { get; set; }
        
        /// <summary>
        /// Sometimes you need to support multiple signing keys; either for different users or for
        /// phasing out a leaked key. Trying multiple keys during each request adds a bit a processing time;
        /// benchmark performance if you have many.
        /// </summary>
        public IEnumerable<string> SigningKeys { get; set; }
        public bool IgnorePrefixCase { get; set; }

        internal static readonly Func<Uri, string> DefaultHttpClientSelector = _ => "";

        public Func<Uri, string> HttpClientSelector { get; set; } = DefaultHttpClientSelector;

        /// <summary>
        /// Controls redirect limits, scheme enforcement, domain/regex allow and deny rules, and private-network SSRF protection.
        /// Defaults to MaxRedirects = 5, AllowAllSignedRedirects = false, RequireHttps = false, BlockPrivateNetworks = false.
        /// </summary>
        public RemoteRedirectPolicy RedirectPolicy { get; set; } = new RemoteRedirectPolicy();

        internal bool UseRegisteredSafeDefaultClient { get; set; }

        public RemoteReaderServiceOptions AddPrefix(string prefix)
        {
            prefix = prefix.TrimStart('/').TrimEnd('/');
            if (prefix.Length == 0)
            {
                throw new ArgumentException("Prefix cannot be /", nameof(prefix));
            }

            prefix = '/' + prefix + '/';

            Prefixes.Add(prefix);
            return this;
        }
    }
}
