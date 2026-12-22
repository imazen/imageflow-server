



## Basic Configuration
```c#
services.AddHttpClient();

var remoteReaderServiceOptions = new RemoteReaderServiceOptions
{
    SigningKey = "ChangeMe",
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true,
        AllowSameHostRedirects = true,
        // Optionally allow redirects to specific CDN domains:
        // AllowedRedirectDomains = { "cdn.example.com", "*.s3.amazonaws.com" }
    }
}
.AddPrefix("/remote/");

services.AddImageflowRemoteReaderService(remoteReaderServiceOptions);
```

When using the default `HttpClientSelector`, `AddImageflowRemoteReaderService` automatically registers a dedicated `HttpClient` with `AllowAutoRedirect = false` (and `SocketsHttpHandler.ConnectCallback` on .NET 8+ when `BlockPrivateNetworks = true`).

### Unsigned Prefix Proxy (`DomainProxyService`)

For unsigned prefix-to-origin proxying, `DomainProxyServiceOptions.RedirectPolicy` defaults to `RequireHttps = true`, `AllowSameHostRedirects = true`, and `MaxRedirects = 5`. Set `BlockPrivateNetworks = true` for public-internet origins:

```c#
var proxyOptions = new DomainProxyServiceOptions
{
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true,
        AllowSameHostRedirects = true,
        AllowedRedirectDomains = { "cdn.example.com" }
    }
}
.AddPrefix("/origin/", "https://origin.example.com/images");

services.AddImageflowDomainProxyService(proxyOptions);
```

## Usage

```c#
// The origin file
var remoteUrl = "https://imageflow-resources.s3-us-west-2.amazonaws.com/test_inputs/imazen_400.png";
// We encode it, but this doesn't add the /remote/ prefix since that is configurable
var encodedRemoteUrl = RemoteReaderService.EncodeAndSignUrl(remoteUrl, remoteReaderKey);
// Now we add the /remote/ prefix and add some commands
var modifiedUrl = $"/remote/{encodedRemoteUrl}?width=100";
```

If we are also doing request signing (a different signing key and purpose), we would use,
```c#
var signedModifiedUrl = Imazen.Common.Helpers.Signatures.SignRequest(modifiedUrl, requestSigningKey);

//The above only works if in Startup.cs you set requestSigningKey as one of the valid keys
app.UseImageflow(new ImageflowMiddlewareOptions()
                    .SetRequestSignatureOptions(
                        new RequestSignatureOptions(SignatureRequired.ForAllRequests, 
                                new []{requestSigningKey})
                    ));
                                
```


## Configuring Redirects, Allow/Deny Rules, & Private Network Blocking

`RemoteReaderService` and `DomainProxyService` follow HTTP redirects (`300` with `Location`, `301`, `302`, `303`, `307`, `308`) manually and validate **every redirect hop** against `RedirectPolicy` (`RemoteRedirectPolicy`):

* **`MaxRedirects`** (default `5`; set to `0` to disable redirects)
* **`AllowAllSignedRedirects`** (default `false`): signing an initial URL does **not** implicitly allow redirects to arbitrary hosts unless opted in or permitted via `AllowedDomains` / `AllowedRedirectDomains` / `AllowSameHostRedirects` / `AuthorizeRequest`.
* **`AllowSameHostRedirects`** (default `false` for `RemoteReaderService`, `true` for `DomainProxyService`)
* **`RequireHttps`** (default `false` for `RemoteReaderService`, `true` for `DomainProxyService`): blocks `http://` and `https://` → `http://` downgrades.
* **`BlockPrivateNetworks`** (default `false`): on .NET 8+, enforces RFC 6890 IPv4/IPv6 private/reserved blocking inside `SocketsHttpHandler.ConnectCallback` (immune to DNS rebinding) as well as pre-connect checks.
* **`AllowedDomains` / `AllowedRedirectDomains` / `BlockedDomains` / `BlockedRedirectDomains`** and **`AllowedRegexes` / `AllowedRedirectRegexes` / `BlockedRegexes` / `BlockedRedirectRegexes`** (200ms timeout, fail-closed).

When using a custom named `HttpClient`, call `.ConfigureImageflowRemoteReaderPolicy(options.RedirectPolicy)` so `AllowAutoRedirect = false` and `SocketsHttpHandler.ConnectCallback` are configured on the primary handler:

```C#
var remoteReaderServiceOptions = new RemoteReaderServiceOptions
{
    SigningKey = "ChangeMe",
    HttpClientSelector = _ => nameof(RemoteReaderService),
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true,
        AllowSameHostRedirects = true,
        AllowedRedirectDomains = { "cdn.example.com", "*.s3.amazonaws.com" }
    }
}
.AddPrefix("/remote/");

services.AddHttpClient(nameof(RemoteReaderService))
    .ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy);

services.AddImageflowRemoteReaderService(remoteReaderServiceOptions);
```


## Add a Retry Policy for Transient Errors 
Adding the `Microsoft.Extensions.Http.Polly` nuget package to your project will make available the Polly ClientBuilderExtensions. Always chain `.ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy)` on custom named clients so `AllowAutoRedirect` stays disabled and every redirect hop is validated:

```C#
var remoteReaderServiceOptions = new RemoteReaderServiceOptions
{
    SigningKey = "ChangeMe",
    HttpClientSelector = _ => nameof(RemoteReaderService),
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true
    }
}
.AddPrefix("/remote/");

services.AddHttpClient(nameof(RemoteReaderService))
    .ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy)
    .AddTransientHttpErrorPolicy(builder => builder.RetryAsync());

services.AddImageflowRemoteReaderService(remoteReaderServiceOptions);
```

## Host-Specific Configuration
The `HttpClientSelector` accepts a uri and is expected to return the name of a configured http client (invoked on the initial URL and on every validated redirect hop). This example shows how to add an `authorization` header for a specific remote host while preserving redirect and private-network protection:

```C#
var remoteReaderServiceOptions = new RemoteReaderServiceOptions
{
    SigningKey = "ChangeMe",
    HttpClientSelector = uri =>
    {
        return uri.Host switch
        {
            "tricky.endpoint.local" => "TrickyHttpClient",
            _ => nameof(RemoteReaderService)
        };
    },
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true
    }
}
.AddPrefix("/remote/");

services.AddHttpClient(nameof(RemoteReaderService))
    .ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy);

services.AddHttpClient("TrickyHttpClient", config =>
{
    config.DefaultRequestHeaders.Add("user-agent", "Tricky Client");
    config.DefaultRequestHeaders.Add("authorization", "secret");
})
.ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy);

services.AddImageflowRemoteReaderService(remoteReaderServiceOptions);
```

## Add User Agent (required by some HTTP servers)

This is usually a good thing to do, since some HTTP servers won't respond unless you set a User Agent.

Chain `.ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy)` instead of enabling `AllowAutoRedirect = true` on `HttpClientHandler`, so redirects are controlled and validated at every hop:

```c#
var remoteReaderServiceOptions = new RemoteReaderServiceOptions
{
    SigningKey = "ChangeMe",
    HttpClientSelector = _ => "ImageFlow-DotNet-Server",
    RedirectPolicy = new RemoteRedirectPolicy
    {
        MaxRedirects = 5,
        RequireHttps = true,
        BlockPrivateNetworks = true,
        AllowSameHostRedirects = true
    }
}
.AddPrefix("/remote/");

services.AddHttpClient("ImageFlow-DotNet-Server", config =>
{
    config.DefaultRequestHeaders.Add("user-agent", "ImageFlow-DotNet-Server");
})
.ConfigureImageflowRemoteReaderPolicy(remoteReaderServiceOptions.RedirectPolicy);

services.AddImageflowRemoteReaderService(remoteReaderServiceOptions);
```

You can also impersonate a browser or specify browser compatibility, such as by using 
```c#
config.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; AcmeInc/1.0)");
```
