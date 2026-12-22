using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TextEncoding = System.Text.Encoding;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using ImageResizer.Configuration;
using ImageResizer.Configuration.Issues;
using ImageResizer.Plugins.RemoteReader;
using ImageResizer.Util;
using Xunit;

namespace ImageResizer.Plugins.RemoteReader.Tests {

    /// <summary>
    /// Minimal raw TcpListener-based HTTP test server that requires no URLACL/admin permissions
    /// and supports arbitrary status codes (including 308), arbitrary Location headers (including
    /// non-HTTP schemes, relative paths, and missing headers), and per-path request counting.
    /// </summary>
    internal sealed class LocalHttpTestServer : IDisposable {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _acceptLoop;
        private readonly Func<string, TestHttpResponse> _handler;
        private readonly object _lock = new object();
        private readonly List<string> _receivedPaths = new List<string>();

        public int Port { get; }
        public IPAddress BindAddress { get; }

        public LocalHttpTestServer(Func<string, TestHttpResponse> handler, IPAddress bindAddress = null) {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            BindAddress = bindAddress ?? IPAddress.Loopback;
            _listener = new TcpListener(BindAddress, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public string BaseUrl(string host = "127.0.0.1") {
            return "http://" + host + ":" + Port;
        }

        public int RequestCount {
            get { lock (_lock) return _receivedPaths.Count; }
        }

        public List<string> ReceivedPaths {
            get { lock (_lock) return new List<string>(_receivedPaths); }
        }

        private async Task AcceptLoopAsync(CancellationToken ct) {
            while (!ct.IsCancellationRequested) {
                TcpClient client;
                try {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                } catch (ObjectDisposedException) {
                    break;
                } catch (SocketException) {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client) {
            using (client) {
                try {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, TextEncoding.ASCII, false, 1024, true)) {
                        string requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (string.IsNullOrEmpty(requestLine)) return;

                        // Drain request headers
                        string line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false))) {
                        }

                        var parts = requestLine.Split(' ');
                        string path = parts.Length >= 2 ? parts[1] : "/";

                        lock (_lock) _receivedPaths.Add(path);

                        var resp = _handler(path);
                        var sb = new StringBuilder();
                        sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", resp.StatusCode, resp.ReasonPhrase);
                        sb.Append("Connection: close\r\n");
                        if (resp.Location != null) {
                            sb.AppendFormat("Location: {0}\r\n", resp.Location);
                        }
                        byte[] body = resp.Body ?? new byte[0];
                        sb.AppendFormat("Content-Type: {0}\r\n", resp.ContentType ?? "application/octet-stream");
                        sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
                        sb.Append("\r\n");

                        byte[] headerBytes = TextEncoding.ASCII.GetBytes(sb.ToString());
                        await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
                        if (body.Length > 0) {
                            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                        }
                        await stream.FlushAsync().ConfigureAwait(false);
                    }
                } catch {
                    // Ignore client disconnect errors during teardown
                }
            }
        }

        public void Dispose() {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(1000); } catch { }
            _cts.Dispose();
        }
    }

    internal sealed class TestHttpResponse {
        public int StatusCode { get; set; } = 200;
        public string ReasonPhrase { get; set; } = "OK";
        public string Location { get; set; }
        public string ContentType { get; set; } = "text/plain";
        public byte[] Body { get; set; } = new byte[0];

        public static TestHttpResponse Ok(string text) {
            return new TestHttpResponse {
                StatusCode = 200,
                ReasonPhrase = "OK",
                ContentType = "text/plain",
                Body = TextEncoding.UTF8.GetBytes(text)
            };
        }

        public static TestHttpResponse OkBytes(byte[] bytes, string contentType = "image/png") {
            return new TestHttpResponse {
                StatusCode = 200,
                ReasonPhrase = "OK",
                ContentType = contentType,
                Body = bytes
            };
        }

        public static TestHttpResponse Redirect(int statusCode, string location) {
            return new TestHttpResponse {
                StatusCode = statusCode,
                ReasonPhrase = "Redirect",
                Location = location,
                Body = TextEncoding.UTF8.GetBytes("redirecting")
            };
        }

        public static TestHttpResponse Status(int statusCode, string reason) {
            return new TestHttpResponse {
                StatusCode = statusCode,
                ReasonPhrase = reason,
                Body = TextEncoding.UTF8.GetBytes(reason)
            };
        }
    }

    public class RemoteReaderRedirectTests {
        private const string TestSigningKey = "test-signing-key-that-is-long-enough-for-hmac";

        private static RemoteReaderPlugin CreatePlugin(string remoteReaderXml) {
            var c = new Config();
            c.setConfigXmlText("<resizer>" + remoteReaderXml + "</resizer>");
            var plugin = new RemoteReaderPlugin();
            plugin.Install(c);
            return plugin;
        }

        private static Tuple<string, NameValueCollection> SignedPathAndQuery(RemoteReaderPlugin plugin, string remoteUrl) {
            string signed = plugin.CreateSignedUrl(remoteUrl, new NameValueCollection());
            int qsIdx = signed.IndexOf('?');
            string path = signed.Substring(0, qsIdx);
            var query = PathUtils.ParseQueryString(signed);
            return Tuple.Create(path, query);
        }

        private static Tuple<string, NameValueCollection> UnsignedPathAndQuery(string host, int port, string path) {
            // Human-friendly syntax: /remote/<host>:<port>/<path>
            string virtualPath = "/remote/" + host + ":" + port + path;
            return Tuple.Create(virtualPath, new NameValueCollection());
        }

        private static string ReadAllText(Stream s) {
            using (s)
            using (var reader = new StreamReader(s, TextEncoding.UTF8)) {
                return reader.ReadToEnd();
            }
        }

        private static byte[] CreateValidPngBytes(int width = 16, int height = 16) {
            using (var bmp = new Bitmap(width, height))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream()) {
                g.Clear(Color.CornflowerBlue);
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        // =====================================================================
        // A. Configuration: allowRedirects & allowedRedirects
        // =====================================================================

        [Fact]
        public void Config_AllowRedirects_IsHonored() {
            var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\" />");
            Assert.Equal(3, plugin.AllowedRedirects);
            Assert.Empty(plugin.GetIssues());
        }

        [Fact]
        public void Config_AllowRedirects_Zero_IsHonored() {
            var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"0\" />");
            Assert.Equal(0, plugin.AllowedRedirects);
            Assert.Empty(plugin.GetIssues());
        }

        [Fact]
        public void Config_AllowedRedirects_IsHonored() {
            var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowedRedirects=\"7\" />");
            Assert.Equal(7, plugin.AllowedRedirects);
            Assert.Empty(plugin.GetIssues());
        }

        [Fact]
        public void Config_AllowedRedirects_Zero_IsHonored() {
            var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowedRedirects=\"0\" />");
            Assert.Equal(0, plugin.AllowedRedirects);
            Assert.Empty(plugin.GetIssues());
        }

        [Fact]
        public void Config_BothAllowAndAllowedRedirects_DifferentValues_UsesMinimumAndReportsIssue() {
            var p1 = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"2\" allowedRedirects=\"5\" />");
            Assert.Equal(2, p1.AllowedRedirects);
            Assert.Contains(p1.GetIssues(), i => i.Severity == IssueSeverity.ConfigurationError && i.Summary.Contains("allowRedirects"));

            var p2 = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\" allowedRedirects=\"1\" />");
            Assert.Equal(1, p2.AllowedRedirects);
            Assert.Contains(p2.GetIssues(), i => i.Severity == IssueSeverity.ConfigurationError && i.Summary.Contains("allowRedirects"));
        }

        [Fact]
        public void Config_BothAllowAndAllowedRedirects_SameValue_NoConflictIssue() {
            var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"4\" allowedRedirects=\"4\" />");
            Assert.Equal(4, plugin.AllowedRedirects);
            Assert.Empty(plugin.GetIssues());
        }

        [Fact]
        public void Config_NegativeRedirectLimit_ClampedToZeroAndReportsIssue() {
            var p1 = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"-3\" />");
            Assert.Equal(0, p1.AllowedRedirects);
            Assert.Contains(p1.GetIssues(), i => i.Severity == IssueSeverity.ConfigurationError);

            var p2 = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowedRedirects=\"-1\" />");
            Assert.Equal(0, p2.AllowedRedirects);
            Assert.Contains(p2.GetIssues(), i => i.Severity == IssueSeverity.ConfigurationError);
        }

        [Fact]
        public void Config_RedirectAttributes_AreCaseInsensitive() {
            var plugin = CreatePlugin($"<REMOTEREADER signingKey=\"{TestSigningKey}\" ALLOWREDIRECTS=\"2\" />");
            Assert.Equal(2, plugin.AllowedRedirects);
        }

        // =====================================================================
        // B. Redirect limits, zero redirects, and HTTP status codes
        // =====================================================================

        [Fact]
        public void AllowRedirectsZero_NonRedirectSucceeds_NoArgumentException() {
            using (var server = new LocalHttpTestServer(_ => TestHttpResponse.Ok("direct-ok"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"0\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/img.jpg");
                var file = plugin.GetFile(pq.Item1, pq.Item2);
                Assert.Equal("direct-ok", ReadAllText(file.Open()));
            }
        }

        [Theory]
        [InlineData("allowRedirects=\"0\"")]
        [InlineData("allowedRedirects=\"0\"")]
        public async Task RedirectLimitZero_BlocksRedirect_SyncAndAsync_NeverContactsTarget(string redirectAttr) {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("secret")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.1") + "/secret"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" {redirectAttr}><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/start");
                var file = plugin.GetFile(pq.Item1, pq.Item2);
                Assert.Throws<WebException>(() => file.Open());

                var fileAsync = await plugin.GetFileAsync(pq.Item1, pq.Item2);
                await Assert.ThrowsAsync<WebException>(() => fileAsync.OpenAsync());

                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public async Task MaxRedirects_ExactBoundary_AllowedUpToLimitAndBlockedBeyond() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/hop0") return TestHttpResponse.Redirect(302, "/hop1");
                if (path == "/hop1") return TestHttpResponse.Redirect(302, "/hop2");
                if (path == "/hop2") return TestHttpResponse.Ok("reached-hop2");
                if (path == "/too-many-0") return TestHttpResponse.Redirect(302, "/too-many-1");
                if (path == "/too-many-1") return TestHttpResponse.Redirect(302, "/too-many-2");
                if (path == "/too-many-2") return TestHttpResponse.Redirect(302, "/too-many-3");
                if (path == "/too-many-3") return TestHttpResponse.Ok("should-never-reach");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"2\"><allow domain=\"127.0.0.1\" /></remotereader>");

                // 2 hops -> succeeds (sync + async)
                var okPq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/hop0");
                Assert.Equal("reached-hop2", ReadAllText(plugin.GetFile(okPq.Item1, okPq.Item2).Open()));
                var okFileAsync = await plugin.GetFileAsync(okPq.Item1, okPq.Item2);
                Assert.Equal("reached-hop2", ReadAllText(await okFileAsync.OpenAsync()));

                // 3 hops -> throws WebException and /too-many-3 is never hit (sync + async)
                var failPq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/too-many-0");
                Assert.Throws<WebException>(() => plugin.GetFile(failPq.Item1, failPq.Item2).Open());
                var failFileAsync = await plugin.GetFileAsync(failPq.Item1, failPq.Item2);
                await Assert.ThrowsAsync<WebException>(() => failFileAsync.OpenAsync());

                Assert.DoesNotContain("/too-many-3", server.ReceivedPaths);
            }
        }

        [Theory]
        [InlineData(300)]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        [InlineData(308)]
        public async Task AllRedirectStatusCodes_FollowedWhenAllowedAndBlockedWhenDenied(int statusCode) {
            using (var allowedTarget = new LocalHttpTestServer(_ => TestHttpResponse.Ok("ok-" + statusCode)))
            using (var deniedTarget = new LocalHttpTestServer(_ => TestHttpResponse.Ok("denied"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/allow") return TestHttpResponse.Redirect(statusCode, allowedTarget.BaseUrl("127.0.0.1") + "/final");
                if (path == "/deny") return TestHttpResponse.Redirect(statusCode, deniedTarget.BaseUrl("127.0.0.2") + "/secret");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\"><allow domain=\"127.0.0.1\" /></remotereader>");

                // Allowed redirect
                var allowPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/allow");
                Assert.Equal("ok-" + statusCode, ReadAllText(plugin.GetFile(allowPq.Item1, allowPq.Item2).Open()));
                var allowAsync = await plugin.GetFileAsync(allowPq.Item1, allowPq.Item2);
                Assert.Equal("ok-" + statusCode, ReadAllText(await allowAsync.OpenAsync()));

                // Denied redirect
                var denyPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/deny");
                var exSync = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(denyPq.Item1, denyPq.Item2).Open());
                Assert.Equal(403, exSync.GetHttpCode());

                var denyAsync = await plugin.GetFileAsync(denyPq.Item1, denyPq.Item2);
                var exAsync = await Assert.ThrowsAsync<ImageProcessingException>(() => denyAsync.OpenAsync());
                Assert.Equal(403, exAsync.GetHttpCode());

                Assert.Equal(0, deniedTarget.RequestCount);
            }
        }

        [Fact]
        public void Status300_WithoutLocationHeader_NotTreatedAsRedirect() {
            using (var server = new LocalHttpTestServer(_ => TestHttpResponse.Status(300, "Multiple Choices"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"0\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/choices");
                Assert.Equal("Multiple Choices", ReadAllText(plugin.GetFile(pq.Item1, pq.Item2).Open()));
            }
        }

        [Fact]
        public void RedirectLoop_StopsAtAllowedRedirects() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/a") return TestHttpResponse.Redirect(302, "/b");
                return TestHttpResponse.Redirect(302, "/a");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/a");
                Assert.Throws<WebException>(() => plugin.GetFile(pq.Item1, pq.Item2).Open());
                // 1 initial request + 3 followed redirects = 4 total requests
                Assert.Equal(4, server.RequestCount);
            }
        }

        [Fact]
        public void Redirect_MissingLocationHeader_ThrowsWebException() {
            using (var server = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, null))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/missing-loc");
                Assert.Throws<WebException>(() => plugin.GetFile(pq.Item1, pq.Item2).Open());
            }
        }

        [Fact]
        public void Redirect_RelativeAndProtocolRelativeLocations_ResolvedAndChecked() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/final") return TestHttpResponse.Ok("relative-ok");
                return TestHttpResponse.Status(404, "Not Found");
            }))
            using (var server2 = new LocalHttpTestServer(path => {
                if (path == "/dir/start") return TestHttpResponse.Redirect(302, "step1");
                if (path == "/dir/step1") return TestHttpResponse.Redirect(302, "/root-step2");
                if (path == "/root-step2") return TestHttpResponse.Redirect(302, "//127.0.0.1:" + server.Port + "/final");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq = SignedPathAndQuery(plugin, server2.BaseUrl("127.0.0.1") + "/dir/start");
                Assert.Equal("relative-ok", ReadAllText(plugin.GetFile(pq.Item1, pq.Item2).Open()));
            }
        }

        [Theory]
        [InlineData("file:///C:/Windows/win.ini")]
        [InlineData("ftp://127.0.0.1/secret.jpg")]
        [InlineData("gopher://127.0.0.1:70/1")]
        public async Task Redirect_NonHttpScheme_AlwaysRejectedEvenWithAllowAllSignedRedirectsAndEvent(string badLocation) {
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, badLocation))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"true\" allowRedirects=\"5\" />");
                plugin.AllowRemoteRequest += (sender, args) => {
                    args.DenyRequest = false;
                };

                var pq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/bad-scheme");
                var exSync = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq.Item1, pq.Item2).Open());
                Assert.Equal(403, exSync.GetHttpCode());

                var fileAsync = await plugin.GetFileAsync(pq.Item1, pq.Item2);
                var exAsync = await Assert.ThrowsAsync<ImageProcessingException>(() => fileAsync.OpenAsync());
                Assert.Equal(403, exAsync.GetHttpCode());
            }
        }

        [Fact]
        public void InitialSignedRequest_NonHttpScheme_RejectedWith403() {
            var plugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" />");
            var pq = SignedPathAndQuery(plugin, "file:///C:/Windows/win.ini");
            var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq.Item1, pq.Item2));
            Assert.Equal(403, ex.GetHttpCode());
        }

        [Fact]
        public async Task Redirect_To404And403_MappedToExpectedExceptions() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/to404") return TestHttpResponse.Redirect(302, "/missing");
                if (path == "/to403") return TestHttpResponse.Redirect(302, "/forbidden");
                if (path == "/forbidden") return TestHttpResponse.Status(403, "Forbidden");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\"><allow domain=\"127.0.0.1\" /></remotereader>");

                var pq404 = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/to404");
                Assert.Throws<FileNotFoundException>(() => plugin.GetFile(pq404.Item1, pq404.Item2).Open());
                var f404Async = await plugin.GetFileAsync(pq404.Item1, pq404.Item2);
                await Assert.ThrowsAsync<FileNotFoundException>(() => f404Async.OpenAsync());

                var pq403 = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/to403");
                var httpEx = Assert.Throws<HttpException>(() => plugin.GetFile(pq403.Item1, pq403.Item2).Open());
                Assert.Equal(403, httpEx.GetHttpCode());
                var f403Async = await plugin.GetFileAsync(pq403.Item1, pq403.Item2);
                var httpExAsync = await Assert.ThrowsAsync<HttpException>(() => f403Async.OpenAsync());
                Assert.Equal(403, httpExAsync.GetHttpCode());
            }
        }

        // =====================================================================
        // C. Signed vs. Unsigned Redirect Authorization Rules
        // =====================================================================

        [Fact]
        public async Task UnsignedRequest_MultiHop_CheckedAtEveryHop() {
            using (var serverDenied = new LocalHttpTestServer(_ => TestHttpResponse.Ok("secret"), IPAddress.Parse("127.0.0.3")))
            using (var serverMid = new LocalHttpTestServer(path => {
                if (path == "/to-denied") return TestHttpResponse.Redirect(302, serverDenied.BaseUrl("127.0.0.3") + "/secret");
                return TestHttpResponse.Ok("mid-ok");
            }, IPAddress.Parse("127.0.0.2")))
            using (var serverStart = new LocalHttpTestServer(path => {
                if (path == "/good") return TestHttpResponse.Redirect(302, serverMid.BaseUrl("127.0.0.2") + "/ok");
                if (path == "/bad-hop2") return TestHttpResponse.Redirect(302, serverMid.BaseUrl("127.0.0.2") + "/to-denied");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allow domain=\"127.0.0.2\" />" +
                    "</remotereader>");

                // Hop 1 allowed (127.0.0.1 -> 127.0.0.2)
                var goodPq = UnsignedPathAndQuery("127.0.0.1", serverStart.Port, "/good");
                Assert.Equal("mid-ok", ReadAllText(plugin.GetFile(goodPq.Item1, goodPq.Item2).Open()));
                var goodAsync = await plugin.GetFileAsync(goodPq.Item1, goodPq.Item2);
                Assert.Equal("mid-ok", ReadAllText(await goodAsync.OpenAsync()));

                // Hop 1 allowed, hop 2 denied (127.0.0.1 -> 127.0.0.2 -> 127.0.0.3)
                var badPq = UnsignedPathAndQuery("127.0.0.1", serverStart.Port, "/bad-hop2");
                var exSync = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badPq.Item1, badPq.Item2).Open());
                Assert.Equal(403, exSync.GetHttpCode());

                var badAsync = await plugin.GetFileAsync(badPq.Item1, badPq.Item2);
                var exAsync = await Assert.ThrowsAsync<ImageProcessingException>(() => badAsync.OpenAsync());
                Assert.Equal(403, exAsync.GetHttpCode());

                Assert.Equal(0, serverDenied.RequestCount);
            }
        }

        [Fact]
        public void UnsignedRequest_RegexRule_CheckedOnRedirect() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/public/good") return TestHttpResponse.Redirect(302, "/public/final.jpg");
                if (path == "/public/final.jpg") return TestHttpResponse.Ok("public-img");
                if (path == "/public/escape") return TestHttpResponse.Redirect(302, "/private/secret.jpg");
                if (path == "/private/secret.jpg") return TestHttpResponse.Ok("secret-img");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    $"<allow domain=\"127.0.0.1\" regex=\"http://127.0.0.1:{server.Port}/public/.*\" />" +
                    "</remotereader>");

                var okPq = UnsignedPathAndQuery("127.0.0.1", server.Port, "/public/good");
                Assert.Equal("public-img", ReadAllText(plugin.GetFile(okPq.Item1, okPq.Item2).Open()));

                var badPq = UnsignedPathAndQuery("127.0.0.1", server.Port, "/public/escape");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badPq.Item1, badPq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.DoesNotContain("/private/secret.jpg", server.ReceivedPaths);
            }
        }

        [Fact]
        public void UnsignedRequest_CannotEscalateToOnlyWhenSignedRuleOnRedirect() {
            using (var signedOnlyTarget = new LocalHttpTestServer(_ => TestHttpResponse.Ok("signed-only"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, signedOnlyTarget.BaseUrl("127.0.0.2") + "/secret"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allow domain=\"127.0.0.2\" onlyWhenSigned=\"true\" />" +
                    "</remotereader>");

                // Unsigned request to 127.0.0.1 -> redirects to signed-only 127.0.0.2 -> DENIED
                var unsignedPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/start");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(unsignedPq.Item1, unsignedPq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(0, signedOnlyTarget.RequestCount);

                // Signed request to 127.0.0.1 -> redirects to signed-only 127.0.0.2 -> ALLOWED
                var signedPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/start");
                Assert.Equal("signed-only", ReadAllText(plugin.GetFile(signedPq.Item1, signedPq.Item2).Open()));
                Assert.Equal(1, signedOnlyTarget.RequestCount);
            }
        }

        [Fact]
        public async Task SignedRequest_AllowAllSignedRequestsTrue_DoesNotAutoAllowRedirectsByDefault() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("internal-metadata"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/meta"))) {
                // allowAllSignedRequests="true", allowAllSignedRedirects omitted (defaults to false)
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowRedirects=\"5\" />");

                var pq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/partner");
                var file = plugin.GetFile(pq.Item1, pq.Item2);
                var exSync = Assert.Throws<ImageProcessingException>(() => file.Open());
                Assert.Equal(403, exSync.GetHttpCode());

                var fileAsync = await plugin.GetFileAsync(pq.Item1, pq.Item2);
                var exAsync = await Assert.ThrowsAsync<ImageProcessingException>(() => fileAsync.OpenAsync());
                Assert.Equal(403, exAsync.GetHttpCode());

                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public async Task SignedRequest_AllowAllSignedRedirectsTrue_AllowsRedirects_StillAllowsEventToDeny() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("redirected-ok"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/img"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"true\" allowRedirects=\"5\" />");

                var pq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/start");
                Assert.Equal("redirected-ok", ReadAllText(plugin.GetFile(pq.Item1, pq.Item2).Open()));
                var asyncFile = await plugin.GetFileAsync(pq.Item1, pq.Item2);
                Assert.Equal("redirected-ok", ReadAllText(await asyncFile.OpenAsync()));

                // Event handler can still deny a redirect even when allowAllSignedRedirects="true"
                int countBefore = target.RequestCount;
                plugin.AllowRemoteRequest += (sender, args) => {
                    if (args.IsRedirect && args.RemoteUrl.Contains("127.0.0.2")) {
                        args.DenyRequest = true;
                    }
                };
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq.Item1, pq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(countBefore, target.RequestCount);
            }
        }

        [Fact]
        public void SignedRequest_AllowAllSignedRequestsTrue_CanAllowSpecificRedirectDomainsViaAllowRedirect() {
            using (var allowedCdn = new LocalHttpTestServer(_ => TestHttpResponse.Ok("cdn-ok"), IPAddress.Parse("127.0.0.2")))
            using (var blockedTarget = new LocalHttpTestServer(_ => TestHttpResponse.Ok("blocked"), IPAddress.Parse("127.0.0.3")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/to-cdn") return TestHttpResponse.Redirect(302, allowedCdn.BaseUrl("127.0.0.2") + "/pic.jpg");
                return TestHttpResponse.Redirect(302, blockedTarget.BaseUrl("127.0.0.3") + "/secret");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"false\" allowRedirects=\"5\">" +
                    "<allowRedirect domain=\"127.0.0.2\" onlyWhenSigned=\"true\" />" +
                    "</remotereader>");

                var okPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/to-cdn");
                Assert.Equal("cdn-ok", ReadAllText(plugin.GetFile(okPq.Item1, okPq.Item2).Open()));

                var badPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/to-blocked");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badPq.Item1, badPq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(0, blockedTarget.RequestCount);
            }
        }

        [Fact]
        public void AllowRedirect_OnlyAppliesToRedirects_NotInitialRequests() {
            using (var cdn = new LocalHttpTestServer(_ => TestHttpResponse.Ok("cdn-asset"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, cdn.BaseUrl("127.0.0.2") + "/asset"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allowRedirect domain=\"127.0.0.2\" />" +
                    "</remotereader>");

                // Direct initial request to 127.0.0.2 -> DENIED (only in <allowRedirect>)
                var directUnsigned = UnsignedPathAndQuery("127.0.0.2", cdn.Port, "/asset");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(directUnsigned.Item1, directUnsigned.Item2));

                var directSigned = SignedPathAndQuery(plugin, cdn.BaseUrl("127.0.0.2") + "/asset");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(directSigned.Item1, directSigned.Item2));

                // Redirect from 127.0.0.1 -> 127.0.0.2 -> ALLOWED (both unsigned and signed)
                var viaOriginUnsigned = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/start");
                Assert.Equal("cdn-asset", ReadAllText(plugin.GetFile(viaOriginUnsigned.Item1, viaOriginUnsigned.Item2).Open()));

                var viaOriginSigned = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/start");
                Assert.Equal("cdn-asset", ReadAllText(plugin.GetFile(viaOriginSigned.Item1, viaOriginSigned.Item2).Open()));
            }
        }

        [Fact]
        public void AllowRedirect_OnlyWhenSigned_EnforcesSignedVsUnsignedSeparately() {
            using (var unsignedCdn = new LocalHttpTestServer(_ => TestHttpResponse.Ok("unsigned-cdn"), IPAddress.Parse("127.0.0.2")))
            using (var signedCdn = new LocalHttpTestServer(_ => TestHttpResponse.Ok("signed-cdn"), IPAddress.Parse("127.0.0.3")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/to-unsigned-cdn") return TestHttpResponse.Redirect(302, unsignedCdn.BaseUrl("127.0.0.2") + "/a");
                return TestHttpResponse.Redirect(302, signedCdn.BaseUrl("127.0.0.3") + "/b");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allowRedirect domain=\"127.0.0.2\" />" +
                    "<allowRedirect domain=\"127.0.0.3\" onlyWhenSigned=\"true\" />" +
                    "</remotereader>");

                // Unsigned -> 127.0.0.2 allowed
                var u1 = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/to-unsigned-cdn");
                Assert.Equal("unsigned-cdn", ReadAllText(plugin.GetFile(u1.Item1, u1.Item2).Open()));

                // Unsigned -> 127.0.0.3 denied
                var u2 = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/to-signed-cdn");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(u2.Item1, u2.Item2).Open());
                Assert.Equal(0, signedCdn.RequestCount);

                // Signed -> 127.0.0.3 allowed
                var s2 = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/to-signed-cdn");
                Assert.Equal("signed-cdn", ReadAllText(plugin.GetFile(s2.Item1, s2.Item2).Open()));
                Assert.Equal(1, signedCdn.RequestCount);
            }
        }

        [Fact]
        public void AllowRule_ForRedirectsFalse_OnlyPermitsInitialRequest() {
            using (var cdn = new LocalHttpTestServer(path => {
                if (path == "/back") return TestHttpResponse.Redirect(302, "/never");
                return TestHttpResponse.Ok("cdn-ok");
            }, IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/to-self") return TestHttpResponse.Redirect(302, "/self-target");
                if (path == "/to-cdn") return TestHttpResponse.Redirect(302, cdn.BaseUrl("127.0.0.2") + "/ok");
                return TestHttpResponse.Ok("origin-target");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" forRedirects=\"false\" />" +
                    "<allowRedirect domain=\"127.0.0.2\" />" +
                    "</remotereader>");

                // Initial to 127.0.0.1 -> redirect to 127.0.0.1 is DENIED because forRedirects="false"
                var toSelf = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/to-self");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(toSelf.Item1, toSelf.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.DoesNotContain("/self-target", origin.ReceivedPaths);

                // Initial to 127.0.0.1 -> redirect to 127.0.0.2 is ALLOWED via <allowRedirect>
                var toCdn = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/to-cdn");
                Assert.Equal("cdn-ok", ReadAllText(plugin.GetFile(toCdn.Item1, toCdn.Item2).Open()));
            }
        }

        // =====================================================================
        // D. AllowRemoteRequest event metadata & control on redirects
        // =====================================================================

        [Fact]
        public void AllowRemoteRequest_InvokedAtEveryHop_WithRedirectMetadata() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/hop0") return TestHttpResponse.Redirect(302, "/hop1");
                if (path == "/hop1") return TestHttpResponse.Redirect(301, "/hop2");
                if (path == "/hop2") return TestHttpResponse.Ok("done");
                return TestHttpResponse.Status(404, "Not Found");
            })) {
                var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\" />");

                var observed = new List<Tuple<string, bool, int, string, bool>>();
                plugin.AllowRemoteRequest += (sender, args) => {
                    observed.Add(Tuple.Create(
                        args.RemoteUrl,
                        args.IsRedirect,
                        args.RedirectDepth,
                        args.OriginalRemoteUrl,
                        args.SignedRequest));
                    args.DenyRequest = false;
                };

                string startUrl = server.BaseUrl("127.0.0.1") + "/hop0";
                var pq = SignedPathAndQuery(plugin, startUrl);
                Assert.Equal("done", ReadAllText(plugin.GetFile(pq.Item1, pq.Item2).Open()));

                Assert.Equal(3, observed.Count);

                // Initial request
                Assert.Equal(startUrl, observed[0].Item1);
                Assert.False(observed[0].Item2);
                Assert.Equal(0, observed[0].Item3);
                Assert.Null(observed[0].Item4);
                Assert.True(observed[0].Item5);

                // Hop 1
                Assert.Equal(server.BaseUrl("127.0.0.1") + "/hop1", observed[1].Item1);
                Assert.True(observed[1].Item2);
                Assert.Equal(1, observed[1].Item3);
                Assert.Equal(startUrl, observed[1].Item4);
                Assert.True(observed[1].Item5);

                // Hop 2
                Assert.Equal(server.BaseUrl("127.0.0.1") + "/hop2", observed[2].Item1);
                Assert.True(observed[2].Item2);
                Assert.Equal(2, observed[2].Item3);
                Assert.Equal(startUrl, observed[2].Item4);
                Assert.True(observed[2].Item5);
            }
        }

        [Fact]
        public void AllowRemoteRequest_CanRewriteRedirectUrl_AndNonHttpRewriteIsRejected() {
            using (var server = new LocalHttpTestServer(path => {
                if (path == "/start") return TestHttpResponse.Redirect(302, "/orig-target");
                if (path == "/rewritten-target") return TestHttpResponse.Ok("rewritten-ok");
                return TestHttpResponse.Ok("orig-target-body");
            })) {
                var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\" />");
                plugin.AllowRemoteRequest += (sender, args) => {
                    args.DenyRequest = false;
                    if (args.IsRedirect && args.RemoteUrl.EndsWith("/orig-target")) {
                        args.RemoteUrl = server.BaseUrl("127.0.0.1") + "/rewritten-target";
                    }
                };

                var pq = SignedPathAndQuery(plugin, server.BaseUrl("127.0.0.1") + "/start");
                Assert.Equal("rewritten-ok", ReadAllText(plugin.GetFile(pq.Item1, pq.Item2).Open()));
                Assert.DoesNotContain("/orig-target", server.ReceivedPaths);

                // Rewriting to a non-http scheme must still be rejected
                var plugin2 = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\" />");
                plugin2.AllowRemoteRequest += (sender, args) => {
                    args.DenyRequest = false;
                    if (args.IsRedirect) args.RemoteUrl = "file:///C:/Windows/win.ini";
                };
                var pq2 = SignedPathAndQuery(plugin2, server.BaseUrl("127.0.0.1") + "/start");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin2.GetFile(pq2.Item1, pq2.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
            }
        }

        // =====================================================================
        // E. Direct GetUriStream / GetUriStreamAsync / ImageBuilder.Build
        //    (Honors AllowedRedirects + http/https scheme; does NOT enforce <allow> rules)
        // =====================================================================

        [Fact]
        public async Task DirectGetUriStream_FollowsRedirectsWithoutAllowRules_AndHonorsMaxRedirects() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("direct-stream-ok"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/img"))) {
                // Installed with restrictive config (no <allow> rules, allowAllSignedRedirects="false")
                var plugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"2\" />");

                // Direct GetUriStream / GetUriStreamAsync succeeds across hosts without <allow> rules
                Assert.Equal("direct-stream-ok", ReadAllText(plugin.GetUriStream(new Uri(origin.BaseUrl("127.0.0.1") + "/start"))));
                Assert.Equal("direct-stream-ok", ReadAllText(await plugin.GetUriStreamAsync(new Uri(origin.BaseUrl("127.0.0.1") + "/start"))));

                // Honors maxRedirects=0 parameter without throwing ArgumentException
                Assert.Throws<WebException>(() => plugin.GetUriStream(new Uri(origin.BaseUrl("127.0.0.1") + "/start"), maxRedirects: 0));
                await Assert.ThrowsAsync<WebException>(() => plugin.GetUriStreamAsync(new Uri(origin.BaseUrl("127.0.0.1") + "/start"), maxRedirects: 0));

                // Honors AllowedRedirects=0 from config
                var noRedirectPlugin = CreatePlugin($"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"0\" />");
                Assert.Throws<WebException>(() => noRedirectPlugin.GetUriStream(new Uri(origin.BaseUrl("127.0.0.1") + "/start")));
            }
        }

        [Fact]
        public async Task DirectGetUriStream_RejectsNonHttpSchemesOnInitialAndRedirect() {
            var plugin = new RemoteReaderPlugin(); // Not installed (c == null)
            Assert.Throws<NotSupportedException>(() => plugin.GetUriStream(new Uri("file:///C:/Windows/win.ini")));
            await Assert.ThrowsAsync<NotSupportedException>(() => plugin.GetUriStreamAsync(new Uri("ftp://127.0.0.1/test.jpg")));

            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, "file:///C:/Windows/win.ini"))) {
                Assert.Throws<WebException>(() => plugin.GetUriStream(new Uri(origin.BaseUrl("127.0.0.1") + "/bad")));
                await Assert.ThrowsAsync<WebException>(() => plugin.GetUriStreamAsync(new Uri(origin.BaseUrl("127.0.0.1") + "/bad")));
            }
        }

        [Fact]
        public void EndToEnd_ImageBuilder_ResizesImageThroughRedirect() {
            byte[] png = CreateValidPngBytes(32, 32);
            using (var cdn = new LocalHttpTestServer(_ => TestHttpResponse.OkBytes(png, "image/png"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, cdn.BaseUrl("127.0.0.2") + "/pic.png"))) {
                var c = new Config();
                c.setConfigXmlText(
                    $"<resizer><remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"3\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allowRedirect domain=\"127.0.0.2\" />" +
                    "</remotereader></resizer>");
                var plugin = new RemoteReaderPlugin();
                plugin.Install(c);

                // 1. Via VirtualImageProvider (enforces allow rules on every hop)
                var pq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/pic.png");
                var vf = plugin.GetFile(pq.Item1, pq.Item2);
                using (var dest = new MemoryStream()) {
                    c.CurrentImageBuilder.Build(vf, dest, new ResizeSettings("width=10&height=10&format=png"));
                    dest.Position = 0;
                    using (var img = Image.FromStream(dest)) {
                        Assert.Equal(10, img.Width);
                        Assert.Equal(10, img.Height);
                    }
                }

                // 2. Via ImageBuilder.Build("http://...") directly (BuilderExtension.GetStream — does not enforce <allow>)
                using (var dest2 = new MemoryStream()) {
                    c.CurrentImageBuilder.Build(origin.BaseUrl("127.0.0.1") + "/pic.png", dest2, new ResizeSettings("width=8&height=8&format=png"));
                    dest2.Position = 0;
                    using (var img = Image.FromStream(dest2)) {
                        Assert.Equal(8, img.Width);
                        Assert.Equal(8, img.Height);
                    }
                }
            }
        }

        // =====================================================================
        // F. Additional Security & Edge-Case Tests
        // =====================================================================

        [Fact]
        public void UnsignedRequest_WithAllowAllSignedRedirectsTrue_StillDeniedOnUnlistedRedirect() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("secret"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/secret"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"true\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "</remotereader>");

                var unsignedPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/start");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(unsignedPq.Item1, unsignedPq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public void Redirect_UserinfoHostConfusion_Denied() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("secret"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(_ => TestHttpResponse.Redirect(302, "http://127.0.0.1@127.0.0.2:" + target.Port + "/secret"))) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "</remotereader>");

                var pq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/start");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq.Item1, pq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(0, target.RequestCount);
            }
        }

        [Fact]
        public void Redirect_WildcardDomainRule_MatchesSubdomainOnly() {
            using (var targetAllowed = new LocalHttpTestServer(_ => TestHttpResponse.Ok("wildcard-ok"), IPAddress.Parse("127.0.0.2")))
            using (var targetDenied = new LocalHttpTestServer(_ => TestHttpResponse.Ok("denied"), IPAddress.Parse("127.0.0.3")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/good") return TestHttpResponse.Redirect(302, targetAllowed.BaseUrl("127.0.0.2") + "/ok");
                if (path == "/bad-suffix") return TestHttpResponse.Redirect(302, targetDenied.BaseUrl("127.0.0.3") + "/no");
                if (path == "/bad-spoof") return TestHttpResponse.Redirect(302, "http://evil-example.com/a.jpg");
                return TestHttpResponse.Redirect(302, "http://example.com/a.jpg");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allowRedirect domain=\"*.0.0.2\" />" +
                    "<allowRedirect domain=\"*.example.com\" />" +
                    "</remotereader>");

                var goodPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/good");
                Assert.Equal("wildcard-ok", ReadAllText(plugin.GetFile(goodPq.Item1, goodPq.Item2).Open()));

                var badSuffixPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/bad-suffix");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badSuffixPq.Item1, badSuffixPq.Item2).Open());
                Assert.Equal(0, targetDenied.RequestCount);

                // Must not match evil-example.com or bare example.com for *.example.com
                var badSpoofPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/bad-spoof");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badSpoofPq.Item1, badSpoofPq.Item2).Open());

                var badBarePq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/bad-bare");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badBarePq.Item1, badBarePq.Item2).Open());
            }
        }

        [Fact]
        public void AllowRedirect_RegexAndSignedRule_EnforcedOnRedirect() {
            using (var target = new LocalHttpTestServer(path => {
                if (path == "/cdn/allowed.jpg") return TestHttpResponse.Ok("regex-redirect-ok");
                return TestHttpResponse.Ok("regex-redirect-denied");
            }, IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/ok") return TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/cdn/allowed.jpg");
                return TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/other/blocked.jpg");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    $"<allowRedirect domain=\"127.0.0.2\" regex=\"http://127\\.0\\.0\\.2:{target.Port}/cdn/.*\" onlyWhenSigned=\"true\" />" +
                    "</remotereader>");

                // Signed + matches regex -> ALLOWED
                var okSigned = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/ok");
                Assert.Equal("regex-redirect-ok", ReadAllText(plugin.GetFile(okSigned.Item1, okSigned.Item2).Open()));

                // Signed + does not match regex -> DENIED
                var badSigned = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/bad");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badSigned.Item1, badSigned.Item2).Open());

                // Unsigned + matches regex -> DENIED because onlyWhenSigned="true"
                var badUnsigned = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/ok");
                Assert.Throws<ImageProcessingException>(() => plugin.GetFile(badUnsigned.Item1, badUnsigned.Item2).Open());

                Assert.DoesNotContain("/other/blocked.jpg", target.ReceivedPaths);
            }
        }

        [Fact]
        public void SignedRequest_OnlyWhenSignedAllowRule_AllowsSameDomainRedirectAndBlocksOtherDomain() {
            using (var other = new LocalHttpTestServer(_ => TestHttpResponse.Ok("other"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/same") return TestHttpResponse.Redirect(302, "/v2");
                if (path == "/v2") return TestHttpResponse.Ok("same-domain-ok");
                return TestHttpResponse.Redirect(302, other.BaseUrl("127.0.0.2") + "/x");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"false\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" onlyWhenSigned=\"true\" />" +
                    "</remotereader>");

                var samePq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/same");
                Assert.Equal("same-domain-ok", ReadAllText(plugin.GetFile(samePq.Item1, samePq.Item2).Open()));

                var otherPq = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/other");
                var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(otherPq.Item1, otherPq.Item2).Open());
                Assert.Equal(403, ex.GetHttpCode());
                Assert.Equal(0, other.RequestCount);
            }
        }

        // =====================================================================
        // G. <deny>, <denyRedirect>, requireHttps, Regex timeout
        // =====================================================================

        [Fact]
        public void DenyRule_OverridesAllowAndAllowAllSignedRequests() {
            using (var denied = new LocalHttpTestServer(_ => TestHttpResponse.Ok("nope"), IPAddress.Parse("127.0.0.2")))
            using (var allowed = new LocalHttpTestServer(path => {
                if (path == "/to-denied") return TestHttpResponse.Redirect(302, denied.BaseUrl("127.0.0.2") + "/secret");
                return TestHttpResponse.Ok("ok");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"true\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allow domain=\"127.0.0.2\" />" +
                    "<deny domain=\"127.0.0.2\" />" +
                    "</remotereader>");

                // Initial signed request to denied host -> 403
                var initDenied = SignedPathAndQuery(plugin, denied.BaseUrl("127.0.0.2") + "/secret");
                Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(initDenied.Item1, initDenied.Item2)).GetHttpCode());

                // Initial allowed, redirect to denied host -> 403 (overrides allowAllSignedRedirects & <allow>)
                var redirDenied = SignedPathAndQuery(plugin, allowed.BaseUrl("127.0.0.1") + "/to-denied");
                Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(redirDenied.Item1, redirDenied.Item2).Open()).GetHttpCode());
                Assert.Equal(0, denied.RequestCount);
            }
        }

        [Fact]
        public void DenyRedirect_BlocksRedirectsOnly_AndDenyForRedirectsFalse_BlocksInitialOnly() {
            using (var target = new LocalHttpTestServer(_ => TestHttpResponse.Ok("target"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/to-target") return TestHttpResponse.Redirect(302, target.BaseUrl("127.0.0.2") + "/x");
                return TestHttpResponse.Ok("origin");
            })) {
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowRedirects=\"5\">" +
                    "<allow domain=\"127.0.0.1\" />" +
                    "<allow domain=\"127.0.0.2\" />" +
                    "<denyRedirect domain=\"127.0.0.2\" />" +
                    "</remotereader>");

                // Direct request to 127.0.0.2 is ALLOWED (<denyRedirect> only applies to redirects)
                var directPq = UnsignedPathAndQuery("127.0.0.2", target.Port, "/x");
                Assert.Equal("target", ReadAllText(plugin.GetFile(directPq.Item1, directPq.Item2).Open()));

                // Redirect from 127.0.0.1 -> 127.0.0.2 is DENIED
                var redirPq = UnsignedPathAndQuery("127.0.0.1", origin.Port, "/to-target");
                Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(redirPq.Item1, redirPq.Item2).Open()).GetHttpCode());
                Assert.Equal(1, target.RequestCount);
            }
        }

        [Fact]
        public void RequireHttps_BlocksHttpInitialAndDirectGetUriStream_AllowsHttpsAtGetFile() {
            var plugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" requireHttps=\"true\" />");
            Assert.True(plugin.RequireHttps);

            // HTTP initial request -> 403
            var httpPq = SignedPathAndQuery(plugin, "http://example.com/img.jpg");
            Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(httpPq.Item1, httpPq.Item2)).GetHttpCode());

            // HTTPS initial request -> accepted by GetFile
            var httpsPq = SignedPathAndQuery(plugin, "https://example.com/img.jpg");
            var vf = plugin.GetFile(httpsPq.Item1, httpsPq.Item2);
            Assert.NotNull(vf);

            // AllowRemoteRequest rewriting https -> http -> still rejected with 403
            var plugin2 = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" requireHttps=\"true\" />");
            plugin2.AllowRemoteRequest += (s, args) => {
                args.RemoteUrl = "http://example.com/downgraded.jpg";
            };
            var httpsPq2 = SignedPathAndQuery(plugin2, "https://example.com/img.jpg");
            Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin2.GetFile(httpsPq2.Item1, httpsPq2.Item2)).GetHttpCode());

            // Direct GetUriStream with http -> NotSupportedException
            Assert.Throws<NotSupportedException>(() => plugin.GetUriStream(new Uri("http://example.com/img.jpg")));
        }

        [Fact]
        public void RegexTimeout_CatastrophicBacktracking_FailsClosedQuickly() {
            // Evil backtracking regex: (a+)+b against many 'a's followed by '!'
            string evilInput = "http://example.com/" + new string('a', 40) + "!";

            // In <allow>: timeout fails closed -> DENIED (403)
            var allowPlugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\">" +
                "<allow regex=\"http://example\\.com/(a+)+b\" />" +
                "</remotereader>");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var pq1 = SignedPathAndQuery(allowPlugin, evilInput);
            Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => allowPlugin.GetFile(pq1.Item1, pq1.Item2)).GetHttpCode());
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 3000, "Allow regex did not time out promptly: " + sw.ElapsedMilliseconds + "ms");

            // In <deny>: timeout fails closed -> DENIED (403) even when allowAllSignedRequests="true"
            var denyPlugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\">" +
                "<deny regex=\"http://example\\.com/(a+)+b\" />" +
                "</remotereader>");
            sw.Restart();
            var pq2 = SignedPathAndQuery(denyPlugin, evilInput);
            Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => denyPlugin.GetFile(pq2.Item1, pq2.Item2)).GetHttpCode());
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 3000, "Deny regex did not time out promptly: " + sw.ElapsedMilliseconds + "ms");
        }

        // =====================================================================
        // H. Private / Internal IP Blocking (IPv4 + IPv6 RFC 6890)
        // =====================================================================

        [Theory]
        // Private / reserved IPv4
        [InlineData("0.0.0.0", true)]
        [InlineData("0.1.2.3", true)]
        [InlineData("10.0.0.1", true)]
        [InlineData("10.255.255.255", true)]
        [InlineData("100.64.0.1", true)]
        [InlineData("100.127.255.254", true)]
        [InlineData("127.0.0.1", true)]
        [InlineData("127.255.255.254", true)]
        [InlineData("169.254.169.254", true)] // Cloud IMDS
        [InlineData("169.254.170.2", true)]   // ECS metadata
        [InlineData("172.16.0.1", true)]
        [InlineData("172.31.255.254", true)]
        [InlineData("192.0.0.1", true)]
        [InlineData("192.0.2.1", true)]
        [InlineData("192.168.0.1", true)]
        [InlineData("192.168.255.254", true)]
        [InlineData("198.18.0.1", true)]
        [InlineData("198.19.255.254", true)]
        [InlineData("198.51.100.1", true)]
        [InlineData("203.0.113.1", true)]
        [InlineData("224.0.0.1", true)]
        [InlineData("240.0.0.1", true)]
        [InlineData("255.255.255.255", true)]
        // Public IPv4 boundaries
        [InlineData("1.1.1.1", false)]
        [InlineData("8.8.8.8", false)]
        [InlineData("9.255.255.255", false)]
        [InlineData("11.0.0.1", false)]
        [InlineData("100.63.255.255", false)]
        [InlineData("100.128.0.1", false)]
        [InlineData("172.15.255.255", false)]
        [InlineData("172.32.0.1", false)]
        [InlineData("192.167.255.255", false)]
        [InlineData("192.169.0.1", false)]
        // Private / reserved IPv6
        [InlineData("::", true)]
        [InlineData("::1", true)]
        [InlineData("::ffff:127.0.0.1", true)]
        [InlineData("::ffff:169.254.169.254", true)]
        [InlineData("::ffff:10.0.0.1", true)]
        [InlineData("::ffff:192.168.1.1", true)]
        [InlineData("64:ff9b::169.254.169.254", true)] // NAT64
        [InlineData("64:ff9b:1::10.0.0.1", true)]      // Local NAT64
        [InlineData("100::1", true)]                    // Discard
        [InlineData("fc00::1", true)]                   // ULA
        [InlineData("fd00:ec2::254", true)]             // AWS IPv6 IMDS
        [InlineData("fe80::1", true)]                   // Link-local
        [InlineData("fec0::1", true)]                   // Deprecated site-local
        [InlineData("ff02::1", true)]                   // Multicast
        [InlineData("2001::1", true)]                   // Teredo
        [InlineData("2001:2::1", true)]                 // Benchmarking
        [InlineData("2001:10::1", true)]                // ORCHID
        [InlineData("2001:20::1", true)]                // ORCHIDv2
        [InlineData("2001:db8::1", true)]               // Documentation
        [InlineData("2002:7f00:0001::1", true)]         // 6to4 -> 127.0.0.1
        // Public IPv6
        [InlineData("2606:4700:4700::1111", false)]
        [InlineData("2001:4860:4860::8888", false)]
        [InlineData("::ffff:8.8.8.8", false)]
        public void RemoteIpValidator_ClassifiesAllIPv4AndIPv6RangesCorrectly(string ipString, bool expectedPrivate) {
            var ip = IPAddress.Parse(ipString);
            Assert.Equal(expectedPrivate, RemoteIpValidator.IsPrivateOrReserved(ip));
        }

        [Theory]
        [InlineData("http://127.0.0.1/img.jpg")]
        [InlineData("http://169.254.169.254/latest/meta-data/")]
        [InlineData("http://10.0.0.5/internal.jpg")]
        [InlineData("http://[::1]/img.jpg")]
        [InlineData("http://[::ffff:169.254.169.254]/latest/meta-data/")]
        [InlineData("http://[fd00:ec2::254]/latest/meta-data/")]
        [InlineData("http://2130706433/decimal-loopback.jpg")] // 127.0.0.1 in decimal
        public void BlockPrivateNetworks_RejectsPrivateIpLiteralsImmediately(string url) {
            var plugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" blockPrivateNetworks=\"true\" />");
            Assert.True(plugin.BlockPrivateNetworks);

            var pq = SignedPathAndQuery(plugin, url);
            var ex = Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq.Item1, pq.Item2));
            Assert.Equal(403, ex.GetHttpCode());
        }

        [Fact]
        public async Task BlockPrivateNetworks_RejectsHostResolvingToPrivateOrMixedIp_SyncAndAsync() {
            var plugin = CreatePlugin(
                $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" blockPrivateNetworks=\"true\" />");

            // Host resolves to mixed public + private IP -> must reject!
            plugin.DnsResolverSync = host => new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("169.254.169.254") };
            plugin.DnsResolverAsync = host => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("fd00:ec2::254") });

            var pq = SignedPathAndQuery(plugin, "http://rebind.example.com/img.jpg");
            var vf = plugin.GetFile(pq.Item1, pq.Item2);
            Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => vf.Open()).GetHttpCode());

            var vfAsync = await plugin.GetFileAsync(pq.Item1, pq.Item2);
            Assert.Equal(403, (await Assert.ThrowsAsync<ImageProcessingException>(() => vfAsync.OpenAsync())).GetHttpCode());

            // Direct GetUriStream also blocks private networks when BlockPrivateNetworks == true
            Assert.Throws<WebException>(() => plugin.GetUriStream(new Uri("http://rebind.example.com/img.jpg")));
            await Assert.ThrowsAsync<WebException>(() => plugin.GetUriStreamAsync(new Uri("http://rebind.example.com/img.jpg")));
        }

        [Fact]
        public async Task BlockPrivateNetworks_RejectsRedirectToPrivateIpOrPrivateDnsTarget() {
            using (var internalTarget = new LocalHttpTestServer(_ => TestHttpResponse.Ok("imds-secret"), IPAddress.Parse("127.0.0.2")))
            using (var origin = new LocalHttpTestServer(path => {
                if (path == "/to-ip") return TestHttpResponse.Redirect(302, internalTarget.BaseUrl("127.0.0.2") + "/secret");
                return TestHttpResponse.Redirect(302, "http://internal-dns.example.com:" + internalTarget.Port + "/secret");
            })) {
                // Allow initial hop (we use a custom DNS resolver where "origin.test" -> public IP 93.184.216.34 isn't reachable,
                // so we test redirect rejection directly via origin on loopback when BlockPrivateNetworks is toggled on hop 1,
                // OR via AllowRemoteRequest + DNS mock).
                var plugin = CreatePlugin(
                    $"<remotereader signingKey=\"{TestSigningKey}\" allowAllSignedRequests=\"true\" allowAllSignedRedirects=\"true\" allowRedirects=\"5\" blockPrivateNetworks=\"false\" />");

                // Enable BlockPrivateNetworks on the redirect hop to simulate public origin -> private redirect target
                plugin.DnsResolverSync = host => host == "internal-dns.example.com"
                    ? new[] { IPAddress.Parse("10.0.0.5") }
                    : new[] { IPAddress.Parse("8.8.8.8") };
                plugin.DnsResolverAsync = host => Task.FromResult(plugin.DnsResolverSync(host));

                plugin.AllowRemoteRequest += (s, args) => {
                    if (args.IsRedirect) plugin.BlockPrivateNetworks = true;
                };

                // Redirect to private IP literal
                plugin.BlockPrivateNetworks = false;
                var pq1 = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/to-ip");
                Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq1.Item1, pq1.Item2).Open()).GetHttpCode());

                // Redirect to hostname resolving to 10.0.0.5 (sync & async)
                plugin.BlockPrivateNetworks = false;
                var pq2 = SignedPathAndQuery(plugin, origin.BaseUrl("127.0.0.1") + "/to-dns");
                Assert.Equal(403, Assert.Throws<ImageProcessingException>(() => plugin.GetFile(pq2.Item1, pq2.Item2).Open()).GetHttpCode());

                plugin.BlockPrivateNetworks = false;
                var vfAsync = await plugin.GetFileAsync(pq2.Item1, pq2.Item2);
                Assert.Equal(403, (await Assert.ThrowsAsync<ImageProcessingException>(() => vfAsync.OpenAsync())).GetHttpCode());

                Assert.Equal(0, internalTarget.RequestCount);
            }
        }
    }
}
