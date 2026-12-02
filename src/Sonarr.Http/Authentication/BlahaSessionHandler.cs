using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NzbDrone.Core.Authentication;
using NzbDrone.Core.Configuration;

namespace Sonarr.Http.Authentication
{
    public class BlahaSessionHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string Origin = "https://sonarr.blaha.io";
        private static readonly HttpClient Verifier = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, CheckCertificateRevocationList = true
        }) { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 4096 };
        private readonly IConfigFileProvider _config;

        public BlahaSessionHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            ISystemClock clock,
            IConfigFileProvider config)
            : base(options, logger, encoder, clock)
        {
            _config = config;
        }

        public static async Task<bool?> Observe(HttpClient verifier, string token, bool logout, CancellationToken cancellation)
        {
            if (token == null || !Regex.IsMatch(token, @"\A[0-9a-f]{64}\z"))
            {
                return false;
            }

            var elapsed = Stopwatch.StartNew();
            using var message = new HttpRequestMessage(logout ? HttpMethod.Post : HttpMethod.Get,
                logout ? "https://blaha.io/api/admin/logout" : "https://blaha.io/api/admin/verify");
            message.Headers.Add("Cookie", "admin_token=" + token);
            try
            {
                using var result = await verifier.SendAsync(message, cancellation);
                if (result.StatusCode != HttpStatusCode.OK || result.Content.Headers.ContentType?.MediaType != "application/json")
                {
                    return null;
                }

                using var json = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(cancellation));
                if (elapsed.Elapsed > TimeSpan.FromSeconds(4))
                {
                    return null;
                }

                var node = json.RootElement;
                if (node.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                if (logout)
                {
                    return node.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "ok";
                }

                if (node.TryGetProperty("authenticated", out var absent) && absent.ValueKind == JsonValueKind.False)
                {
                    return false;
                }

                return node.EnumerateObject().Count() == 2 &&
                    node.TryGetProperty("authenticated", out var authenticated) && authenticated.ValueKind == JsonValueKind.True &&
                    node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "admin" ? true : null;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                return null;
            }
        }

        internal static async Task<bool> Logout(string token, CancellationToken cancellation) => await Observe(Verifier, token, true, cancellation) == true;

        protected virtual Task<bool?> VerifySessionAsync(string token) =>
            Observe(Verifier, token, false, Context.RequestAborted);

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (_config.AuthenticationMethod != AuthenticationType.BlahaSession)
            {
                return AuthenticateResult.NoResult();
            }

            if (!string.Equals(Request.Host.Value, "sonarr.blaha.io", StringComparison.OrdinalIgnoreCase))
            {
                return AuthenticateResult.NoResult();
            }

            var api = Request.Path.StartsWithSegments("/api") || Request.Path.StartsWithSegments("/signalr");
            var page = HttpMethods.IsGet(Request.Method) || HttpMethods.IsHead(Request.Method);
            var origin = Request.Headers["Origin"].ToString();
            if (origin.Length != 0 && origin != Origin)
            {
                return AuthenticateResult.Fail("Foreign origin");
            }

            if ((!page || Request.Headers["Upgrade"].ToString().Equals("websocket", StringComparison.OrdinalIgnoreCase)) && origin != Origin)
            {
                return AuthenticateResult.Fail("Same-origin request required");
            }

            if (api && origin != Origin && Request.Headers["Sec-Fetch-Site"].ToString() != "same-origin")
            {
                return AuthenticateResult.Fail("Same-origin API request required");
            }

            var verified = await VerifySessionAsync(Request.Cookies["admin_token"]);
            if (verified != true)
            {
                if (verified == null)
                {
                    Context.Items[typeof(BlahaSessionHandler)] = true;
                }

                return AuthenticateResult.NoResult();
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "blaha-admin") }, Scheme.Name));

            // SignalR disconnects at this expiry and authenticates the next connection.
            var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(60) };
            return AuthenticateResult.Success(new AuthenticationTicket(principal, properties, Scheme.Name));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Headers["Cache-Control"] = "no-store";
            if (Context.Items.ContainsKey(typeof(BlahaSessionHandler)))
            {
                Response.StatusCode = 503;
                return Task.CompletedTask;
            }

            if (_config.AuthenticationMethod == AuthenticationType.BlahaSession && HttpMethods.IsGet(Request.Method) &&
                Request.Host.Value == "sonarr.blaha.io" && !Request.Path.StartsWithSegments("/api") && !Request.Path.StartsWithSegments("/signalr") &&
                Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                var path = Request.PathBase.Add(Request.Path).ToUriComponent() + Request.QueryString.ToUriComponent();
                var sensitive = Request.Query.Keys.Any(k => k.Equals("apikey", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("access_token", StringComparison.OrdinalIgnoreCase));
                if (sensitive || path.Length > 2048 || !path.StartsWith("/", StringComparison.Ordinal) ||
                    path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\'))
                {
                    path = "/";
                }

                Response.Redirect("https://blaha.io/auth/sonarr?return_path=" + Uri.EscapeDataString(path));
            }
            else
            {
                if (_config.AuthenticationMethod == AuthenticationType.BlahaSession)
                {
                    Response.Headers["X-Blaha-Session"] = "required";
                }

                Response.StatusCode = 401;
            }

            return Task.CompletedTask;
        }
    }
}
