// Copyright (c) Imazen LLC.
// No part of this project, including this file, may be copied, modified,
// propagated, or distributed except as permitted in COPYRIGHT.txt.
// Licensed under the GNU Affero General Public License, Version 3.0.
// Commercial licenses available at http://imageresizing.net/
﻿using System;
using System.Collections.Generic;
using System.Text;
using System.Collections.Specialized;
using ImageResizer.Configuration;
using System.Net;
using ImageResizer.Util;
using System.Security.Cryptography;
using ImageResizer.Configuration.Issues;
using System.IO;
using ImageResizer.Resizing;
using System.Web;
using ImageResizer.Configuration.Xml;
using ImageResizer.ExtensionMethods;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ImageResizer.Plugins.RemoteReader {

    public class RemoteReaderPlugin : BuilderExtension, IPlugin, IVirtualImageProvider, IIssueProvider, IRedactDiagnostics, IVirtualImageProviderAsync
    {

        public Configuration.Xml.Node RedactFrom(Node resizer) {
            return resizer?.RedactAttributes("remoteReader", new[] { "signingKey" });
        }

        private static string base64UrlKey = "urlb64";

        public static string Base64UrlKey {
            get { return RemoteReaderPlugin.base64UrlKey; }
        }
        private static string hmacKey = "hmac";

        public static string HmacKey {
            get { return RemoteReaderPlugin.hmacKey; }
        }

        /// <summary>
        /// How many redirects to follow before throwing an exception. Defaults to 5.
        /// </summary>
        public int AllowedRedirects { get; set; }

        /// <summary>
        /// Optionally skip validation using Uri.IsWellFormedUriString() to prevent errors with some non-standard URLs in use
        /// </summary>
        public bool SkipUriValidation { get; set; }

        /// <summary>
        /// Set the UserAgent header for HTTP requests.
        /// </summary>
        public string UserAgent { get; set; } = "ImageResizer";

        /// <summary>
        /// When true, only https:// URLs are permitted on initial requests and redirects (blocks http:// and https->http downgrades).
        /// Defaults to false.
        /// </summary>
        public bool RequireHttps { get; set; }

        /// <summary>
        /// When true, rejects URLs whose host is or resolves to a non-public/reserved IPv4 or IPv6 address
        /// (loopback, RFC 1918 LAN, link-local/cloud metadata, CGNAT, IPv6 ULA, IPv4-mapped IPv6, etc.)
        /// on both initial requests and every redirect hop. Defaults to false.
        /// </summary>
        public bool BlockPrivateNetworks { get; set; }

        internal Func<string, IPAddress[]> DnsResolverSync { get; set; }
        internal Func<string, Task<IPAddress[]>> DnsResolverAsync { get; set; }

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);



        protected string remotePrefix = "~/remote";
        Config c;

        public RemoteReaderPlugin() {
            AllowedRedirects = 5;
            SkipUriValidation = false;
            try {
                remotePrefix = Util.PathUtils.ResolveAppRelativeAssumeAppRelative(remotePrefix);
                //Remote prefix must never end in a slash - remote.jpg syntax...
            } catch { }
        }

        /// <summary>
        /// Adds the plugin to the given configuration container
        /// </summary>
        /// <param name="c"></param>
        /// <returns></returns>
        public IPlugin Install(Configuration.Config c) {
            this.c = c;
            c.Plugins.add_plugin(this);
            c.Pipeline.PostAuthorizeRequestStart += Pipeline_PostAuthorizeRequestStart;
            c.Pipeline.RewriteDefaults += Pipeline_RewriteDefaults;
            c.Pipeline.PostRewrite += Pipeline_PostRewrite;
            // Support both documented "allowRedirects" and legacy "allowedRedirects".
            // If both are explicitly specified, use the more restrictive (lower) value.
            string allowRedirectsRaw = c.get("remoteReader.allowRedirects", null);
            string allowedRedirectsRaw = c.get("remoteReader.allowedRedirects", null);
            if (allowRedirectsRaw != null && allowedRedirectsRaw != null) {
                int a = c.get("remoteReader.allowRedirects", AllowedRedirects);
                int b = c.get("remoteReader.allowedRedirects", AllowedRedirects);
                AllowedRedirects = Math.Max(0, Math.Min(a, b));
            } else if (allowRedirectsRaw != null) {
                AllowedRedirects = Math.Max(0, c.get("remoteReader.allowRedirects", AllowedRedirects));
            } else if (allowedRedirectsRaw != null) {
                AllowedRedirects = Math.Max(0, c.get("remoteReader.allowedRedirects", AllowedRedirects));
            }
            SkipUriValidation = c.get("remoteReader.skipUriValidation", SkipUriValidation);
            UserAgent = c.get("remoteReader.userAgent", UserAgent);
            RequireHttps = c.get("remoteReader.requireHttps", RequireHttps);
            BlockPrivateNetworks = c.get("remoteReader.blockPrivateNetworks", BlockPrivateNetworks);

            return this;
        }

        void Pipeline_PostAuthorizeRequestStart(IHttpModule sender, HttpContext context) {
            if (IsRemotePath(c.Pipeline.PreRewritePath)) c.Pipeline.SkipFileTypeCheck = true;
        }

        /// <summary>
        /// Removes the plugin from the given configuration container
        /// </summary>
        /// <param name="c"></param>
        /// <returns></returns>
        public bool Uninstall(Configuration.Config c) {
            c.Plugins.remove_plugin(this);
            c.Pipeline.RewriteDefaults -= Pipeline_RewriteDefaults;
            c.Pipeline.PostAuthorizeRequestStart -= Pipeline_PostAuthorizeRequestStart;
            c.Pipeline.PostRewrite -= Pipeline_PostRewrite;
            return true;
        }

        /// <summary>
        /// Allows .Build and .LoadImage to resize remote URLs
        /// </summary>
        /// <param name="source"></param>
        /// <param name="settings"></param>
        /// <param name="disposeStream"></param>
        /// <param name="path"></param>
        /// <param name="restoreStreamPosition"></param>
        /// <returns></returns>
        protected override Stream GetStream(object source, ResizeSettings settings, ref bool disposeStream, out string path, out bool restoreStreamPosition) {
            //Turn remote URLs into URI instances
            if (source is string && (((string)source).StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    ((string)source).StartsWith("https://", StringComparison.OrdinalIgnoreCase))) {
                if (Uri.IsWellFormedUriString((string)source, UriKind.Absolute))
                    source = new Uri((string)source);

            }
            restoreStreamPosition = false;
            path = null;
            //Turn URI instances into streams
            if (source is Uri) {
                using (var s = GetUriStream(source as Uri))
                {
                    return s.CopyToMemoryStream();
                }
            }
            return null;
        }



        void Pipeline_RewriteDefaults(System.Web.IHttpModule sender, System.Web.HttpContext context, IUrlEventArgs e) {
            //Set the XXX of /remote.XXX to the real extension used by the remote file.
            //Allows the output extension and mime-type default to be determined correctly
            if (IsRemotePath(e.VirtualPath) &&
                    !string.IsNullOrEmpty(e.QueryString[Base64UrlKey])) {
                string ext = PathUtils.GetExtension(PathUtils.FromBase64UToString(e.QueryString[Base64UrlKey]));
                if (!string.IsNullOrEmpty(ext) && c.Pipeline.IsAcceptedImageType("." + ext))
                    e.VirtualPath = PathUtils.SetExtension(e.VirtualPath, ext);
            }
        }

        void Pipeline_PostRewrite(System.Web.IHttpModule sender, System.Web.HttpContext context, IUrlEventArgs e) {
            if (IsRemotePath(e.VirtualPath)) {
                //Force images to be processed - don't allow them to only cache it.
                e.QueryString["process"] = ProcessWhen.Always.ToString().ToLowerInvariant();
            }
        }


        /// <summary>
        /// Returns the currently registered RemoteReaderPlugin, or adds a new RemoteReaderPlugin automatically if one is not registered.
        /// 
        /// </summary>
        public static RemoteReaderPlugin Current {
            get {
                return Config.Current.Plugins.GetOrInstall<RemoteReaderPlugin>();
            }
        }

        /// <summary>
        /// Generates a signed domain-relative URL in the form "/app/remote.jpg.ashx?width=200&amp;urlb64=aHnSh3haSh...&amp;hmac=913f3KJGK3hj"
        /// </summary>
        /// <param name="remoteUrl"></param>
        /// <param name="settings"></param>
        /// <returns></returns>
        public string CreateSignedUrl(string remoteUrl, NameValueCollection settings) {
            settings[Base64UrlKey] = PathUtils.ToBase64U(remoteUrl);
            settings[HmacKey] = SignData(settings[Base64UrlKey]);
            return remotePrefix + ".jpg.ashx" + PathUtils.BuildQueryString(settings);
        }

        public string CreateSignedUrl(string remoteUrl, string settings) {
            return CreateSignedUrl(remoteUrl, new ResizeSettings(settings));
        }

        public string CreateSignedUrlWithKey(string remoteUrl, string settings, string key) {
            NameValueCollection s = new ResizeSettings(settings);
            s[Base64UrlKey] = PathUtils.ToBase64U(remoteUrl);
            s[HmacKey] = SignDataWithKey(s[Base64UrlKey],key);
            return remotePrefix + ".jpg.ashx" + PathUtils.BuildQueryString(s);
        }

        public string SignData(string data) {

            string key = c.get("remoteReader.signingKey", String.Empty);
            if (string.IsNullOrEmpty(key)) throw new ImageResizer.ImageProcessingException("You are required to set a passphrase for securing remote URLs. <resizer><remotereader signingKey=\"put a long and random passphrase here\" /> </resizer>");
            return SignDataWithKey(data, key);
        }
        public string SignDataWithKey(string data, string key) {

            HMACSHA256 hmac = new HMACSHA256(UTF8Encoding.UTF8.GetBytes(key));
            byte[] hash = hmac.ComputeHash(UTF8Encoding.UTF8.GetBytes(data));
            //32-byte hash is a bit overkill. Truncation doesn't weaken the integrity of the algorithm.
            byte[] shorterHash = new byte[8];
            Array.Copy(hash, shorterHash, 8);
            return PathUtils.ToBase64U(shorterHash);
        }
        /// <summary>
        /// Parses the specified path and querystring. Verifies the HMAC signature for querystring specified paths, parses the
        /// human-friendly syntax for that syntax. Verifies the URL is properly formed. Returns an object containing the remote URL,
        /// querystring remainder, and a flag stating whether the request was signed or not. Incorrectly signed requests immediately throw an exception.
        /// </summary>
        /// <param name="virtualPath"></param>
        /// <param name="query"></param>
        /// <returns></returns>
        public RemoteRequestEventArgs ParseRequest(string virtualPath, NameValueCollection query) {
            query = new NameValueCollection(query);
            if (!IsRemotePath(virtualPath)) return null;

            RemoteRequestEventArgs args = new RemoteRequestEventArgs();
            args.SignedRequest = false;
            args.QueryString = query;

            if (!string.IsNullOrEmpty(query[Base64UrlKey])) {
                string data = query[Base64UrlKey];
                string hmac = query[HmacKey];
                query.Remove(Base64UrlKey);
                query.Remove(HmacKey);
                if (String.IsNullOrEmpty(hmac))
                {
                    args.SignedRequest = false;
                    args.DenyRequest = true;
                }
                else if (SignData(data).Equals(hmac))
                {
                    args.SignedRequest = true;
                }
                else
                {
                    throw new ImageProcessingException("Invalid request! This request was not properly signed, or has been tampered with since transmission.");
                }
                args.RemoteUrl = PathUtils.FromBase64UToString(data);
            } else {
                args.RemoteUrl = "http://" + ReplaceInLeadingSegment(virtualPath.Substring(remotePrefix.Length).TrimStart('/', '\\'), "_", ".");
                args.RemoteUrl = Uri.EscapeUriString(args.RemoteUrl);
            }
            if (!SkipUriValidation && !Uri.IsWellFormedUriString(args.RemoteUrl, UriKind.Absolute))
                throw new ImageProcessingException("Invalid request! The specified Uri is invalid: " + args.RemoteUrl);
            return args;
        }

        private string ReplaceInLeadingSegment(string path, string from, string to) {
            int firstslash = path.IndexOf('/',1);
            if (firstslash < 0) firstslash = path.Length; //If no forward slashes, edit whole string.

            return path.Substring(0, firstslash).Replace(from, to) + path.Substring(firstslash);
        }


        public bool IsRemotePath(string virtualPath) {
            return (virtualPath.Length > remotePrefix.Length && 
                virtualPath.StartsWith(remotePrefix, StringComparison.OrdinalIgnoreCase)
                && (virtualPath[remotePrefix.Length] == '.' || virtualPath[remotePrefix.Length] == '/'));
        }

        public bool FileExists(string virtualPath, System.Collections.Specialized.NameValueCollection queryString) {
            return IsRemotePath(virtualPath);
        }

        /// <summary>
        /// Allows you to perform programmatic white or blacklisting of remote URLs
        /// </summary>
        public event RemoteRequest AllowRemoteRequest;

        private bool IsAllowedScheme(Uri uri) {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (RequireHttps) {
                return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            }
            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsWhitelisted(RemoteRequestEventArgs request) {
            if (c == null) return false;
            var rr = c.getNode("remotereader");
            if (rr == null) return false;

            Uri uri;
            if (!Uri.TryCreate(request.RemoteUrl, UriKind.Absolute, out uri) || !IsAllowedScheme(uri))
                return false;

            var domain = uri.Host;
            if (string.IsNullOrEmpty(domain)) return false;

            if (request.IsRedirect) {
                if (MatchesRuleNodes(rr.childrenByName("allowRedirect"), request, domain, checkForRedirects: false, matchOnRegexTimeout: false))
                    return true;
                if (MatchesRuleNodes(rr.childrenByName("allow"), request, domain, checkForRedirects: true, matchOnRegexTimeout: false))
                    return true;
                return false;
            }

            return MatchesRuleNodes(rr.childrenByName("allow"), request, domain, checkForRedirects: false, matchOnRegexTimeout: false);
        }

        private bool IsDenied(RemoteRequestEventArgs request) {
            if (c == null) return false;
            var rr = c.getNode("remotereader");
            if (rr == null) return false;

            Uri uri;
            if (!Uri.TryCreate(request.RemoteUrl, UriKind.Absolute, out uri))
                return true;

            var domain = uri.Host;
            if (string.IsNullOrEmpty(domain)) return true;

            if (request.IsRedirect) {
                if (MatchesRuleNodes(rr.childrenByName("denyRedirect"), request, domain, checkForRedirects: false, matchOnRegexTimeout: true))
                    return true;
                if (MatchesRuleNodes(rr.childrenByName("deny"), request, domain, checkForRedirects: true, matchOnRegexTimeout: true))
                    return true;
                return false;
            }

            return MatchesRuleNodes(rr.childrenByName("deny"), request, domain, checkForRedirects: false, matchOnRegexTimeout: true);
        }

        private static bool MatchesRuleNodes(IList<Node> nodes, RemoteRequestEventArgs request, string domain, bool checkForRedirects, bool matchOnRegexTimeout) {
            foreach (Node n in nodes) {
                if (checkForRedirects && !n.Attrs.Get("forRedirects", true)) continue;

                bool onlyWhenSigned = n.Attrs.Get("onlyWhenSigned", false);
                if (onlyWhenSigned && !request.SignedRequest) continue;

                bool hostMatches = false, regexMatches = false;
                string host = n.Attrs.Get("domain");
                if (!string.IsNullOrEmpty(host)) {
                    if (host.StartsWith("*.", StringComparison.OrdinalIgnoreCase))
                        hostMatches = domain.EndsWith(host.Substring(1), StringComparison.OrdinalIgnoreCase);
                    else
                        hostMatches = domain.Equals(host, StringComparison.OrdinalIgnoreCase);

                    if (!hostMatches) continue; // If any filter doesn't match, skip rule
                }

                string regex = n.Attrs.Get("regex");
                if (!string.IsNullOrEmpty(regex)) {
                    try {
                        var r = new Regex("^" + regex + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout);
                        regexMatches = r.IsMatch(request.RemoteUrl);
                    } catch (RegexMatchTimeoutException) {
                        regexMatches = matchOnRegexTimeout;
                    }
                    if (!regexMatches) continue; // If any filter doesn't match, skip rule
                }
                // If all specified filters match, rule matches.
                // This *is* supposed to be || not &&, because we already deal with non-matching filters via 'continue'.
                if (hostMatches || regexMatches) return true;
            }
            return false;
        }

        private void AuthorizeRequest(RemoteRequestEventArgs request) {
            Uri uri;
            if (!Uri.TryCreate(request.RemoteUrl, UriKind.Absolute, out uri) || !IsAllowedScheme(uri))
                throw new ImageProcessingException(403, "The specified remote URL is not permitted.");

            if (BlockPrivateNetworks && RemoteIpValidator.IsPrivateIpLiteral(uri))
                throw new ImageProcessingException(403, "The specified remote URL is not permitted.");

            if (c != null) {
                if (request.SignedRequest) {
                    bool allowAll = request.IsRedirect
                        ? c.get("remotereader.allowAllSignedRedirects", false)
                        : c.get("remotereader.allowAllSignedRequests", false);
                    if (allowAll) request.DenyRequest = false;
                }

                // Check the whitelist
                if (request.DenyRequest && IsWhitelisted(request)) request.DenyRequest = false;

                // Explicit <deny> / <denyRedirect> rules override allow rules and allowAllSigned*
                if (!request.DenyRequest && IsDenied(request)) request.DenyRequest = true;
            }

            // Fire event
            if (AllowRemoteRequest != null) AllowRemoteRequest(this, request);

            if (request.DenyRequest)
                throw new ImageProcessingException(403, "The specified remote URL is not permitted.");

            // Re-verify scheme and IP literal in case an AllowRemoteRequest handler modified RemoteUrl
            if (!Uri.TryCreate(request.RemoteUrl, UriKind.Absolute, out uri) || !IsAllowedScheme(uri))
                throw new ImageProcessingException(403, "The specified remote URL is not permitted.");

            if (BlockPrivateNetworks && RemoteIpValidator.IsPrivateIpLiteral(uri))
                throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
        }

        public IVirtualFile GetFile(string virtualPath, System.Collections.Specialized.NameValueCollection queryString) {
            RemoteRequestEventArgs request = ParseRequest(virtualPath, queryString);
            if (request == null) throw new FileNotFoundException();

            AuthorizeRequest(request);

            return new RemoteSiteFile(virtualPath, request, this);
        }

        public IEnumerable<IIssue> GetIssues() {
            List<IIssue> issues = new List<IIssue>();
            string key = c.get("remoteReader.signingKey", String.Empty);
            if (string.IsNullOrEmpty(key))
                issues.Add(new Issue("You are required to set a passphrase for securing remote URLs. Example: <resizer><remotereader signingKey=\"put a long and random passphrase here\" /> </resizer>"));

            string allowRedirectsRaw = c.get("remoteReader.allowRedirects", null);
            string allowedRedirectsRaw = c.get("remoteReader.allowedRedirects", null);
            if (allowRedirectsRaw != null && allowedRedirectsRaw != null) {
                int a = c.get("remoteReader.allowRedirects", 5);
                int b = c.get("remoteReader.allowedRedirects", 5);
                if (a != b) {
                    issues.Add(new Issue("RemoteReader",
                        "Conflicting 'allowRedirects' and 'allowedRedirects' settings on <remotereader>.",
                        "Both 'allowRedirects' (" + a + ") and 'allowedRedirects' (" + b + ") are configured with different values. The lower value will be used; please remove one of the duplicate attributes.",
                        IssueSeverity.ConfigurationError));
                }
            }
            if ((allowRedirectsRaw != null && c.get("remoteReader.allowRedirects", 0) < 0) ||
                (allowedRedirectsRaw != null && c.get("remoteReader.allowedRedirects", 0) < 0)) {
                issues.Add(new Issue("RemoteReader",
                    "Negative redirect limit configured on <remotereader>.",
                    "A negative value for 'allowRedirects' or 'allowedRedirects' is invalid and will be treated as 0 (redirects disabled).",
                    IssueSeverity.ConfigurationError));
            }
            return issues;

        }

        /// <summary>
        /// Returns a stream of the HTTP response to the specified URL with a 15 second timeout.
        /// Throws a FileNotFoundException instead of a WebException for 404 errors.
        /// Can throw a variety of exceptions: ProtocolViolationException, WebException, FileNotFoundException,
        /// SecurityException, NotSupportedException, and InvalidOperationException.
        /// Note: Direct calls to GetUriStream (and ImageBuilder.Build with a URL) honor AllowedRedirects/maxRedirects
        /// and restrict to http/https schemes, but do not enforce &lt;allow&gt;/&lt;allowRedirect&gt; or AllowRemoteRequest rules.
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="maxRedirects"></param>
        /// <returns></returns>
        public Stream GetUriStream(Uri uri, int maxRedirects = -1) {
            return GetUriStreamInternal(uri, maxRedirects, null);
        }

        /// <summary>
        /// Returns a stream of the HTTP response to the specified URL with a 15 second timeout.
        /// Throws a FileNotFoundException instead of a WebException for 404 errors.
        /// Can throw a variety of exceptions: ProtocolViolationException, WebException, FileNotFoundException,
        /// SecurityException, NotSupportedException, and InvalidOperationException.
        /// Note: Direct calls to GetUriStreamAsync honor AllowedRedirects/maxRedirects
        /// and restrict to http/https schemes, but do not enforce &lt;allow&gt;/&lt;allowRedirect&gt; or AllowRemoteRequest rules.
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="maxRedirects"></param>
        /// <returns></returns>
        public Task<Stream> GetUriStreamAsync(Uri uri, int maxRedirects = -1) {
            return GetUriStreamInternalAsync(uri, maxRedirects, null);
        }

        internal Stream GetUriStreamForRequest(RemoteRequestEventArgs originalRequest, int maxRedirects = -1) {
            return GetUriStreamInternal(new Uri(originalRequest.RemoteUrl), maxRedirects, originalRequest);
        }

        internal Task<Stream> GetUriStreamForRequestAsync(RemoteRequestEventArgs originalRequest, int maxRedirects = -1) {
            return GetUriStreamInternalAsync(new Uri(originalRequest.RemoteUrl), maxRedirects, originalRequest);
        }

        private static bool IsRedirectResponse(HttpStatusCode statusCode, string location) {
            int code = (int)statusCode;
            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) return true;
            if (code == 300 && !string.IsNullOrEmpty(location)) return true;
            return false;
        }

        private int ResolveMaxRedirects(int maxRedirects) {
            int effective = maxRedirects == -1 ? AllowedRedirects : maxRedirects;
            return effective < 0 ? 0 : effective;
        }

        private Uri ResolveAndAuthorizeRedirect(Uri currentUri, string location, int redirectDepth, int effectiveMaxRedirects, RemoteRequestEventArgs originalRequest) {
            if (redirectDepth > effectiveMaxRedirects) {
                string msg = effectiveMaxRedirects == 0
                    ? "Redirects are not allowed."
                    : "Too many automatic redirections were attempted.";
                throw new WebException(msg, WebExceptionStatus.ProtocolError);
            }

            if (string.IsNullOrEmpty(location))
                throw new WebException("Redirect response did not contain a Location header.", WebExceptionStatus.ProtocolError);

            Uri nextUri;
            if (!Uri.TryCreate(currentUri, location, out nextUri) || !nextUri.IsAbsoluteUri)
                throw new WebException("Invalid redirect Location header: " + location, WebExceptionStatus.ProtocolError);

            if (!IsAllowedScheme(nextUri)) {
                if (originalRequest != null)
                    throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
                throw new WebException("Redirect to unsupported URI scheme: " + nextUri.Scheme, WebExceptionStatus.ProtocolError);
            }

            if (originalRequest != null) {
                var redirectArgs = new RemoteRequestEventArgs {
                    RemoteUrl = nextUri.AbsoluteUri,
                    QueryString = originalRequest.QueryString != null
                        ? new NameValueCollection(originalRequest.QueryString)
                        : null,
                    SignedRequest = originalRequest.SignedRequest,
                    DenyRequest = true,
                    IsRedirect = true,
                    RedirectDepth = redirectDepth,
                    OriginalRemoteUrl = originalRequest.RemoteUrl
                };
                AuthorizeRequest(redirectArgs);
                nextUri = new Uri(redirectArgs.RemoteUrl);
            }

            return nextUri;
        }

        private void EnforcePublicNetworkSync(Uri uri, RemoteRequestEventArgs originalRequest) {
            if (!BlockPrivateNetworks) return;
            RemoteIpValidator.EnsurePublicHost(uri, DnsResolverSync, reason => {
                if (originalRequest != null)
                    throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
                throw new WebException("Blocked request to private or reserved IP address: " + reason, WebExceptionStatus.TrustFailure);
            });
        }

        private Task EnforcePublicNetworkAsync(Uri uri, RemoteRequestEventArgs originalRequest) {
            if (!BlockPrivateNetworks) return Task.FromResult(0);
            return RemoteIpValidator.EnsurePublicHostAsync(uri, DnsResolverAsync, reason => {
                if (originalRequest != null)
                    throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
                throw new WebException("Blocked request to private or reserved IP address: " + reason, WebExceptionStatus.TrustFailure);
            });
        }

        private Stream GetUriStreamInternal(Uri uri, int maxRedirects, RemoteRequestEventArgs originalRequest) {
            if (!IsAllowedScheme(uri)) {
                if (originalRequest != null)
                    throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
                throw new NotSupportedException(RequireHttps
                    ? "Only https URIs are supported."
                    : "Only http and https URIs are supported.");
            }

            int effectiveMaxRedirects = ResolveMaxRedirects(maxRedirects);
            Uri currentUri = uri;
            int redirectCount = 0;

            while (true) {
                EnforcePublicNetworkSync(currentUri, originalRequest);

                HttpWebResponse response = null;
                try {
                    response = CreateWebRequest(currentUri).GetResponse() as HttpWebResponse;
                    if (response == null)
                        throw new WebException("No HTTP response received.", WebExceptionStatus.ProtocolError);

                    string location = response.Headers["Location"];
                    if (IsRedirectResponse(response.StatusCode, location)) {
                        response.Close();
                        response = null;
                        redirectCount++;
                        currentUri = ResolveAndAuthorizeRedirect(currentUri, location, redirectCount, effectiveMaxRedirects, originalRequest);
                        continue;
                    }

                    // This is IDisposable, but only disposes the stream we are returning. So we can't dispose it, and don't need to
                    return response.GetResponseStream();
                } catch (WebException e) {
                    try {
                        HandleWebResponseException(e, currentUri);
                    } finally {
                        if (response != null) response.Close();
                    }
                    throw;
                }
            }
        }

        private async Task<Stream> GetUriStreamInternalAsync(Uri uri, int maxRedirects, RemoteRequestEventArgs originalRequest) {
            if (!IsAllowedScheme(uri)) {
                if (originalRequest != null)
                    throw new ImageProcessingException(403, "The specified remote URL is not permitted.");
                throw new NotSupportedException(RequireHttps
                    ? "Only https URIs are supported."
                    : "Only http and https URIs are supported.");
            }

            int effectiveMaxRedirects = ResolveMaxRedirects(maxRedirects);
            Uri currentUri = uri;
            int redirectCount = 0;

            while (true) {
                await EnforcePublicNetworkAsync(currentUri, originalRequest).ConfigureAwait(false);

                HttpWebResponse response = null;
                try {
                    response = await CreateWebRequest(currentUri).GetResponseAsync().ConfigureAwait(false) as HttpWebResponse;
                    if (response == null)
                        throw new WebException("No HTTP response received.", WebExceptionStatus.ProtocolError);

                    string location = response.Headers["Location"];
                    if (IsRedirectResponse(response.StatusCode, location)) {
                        response.Close();
                        response = null;
                        redirectCount++;
                        currentUri = ResolveAndAuthorizeRedirect(currentUri, location, redirectCount, effectiveMaxRedirects, originalRequest);
                        continue;
                    }

                    // This is IDisposable, but only disposes the stream we are returning. So we can't dispose it, and don't need to
                    return response.GetResponseStream();
                } catch (WebException e) {
                    try {
                        HandleWebResponseException(e, currentUri);
                    } finally {
                        if (response != null) response.Close();
                    }
                    throw;
                }
            }
        }

        private HttpWebRequest CreateWebRequest(Uri uri) {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.AutomaticDecompression = DecompressionMethods.Deflate | DecompressionMethods.GZip;
            request.Timeout = 15000; //Default to 15 seconds. Browser timeout is usually 30.
            request.AllowAutoRedirect = false;
            request.UserAgent = UserAgent;
            return request;
        }

        private void HandleWebResponseException(WebException e, Uri uri) {
            var resp = e.Response as HttpWebResponse;
            if (e.Status == WebExceptionStatus.ProtocolError && resp != null) {
                if (resp.StatusCode == HttpStatusCode.NotFound) {
                    resp.Close();
                    throw new FileNotFoundException(String.Format("404 error: \"{0}\" not found.", uri), e);
                }
                if (resp.StatusCode == HttpStatusCode.Forbidden) {
                    resp.Close();
                    throw new HttpException(403, String.Format("403 Not Authorized (from remote server) for : \"{0}\".", uri), e);
                }
            }
        }


        public Task<bool> FileExistsAsync(string virtualPath, NameValueCollection queryString)
        {
            return Task.FromResult(FileExists(virtualPath, queryString));
        }

        public Task<IVirtualFileAsync> GetFileAsync(string virtualPath, NameValueCollection queryString)
        {
            RemoteRequestEventArgs request = ParseRequest(virtualPath, queryString);
            if (request == null) throw new FileNotFoundException();

            AuthorizeRequest(request);

            return Task.FromResult<IVirtualFileAsync>(new RemoteSiteFile(virtualPath, request, this));
        }
    }

    public class RemoteSiteFile : IVirtualFile, IVirtualFileSourceCacheKey, IVirtualFileAsync {

        protected string virtualPath;
        protected RemoteReaderPlugin parent;
        private RemoteRequestEventArgs request;

        public RemoteSiteFile(string virtualPath, RemoteRequestEventArgs request, RemoteReaderPlugin parent) {
            this.virtualPath = virtualPath;
            this.request = request;
            this.parent = parent;
        }

        public string VirtualPath {
            get { return virtualPath; }
        }

        public System.IO.Stream Open() {
            using (var s = parent.GetUriStreamForRequest(this.request))
            {
                return s.CopyToMemoryStream();
            }
        }

        public string GetCacheKey(bool includeModifiedDate) {
            return this.request.RemoteUrl;
        }

        public async Task<Stream> OpenAsync()
        {
            using (var s = await parent.GetUriStreamForRequestAsync(this.request).ConfigureAwait(false))
            {
                return s.CopyToMemoryStream();
            }
        }
    }
}
