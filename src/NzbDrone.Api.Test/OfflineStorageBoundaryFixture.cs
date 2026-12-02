using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.MediaFiles.EpisodeImport;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Tv;
using Sonarr.Api.V3.OfflineStorage;
using Sonarr.Http.Authentication;

namespace NzbDrone.Api.Test
{
    [TestFixture]
    [NonParallelizable]
    public class OfflineStorageBoundaryFixture
    {
        private const string Id = "31313131313131313131313131313131";
        private const string External = "tvdb:1234";
        private readonly OfflineHold _arm = new OfflineHold(new OfflineSource("sonarr", 14, External), new OfflineScope("season", 2), new string('a', 64), 1, true, null);
        private OfflineStorageHolds _holds;
        private Mock<IConfigRepository> _data;
        private string _saved;

        [SetUp]
        public void SetUp()
        {
            _saved = null;
            _data = new Mock<IConfigRepository>();
            _data.Setup(x => x.Get("offline_storage_holds_v1")).Returns(() => _saved == null ? null : new Config { Value = _saved });
            _data.Setup(x => x.Upsert("offline_storage_holds_v1", It.IsAny<string>()))
                .Returns((string k, string v) =>
                {
                    _saved = v;
                    return new Config { Value = v };
                });
            _holds = new OfflineStorageHolds(_data.Object);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Holds_drain_active_operations_and_survive_restart(bool import)
        {
            var online = new OfflineItem(15, "other", 1, 9);
            var covered = new OfflineItem(14, External, 2, 11);
            using (_holds.Admit(new[] { covered }, import))
            {
                Assert.That(_holds.Apply(Id, _arm), Is.False);
            }

            Assert.That(_holds.Apply(Id, _arm), Is.True);

            var restarted = new OfflineStorageHolds(_data.Object);
            Assert.That(restarted.Apply(Id, _arm), Is.True);
            Assert.Throws<InvalidOperationException>(() => restarted.Admit(new[] { online, covered }, import));
            Assert.Throws<InvalidOperationException>(() => restarted.Admit(new[] { new OfflineItem(0, null, null, null) }, import));
            using (restarted.Admit(new[] { online }, import))
            {
                var record = restarted.Find(Id);
                Assert.That(record.process_instance.Length, Is.EqualTo(32));
                Assert.That(import ? record.active_imports : record.active_dispatches, Is.EqualTo(1));
            }

            var release = _arm with { revision = 2, @protected = false, online_receipt_id = new string('b', 64) };
            Assert.That(restarted.Apply(Id, release with { receipt_id = new string('c', 64) }), Is.False);
            Assert.That(restarted.Apply(Id, release), Is.True);
            Assert.That(restarted.Apply(Id, release), Is.True);
            Assert.That(restarted.Apply(Id, _arm), Is.False);
            using var next = restarted.Admit(new[] { covered }, import);
        }

        [Test]
        public void Native_dispatch_and_approved_import_refuse_before_client_or_file_work()
        {
            Assert.That(_holds.Apply(Id, _arm), Is.True);
            var remote = new RemoteEpisode { Series = new Series { Id = 14, TvdbId = 1234 }, Episodes = new List<Episode> { new Episode { Id = 9, SeriesId = 14, SeasonNumber = 1 }, new Episode { Id = 91, SeriesId = 14, SeasonNumber = 2 } }, ParsedEpisodeInfo = new ParsedEpisodeInfo(), Release = new ReleaseInfo() };
            var client = new Mock<IDownloadClient>(MockBehavior.Strict);
            var provider = new Mock<IProvideDownloadClient>();
            provider.Setup(x => x.Get(7)).Returns(client.Object);
            var downloads = new DownloadService(_holds, provider.Object, null, null, null, null, null, Mock.Of<ISeedConfigProvider>(), null);
            var refused = Assert.ThrowsAsync<InvalidOperationException>(() => downloads.DownloadReport(remote, 7));
            Assert.That(refused.Message, Is.EqualTo("Item protected by offline storage"));
            client.VerifyNoOtherCalls();

            // No import collaborators are needed: even Lidarr's replaceExisting pre-pass
            // must refuse before it consults the library or removes old tracks.
            var ctor = typeof(ImportApprovedEpisodes).GetConstructors().Single();
            var importer = (ImportApprovedEpisodes)ctor.Invoke(ctor.GetParameters().Select(p => p.ParameterType == typeof(OfflineStorageHolds) ? _holds : null).ToArray());
            var decisions = new List<ImportDecision> { new ImportDecision(new LocalEpisode { Series = remote.Series, Episodes = remote.Episodes }) };
            Assert.That(Assert.Throws<InvalidOperationException>(() => importer.Import(decisions, true)).Message,
                Is.EqualTo("Item protected by offline storage"));
        }

        [Test]
        public void Unrelated_release_is_admitted_and_ambiguous_members_refuse()
        {
            Assert.That(_holds.Apply(Id, _arm), Is.True);
            Assert.Throws<InvalidOperationException>(() => _holds.Admit(new[] { OfflineStorageHolds.Item(new Series { Id = 15 }, null) }));
            var remote = new RemoteEpisode
            {
                Series = new Series { Id = 15, TvdbId = 1235 },
                Episodes = new List<Episode> { new Episode { Id = 31, SeriesId = 15, SeasonNumber = 1 } },
                ParsedEpisodeInfo = new ParsedEpisodeInfo()
            };
            using (_holds.Admit(OfflineStorageHolds.Members(remote)))
            {
                Assert.That(_holds.Find(Id).active_dispatches, Is.EqualTo(1));
            }

            remote.Episodes[0].SeriesId = 14;
            Assert.Throws<InvalidOperationException>(() => _holds.Admit(OfflineStorageHolds.Members(remote)));
            Assert.Throws<InvalidOperationException>(() => _holds.Admit(new[] { OfflineStorageHolds.Item(remote.Series, remote.Episodes[0]) }, true));
        }

        private class Broker : OfflineStorageController
        {
            internal static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
            public Broker(OfflineStorageHolds holds, ISeriesService catalog)
                : base(holds, catalog, Mock.Of<IEpisodeService>())
            {
            }

            protected override byte[] SigningKey() => (byte[])Key.Clone();
        }

        private static void Sign(HttpRequest req, byte[] body, long age = 0)
        {
            var stamp = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - age).ToString();
            var digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
            var nonce = Guid.NewGuid().ToString("N");
            req.Headers["X-Storage-Nonce"] = nonce;
            var text = $"offline-hold/1\nsonarr\n{req.Method}\n{req.Path}\n{stamp}\n{digest}\n{nonce}";
            using var hmac = new HMACSHA256(Broker.Key);
            req.Headers["X-Storage-Time"] = stamp;
            req.Headers["X-Storage-Signature"] = Convert.ToHexString(hmac.ComputeHash(Encoding.ASCII.GetBytes(text))).ToLowerInvariant();
        }

        [Test]
        public async Task Signed_endpoint_checks_origin_identity_replay_and_exact_release()
        {
            var catalog = new Mock<ISeriesService>();
            catalog.Setup(x => x.GetSeries(14)).Returns(new Series { Id = 14, TvdbId = 1234, Seasons = new List<Season> { new Season { SeasonNumber = 2 } } });
            var broker = new Broker(_holds, catalog.Object) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            var req = broker.Request;
            req.Path = "/api/v3/offline-storage/holds/" + Id;
            req.Method = "PUT";
            var body = JsonSerializer.SerializeToUtf8Bytes(new { _arm.source, _arm.scope, _arm.revision, _arm.receipt_id, _arm.@protected });
            req.Body = new MemoryStream(body);
            req.ContentLength = body.Length;
            Sign(req, body, 120);
            Assert.That(await broker.Write(Id), Is.TypeOf<UnauthorizedResult>());
            Assert.That(_saved, Is.Null);
            Sign(req, body);
            req.Body.Position = 0;
            Assert.That(await broker.Write(Id), Is.TypeOf<FileContentResult>());
            req.Method = "GET";
            Assert.That(broker.Read(Id), Is.TypeOf<UnauthorizedResult>());
            Sign(req, Array.Empty<byte>());
            var result = (FileContentResult)broker.Read(Id);
            var observation = JsonSerializer.Deserialize<OfflineObservation>(result.FileContents);
            Assert.That(observation.hold, Is.EqualTo(_arm));
            using var json = JsonDocument.Parse(result.FileContents);
            Assert.That(json.RootElement.GetProperty("hold").GetProperty("online_receipt_id").ValueKind, Is.EqualTo(JsonValueKind.Null));
            var hash = Convert.ToHexString(SHA256.HashData(result.FileContents)).ToLowerInvariant();
            var proofText = $"offline-hold-reply/1\nsonarr\n{req.Headers["X-Storage-Signature"]}\n200\n{hash}";
            using var responseKey = new HMACSHA256(Broker.Key);
            var proof = Convert.ToHexString(responseKey.ComputeHash(Encoding.ASCII.GetBytes(proofText))).ToLowerInvariant();
            Assert.That(broker.Response.Headers["X-Storage-Proof"].ToString(), Is.EqualTo(proof));
            req.Headers["X-Storage-Nonce"] = Guid.NewGuid().ToString("N");
            Assert.That(broker.Read(Id), Is.TypeOf<UnauthorizedResult>());
            req.Headers.Remove("X-Storage-Nonce");
            Assert.That(broker.Read(Id), Is.TypeOf<UnauthorizedResult>());

            var release = _arm with { revision = 2, @protected = false, online_receipt_id = null };
            body = JsonSerializer.SerializeToUtf8Bytes(release);
            req.Method = "PUT";
            req.Body = new MemoryStream(body);
            req.ContentLength = body.Length;
            Sign(req, body);
            Assert.That(await broker.Write(Id), Is.TypeOf<ConflictResult>());
            Assert.That(_holds.Find(Id).hold, Is.EqualTo(_arm));
        }

        private class Authority : BlahaSessionHandler
        {
            public bool? Answer { get; set; }
            public int Queries { get; private set; }
            public Authority(IOptionsMonitor<AuthenticationSchemeOptions> options, IConfigFileProvider config)
                : base(options, NullLoggerFactory.Instance, UrlEncoder.Default, new SystemClock(), config)
            {
            }

            protected override Task<bool?> VerifySessionAsync(string token)
            {
                Queries++;
                return Task.FromResult(Answer);
            }
        }

        [TestCase("GET", "/series/test", "", "none", true)]
        [TestCase("GET", "/api/v3/system/status", "", "same-origin", true)]
        [TestCase("GET", "/api/v3/system/status", "", "cross-site", false)]
        [TestCase("POST", "/api/v3/command", "https://sonarr.blaha.io", "same-origin", true)]
        [TestCase("POST", "/api/v3/command", "", "same-site", false)]
        [TestCase("POST", "/api/v3/command", "https://sibling.blaha.io", "same-site", false)]
        [TestCase("GET", "/signalr/messages", "https://sibling.blaha.io", "same-site", false)]
        public async Task Actual_handler_checks_origin_before_admin_verification(string method, string path, string origin, string site, bool accepted)
        {
            var config = Mock.Of<IConfigFileProvider>(x => x.AuthenticationMethod == NzbDrone.Core.Authentication.AuthenticationType.BlahaSession);
            var options = Mock.Of<IOptionsMonitor<AuthenticationSchemeOptions>>(x => x.Get("BlahaSession") == new AuthenticationSchemeOptions());
            var handler = new Authority(options, config) { Answer = true };
            var context = new DefaultHttpContext { RequestServices = Mock.Of<IServiceProvider>() };
            context.Request.Path = path;
            context.Request.Method = method;
            context.Request.Host = new HostString("sonarr.blaha.io");
            context.Request.Headers["Origin"] = origin;
            context.Request.Headers["Sec-Fetch-Site"] = site;
            if (path.StartsWith("/signalr", StringComparison.Ordinal))
            {
                context.Request.Headers["Upgrade"] = "websocket";
            }

            await handler.InitializeAsync(new AuthenticationScheme("BlahaSession", null, typeof(Authority)), context);
            var result = await handler.AuthenticateAsync();
            Assert.That(result.Succeeded, Is.EqualTo(accepted));
            Assert.That(handler.Queries, Is.EqualTo(accepted ? 1 : 0));
            if (accepted)
            {
                Assert.That(result.Ticket.Properties.ExpiresUtc, Is.LessThanOrEqualTo(DateTimeOffset.UtcNow.AddSeconds(60)));
                Assert.That(result.Principal.Identity.AuthenticationType, Is.EqualTo("BlahaSession"));
            }
        }

        [TestCase("GET", true, false)]
        [TestCase("POST", true, false)]
        [TestCase("WS", true, false)]
        [TestCase("GET", true, true)]
        [TestCase("GET", false, false)]
        public async Task Legacy_browser_key_cannot_outlive_shared_session(string method, bool browser, bool sessionValid)
        {
            var config = Mock.Of<IConfigFileProvider>(x => x.AuthenticationMethod == NzbDrone.Core.Authentication.AuthenticationType.BlahaSession && x.ApiKey == "machine-key");
            var context = new DefaultHttpContext { RequestServices = Mock.Of<IServiceProvider>() };
            var req = context.Request;
            req.Method = method == "WS" ? "GET" : method;
            req.Host = new HostString("sonarr.blaha.io");
            req.Path = method == "WS" ? "/signalr/messages" : "/api/v3/command";
            req.Headers["X-Api-Key"] = "machine-key";
            if (method == "WS")
            {
                req.Headers.Remove("X-Api-Key");
                req.QueryString = new QueryString("?access_token=machine-key");
                req.Headers["Upgrade"] = "websocket";
            }

            if (browser)
            {
                req.Headers["Sec-Fetch-Site"] = "same-origin";
                if (method != "GET")
                {
                    req.Headers["Origin"] = "https://sonarr.blaha.io";
                }
            }

            if (!browser)
            {
                req.Headers["Cookie"] = "client_state=fixture";
            }

            var scheme = method == "WS" ? "SignalR" : "API";
            var keyOptions = new ApiKeyAuthenticationOptions { HeaderName = "X-Api-Key", QueryName = method == "WS" ? "access_token" : "apikey" };
            var keyMonitor = Mock.Of<IOptionsMonitor<ApiKeyAuthenticationOptions>>(x => x.Get(scheme) == keyOptions);
            var keyHandler = new ApiKeyAuthenticationHandler(keyMonitor, NullLoggerFactory.Instance, UrlEncoder.Default, new SystemClock(), config);
            await keyHandler.InitializeAsync(new AuthenticationScheme(scheme, null, typeof(ApiKeyAuthenticationHandler)), context);
            Assert.That((await keyHandler.AuthenticateAsync()).Succeeded, Is.EqualTo(!browser));

            var options = Mock.Of<IOptionsMonitor<AuthenticationSchemeOptions>>(x => x.Get("BlahaSession") == new AuthenticationSchemeOptions());
            var session = new Authority(options, config) { Answer = sessionValid };
            await session.InitializeAsync(new AuthenticationScheme("BlahaSession", null, typeof(Authority)), context);
            Assert.That((await session.AuthenticateAsync()).Succeeded, Is.EqualTo(browser && sessionValid));
        }

        [TestCase(false, 302)]
        [TestCase(null, 503)]
        public async Task Html_challenge_preserves_title_and_distinguishes_verifier_outage(bool? answer, int status)
        {
            var config = Mock.Of<IConfigFileProvider>(x => x.AuthenticationMethod == NzbDrone.Core.Authentication.AuthenticationType.BlahaSession);
            var options = Mock.Of<IOptionsMonitor<AuthenticationSchemeOptions>>(x => x.Get("BlahaSession") == new AuthenticationSchemeOptions());
            var handler = new Authority(options, config) { Answer = answer };
            var context = new DefaultHttpContext { RequestServices = Mock.Of<IServiceProvider>() };
            context.Request.Host = new HostString("sonarr.blaha.io");
            context.Request.Path = "/series/test";
            context.Request.Method = "GET";
            context.Request.Headers["Accept"] = "text/html";
            await handler.InitializeAsync(new AuthenticationScheme("BlahaSession", null, typeof(Authority)), context);
            Assert.That((await handler.AuthenticateAsync()).Succeeded, Is.False);
            await handler.ChallengeAsync(new AuthenticationProperties());
            Assert.That(context.Response.StatusCode, Is.EqualTo(status));
            if (status == 302)
            {
                Assert.That(context.Response.Headers["Location"].ToString(), Is.EqualTo("https://blaha.io/auth/sonarr?return_path=%2Fseries%2Ftest"));
            }
        }

        private class Reply : HttpMessageHandler
        {
            public HttpResponseMessage Response { get; set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
            {
                Assert.That(message.RequestUri.ToString(), Is.EqualTo("https://blaha.io/api/admin/verify"));
                Assert.That(message.Method, Is.EqualTo(HttpMethod.Get));
                Assert.That(message.Headers.Contains("Authorization"), Is.False);
                Assert.That(message.Headers.GetValues("Cookie"), Is.EquivalentTo(new[] { "admin_token=" + new string('d', 64) }));
                return Task.FromResult(Response);
            }
        }

        [TestCase("{\"authenticated\":true,\"type\":\"admin\"}", 200, true)]
        [TestCase("{\"authenticated\":false}", 200, false)]
        [TestCase("{\"authenticated\":true,\"type\":\"friend\"}", 200, null)]
        [TestCase("{\"authenticated\":true,\"type\":\"admin\"}", 302, null)]
        [TestCase("invalid", 200, null)]
        public async Task Cookie_verification_requires_typed_positive_admin_response(string body, int code, bool? expected)
        {
            using var client = new HttpClient(new Reply { Response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body, Encoding.UTF8, "application/json") } });
            Assert.That(await BlahaSessionHandler.Observe(client, new string('d', 64), false, CancellationToken.None), Is.EqualTo(expected));
        }
    }
}
