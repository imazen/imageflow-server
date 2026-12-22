
using Imageflow.Server.Storage.RemoteReader;

public class DomainProxyServiceOptions
{
    public List<DomainProxyPrefix> Prefixes { get; set; } = new List<DomainProxyPrefix>();

    public string DefaultHttpClientName { get; set; } = "default";

    /// <summary>
    /// Redirect and SSRF policy for proxied origin requests.
    /// Defaults to MaxRedirects = 5, RequireHttps = true, AllowSameHostRedirects = true, BlockPrivateNetworks = false.
    /// </summary>
    public RemoteRedirectPolicy RedirectPolicy { get; set; } = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        AllowSameHostRedirects = true
    };

    internal bool UseRegisteredSafeDefaultClient { get; set; }

    public DomainProxyServiceOptions()
    {
        Prefixes = new List<DomainProxyPrefix>();
    }
    public DomainProxyServiceOptions AddPrefix(string prefix, string remoteUriBase, bool ignorePrefixCase, string? httpClientName = null)
    {
        Prefixes.Add(new DomainProxyPrefix(prefix, remoteUriBase, ignorePrefixCase, httpClientName));
        return this;
    }

    public DomainProxyServiceOptions AddPrefix(string prefix, string remoteUriBase)
    {
        Prefixes.Add(new DomainProxyPrefix(prefix, remoteUriBase, true, null));
        return this;
    }
}
