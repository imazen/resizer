Tags: plugin
Aliases: /plugins/remotetreader /plugins/remotereader
Edition: performance
Tagline: Allows images located on external servers to be securely resized and processed as if they existed locally.

# RemoteReader plugin

The RemoteReader plugin allows the ImageResizer to resize and display images that are located at any URL. Kind of like a resizing relay.

There are 3 layers of security to prevent abuse. 

1. The API signs the remote URL with HMAC SHA-256 to prevent anyone from tampering or generating them without access to the signing key.
2. A whitelist approach is taken to sites. By default, no sites are allowed. You must handle the RemoteReaderPlugin.Current.AllowRemoteRequest event to permit sites (or portions of sites) to be relayed.
4. The  plugin requires that all remote images be decoded and re-encoded. Files are never returned as-is. This ensures that the files are valid images, and prevents XSS attacks. This means that without a querystring, /remote/ image requests will not work.


## Syntax

There are two syntax options. 

1. Using a signed remote URL. (Using RemoteReaderPlugin.Current.CreateSignedUrl(remoteUrl, resizingSettings) <br />
   http://mysite.com/remote.jpg.ashx?width=100&height=200&urlb64=45b45c4a2099b...&hmac=a2099ba2099b

2. Use a human-friendly syntax where the domain name is specified as a folder. 
   http://mysite.com/remote/othersite.com/otherfolder/image.jpg?width=100&height=200

It is possible to set 'allowAllSignedRequests=true', but you must handle the RemoteReaderPlugin.Current.AllowRemoteRequest event and set args.DenyRequest=false to allow the human-friendly syntax to work.

## Installation

1. Add ImageResizer.Plugins.RemoteReader.dll to your project or run `Install-Package ImageResizer.Plugins.RemoteReader`.
2. Add `<add name="RemoteReader" />` inside `<resizer><plugins></plugins></resizer>` in Web.config.
3. Add `<remotereader signingKey="put a long and very secure key here"></remotereader>` inside `<resizer></resizer>`. Make sure the key is kept safe, and is the same across all servers in the web farm (if you're using one). This key can contain any XML-safe characters, and should be as long as possible. URLs generated with one key will not work with another.


## Configuration reference

  <configuration>
    <resizer>
      <remotereader signingKey="ag383ht23sag#laf#lafF#oyfafqewt;2twfqw" allowAllSignedRequests="false" allowAllSignedRedirects="false" allowRedirects="5" requireHttps="false" blockPrivateNetworks="false">
        <allow domain="imageresizing.net" /> <!-- XML whitelisting requires V3.2 or higher -->
        <allow domain="*.imageresizing.net" onlyWhenSigned="true"/>
        <allow domain="origin.example.com" forRedirects="false" /> <!-- Only allowed as an initial URL, not as a redirect target -->
        <allowRedirect domain="cdn.example.com" /> <!-- Allowed as a redirect target for unsigned or signed requests -->
        <allowRedirect domain="*.s3.amazonaws.com" onlyWhenSigned="true" /> <!-- Allowed as a redirect target only for signed requests -->
        <deny domain="internal.imageresizing.net" /> <!-- Overrides <allow> and allowAllSigned* -->
        <denyRedirect domain="untrusted-cdn.example.com" /> <!-- Denies redirect targets only -->
      </remotereader>
      <plugins>
        <add name="RemoteReader" />
      </plugins>
    </resizer>
  </configuration>

### Redirects and redirect authorization

Redirects (HTTP 301, 302, 303, 307, 308, and 300 with a `Location` header) are followed manually up to `allowRedirects` hops (defaults to `5`). Both `allowRedirects` and `allowedRedirects` are honored; set either to `0` to disable following redirects (if both are specified with different values, the lower value is used). Exceeding the redirect limit throws a `WebException` (HTTP 500).

Every redirect hop is re-validated before being requested:

1. **Scheme restriction:** Only `http://` and `https://` URLs are permitted (non-HTTP schemes such as `file://` or `ftp://` are always rejected with HTTP 403). Setting `requireHttps="true"` restricts both initial requests and redirect hops to `https://` only (blocking `https://` → `http://` downgrades).
2. **Private / internal network blocking (`blockPrivateNetworks="true"`):** When enabled (defaults to `false` for backwards compatibility with intranet deployments), checks IP literals and pre-connect DNS resolution on both the initial URL and every redirect hop, rejecting loopback, RFC 1918 LAN, CGNAT (`100.64.0.0/10`), link-local / cloud metadata (`169.254.0.0/16`, `fd00:ec2::254`), IPv6 ULA (`fc00::/7`), IPv4-mapped IPv6 (`::ffff:0:0/96`), NAT64 (`64:ff9b::/96`), 6to4, Teredo, multicast, and reserved ranges. Note: on .NET Framework 4.7.2, `HttpWebRequest` performs its own internal DNS lookup at connect time, so pair `blockPrivateNetworks="true"` with domain allowlists and/or egress firewall rules if you need defense against DNS rebinding or globally-routable internal IPv6 subnets.
3. **Signed vs. unsigned redirect rules:**
   * Setting `allowAllSignedRequests="true"` authorizes the **initial** signed URL only; it does **not** automatically permit arbitrary redirect targets. To allow signed requests to redirect to any HTTP/HTTPS URL, explicitly set `allowAllSignedRedirects="true"` (defaults to `false`).
   * `<allow>` rules apply to both initial requests and redirect targets (respecting `onlyWhenSigned="true|false"`), unless `forRedirects="false"` is set on the rule.
   * `<allowRedirect>` rules apply **only** to redirect targets (also supporting `domain`, `regex`, and `onlyWhenSigned="true|false"`), allowing separate redirect policies for signed and unsigned requests.
   * `<deny>` and `<denyRedirect>` rules override `<allow>`, `<allowRedirect>`, `allowAllSignedRequests`, and `allowAllSignedRedirects` (supporting `domain`, `regex`, `onlyWhenSigned`, and `forRedirects="false"` on `<deny>`). All regex rules use a 200ms match timeout (failing closed on timeout).
   * The `AllowRemoteRequest` event is invoked on every redirect hop with `args.IsRedirect == true`, `args.RedirectDepth` (1-based), `args.OriginalRemoteUrl`, `args.SignedRequest`, and `args.RemoteUrl`, so event handlers can allow or deny redirects programmatically.
4. **Direct API calls (`GetUriStream` / `GetUriStreamAsync` and `ImageBuilder.Build("http://...")`):** Direct programmatic calls to `GetUriStream`, `GetUriStreamAsync`, and `ImageBuilder.Build` with a URL honor `AllowedRedirects`/`maxRedirects`, `RequireHttps`, `BlockPrivateNetworks`, and `http`/`https` scheme restriction, but do **not** enforce `<allow>`, `<allowRedirect>`, `<deny>`, `<denyRedirect>`, `allowAllSignedRedirects`, or `AllowRemoteRequest` rules (those apply to HTTP requests handled via `RemoteReaderPlugin` as a virtual image provider).

## Exceptions

404 errors are turned into FileNotFoundExceptions, which are turned back into 404 errors in the URL API. 
403 errors are turned into 403 HttpExceptions.

All other exceptions are WebExceptions

## Example event handler for whitelisting part of a website for relay

`AllowRemoteRequest` is raised for both the initial request (`args.IsRedirect == false`) and every redirect hop (`args.IsRedirect == true`, `args.RedirectDepth >= 1`, `args.OriginalRemoteUrl` set to the initial URL):

    using ImageResizer.Plugins.RemoteReader;
    
    protected void Application_Start(object sender, EventArgs e) {
      RemoteReaderPlugin.Current.AllowRemoteRequest += Current_AllowRemoteRequest;
    }

    static void Current_AllowRemoteRequest(object sender, RemoteRequestEventArgs args) {
      if (args.RemoteUrl.StartsWith("https://atrustedwebsite.com/photos/", StringComparison.OrdinalIgnoreCase))
        args.DenyRequest = false;

      // Example: allow redirects to a trusted CDN only when the original request was signed
      if (args.IsRedirect && args.SignedRequest &&
          args.RemoteUrl.StartsWith("https://cdn.atrustedwebsite.com/", StringComparison.OrdinalIgnoreCase))
        args.DenyRequest = false;
    }
  
  
## Example code for generating a signed URL

    using ImageResizer.Plugins.RemoteReader;
    
    img1.ImageUrl = RemoteReaderPlugin.Current.CreateSignedUrl("http://atrustedwebsite.com/photos/leaf.jpg", 
                                          new ResizeSettings("width=200&height=100"));
    //For the following to work, allowAllSignedRequests must be true
    img2.ImageUrl = RemoteReaderPlugin.Current.CreateSignedUrl("http://arandomwebsite.com/photos/leaf.jpg", 
                                          new ResizeSettings("width=200&height=100"));

## Limitations of human-friendly syntax

The human-friendly syntax always uses HTTP (not HTTPS). If the remote server requires HTTPS, you must use the signed URL approach (`CreateSignedUrl()`), which preserves the full URL including the scheme.

The human-friendly syntax also has to go through the IIS and ASP.NET request filtering/normalization system, which may cause issues if your URLs have special characters or spaces.

In 3.1.5 and higher, spaces are supported in URLs, but to support '+' characters in remote URLs, you have to [make a change in Web.config](http://stackoverflow.com/questions/1453218/is-enabling-double-escaping-dangerous), as IIS considers '+' dangerous by default ... for unknown reasons.

    <system.webServer>
        <security>
            <requestFiltering allowDoubleEscaping="True"/>
        </security>
    </system.webServer>

## Proxy auto-detection

.NET automatically attempts to detect the proxy configuration each time the application starts. To prevent this (often) unnecessary 2-10 second delay, you can disable proxy detection in web.config (below).

    <configuration>
      <system.net>
        <defaultProxy enabled="false">
        </defaultProxy>
      </system.net>
    </configuration>

## Version history

### v4.3 (current)

* All .NET Framework projects now target .NET 4.7.2 (previously 4.5/4.5.2).
* Both `allowRedirects` and `allowedRedirects` configuration attributes are now honored, and setting either to `0` disables redirects without throwing `ArgumentException`.
* Redirects are now followed manually and re-validated against allow rules (`<allow>`, `<allowRedirect>`, `allowAllSignedRedirects`, `AllowRemoteRequest`, and `http`/`https` scheme checks) on every hop.

### v4.2.8 and prior

This plugin has been stable since its initial release. No breaking changes.
