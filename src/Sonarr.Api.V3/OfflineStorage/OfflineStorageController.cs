using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.Download;
using NzbDrone.Core.Tv;

namespace Sonarr.Api.V3.OfflineStorage
{
    [ApiController]
    [AllowAnonymous] // This route exclusively authenticates the backup broker below.
    [Route("api/v3/offline-storage/holds/{requestId}")]
    public class OfflineStorageController : ControllerBase
    {
        private const string BrokerKey = "/run/secrets/offline-storage-broker.key";
        private readonly OfflineStorageHolds _holds;
        private readonly ISeriesService _catalog;
        private readonly IEpisodeService _episodes;

        public OfflineStorageController(OfflineStorageHolds holds, ISeriesService catalog, IEpisodeService episodes)
        {
            _holds = holds;
            _catalog = catalog;
            _episodes = episodes;
        }

        private bool Bound(OfflineHold hold)
        {
            if (!OfflineStorageHolds.WellFormed(hold))
            {
                return false;
            }

            var series = _catalog.GetSeries(hold.source.id);
            if (series == null || hold.source.external_id != "tvdb:" + series.TvdbId)
            {
                return false;
            }

            return hold.scope.kind switch
            {
                "episode" => hold.scope.number > 0 && _episodes.GetEpisode(hold.scope.number)?.SeriesId == series.Id,
                "season" => hold.scope.number >= 0 && series.Seasons.Any(s => s.SeasonNumber == hold.scope.number),
                _ => false
            };
        }

        private static bool Digest(string value) =>
            value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

        protected virtual byte[] SigningKey() => global::System.IO.File.ReadAllBytes(BrokerKey);

        private HMACSHA256 Authenticate(string id, byte[] body)
        {
            var path = "/api/v3/offline-storage/holds/" + id;
            var stamp = Request.Headers["X-Storage-Time"].ToString();
            var supplied = Request.Headers["X-Storage-Signature"].ToString();
            var nonce = Request.Headers["X-Storage-Nonce"].ToString();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!Regex.IsMatch(id, @"\A[0-9a-f]{32}\z") || !string.Equals(Request.Path.Value, path, StringComparison.Ordinal) || Request.QueryString.HasValue ||
                !Regex.IsMatch(nonce, @"\A[0-9a-f]{32}\z") || !Digest(supplied) || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var at) ||
                stamp != at.ToString(CultureInfo.InvariantCulture) || at < now - 60 || at > now + 60)
            {
                return null;
            }

            var key = SigningKey();

            try
            {
                if (key.Length != 32)
                {
                    return null;
                }

                var hash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
                var message = $"offline-hold/1\nsonarr\n{Request.Method}\n{path}\n{stamp}\n{hash}\n{nonce}";
                var hmac = new HMACSHA256(key);
                if (CryptographicOperations.FixedTimeEquals(hmac.ComputeHash(Encoding.ASCII.GetBytes(message)), Convert.FromHexString(supplied)))
                {
                    return hmac;
                }

                hmac.Dispose();
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private IActionResult Reply(OfflineObservation observation, HMACSHA256 hmac)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(observation);
            var hash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
            var signature = Request.Headers["X-Storage-Signature"].ToString();
            var message = $"offline-hold-reply/1\nsonarr\n{signature}\n200\n{hash}";
            Response.Headers["X-Storage-Proof"] = Convert.ToHexString(hmac.ComputeHash(Encoding.ASCII.GetBytes(message))).ToLowerInvariant();
            return File(body, "application/json");
        }

        [HttpGet]
        public IActionResult Read(string requestId)
        {
            Response.Headers["Cache-Control"] = "no-store";
            using var hmac = Authenticate(requestId, Array.Empty<byte>());
            if (hmac == null)
            {
                return Unauthorized();
            }

            var current = _holds.Find(requestId);
            if (current == null)
            {
                return NotFound();
            }

            return Bound(current.hold) ? Reply(current, hmac) : Conflict();
        }

        [HttpPut]
        [RequestSizeLimit(4096)]
        public async Task<IActionResult> Write(string requestId)
        {
            Response.Headers["Cache-Control"] = "no-store";
            if (!Request.ContentLength.HasValue || Request.ContentLength.Value <= 0 || Request.ContentLength.Value > 4096)
            {
                return BadRequest();
            }

            var body = new byte[(int)Request.ContentLength.Value];
            var used = 0;
            while (used < body.Length)
            {
                var count = await Request.Body.ReadAsync(body.AsMemory(used), HttpContext.RequestAborted);
                if (count == 0)
                {
                    return BadRequest();
                }

                used += count;
            }

            using var hmac = Authenticate(requestId, body);
            if (hmac == null)
            {
                return Unauthorized();
            }

            OfflineHold hold;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var json = doc.RootElement;
                var arm = json.GetProperty("protected").GetBoolean();
                var names = new[] { "source", "scope", "revision", "receipt_id", "protected" };
                if (!Exact(json, arm ? names : names.Append("online_receipt_id").ToArray()) ||
                    !Exact(json.GetProperty("source"), "app", "id", "external_id") ||
                    !Exact(json.GetProperty("scope"), "kind", "number"))
                {
                    return BadRequest();
                }

                hold = json.Deserialize<OfflineHold>();
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or global::System.Collections.Generic.KeyNotFoundException)
            {
                return BadRequest();
            }

            if (!Bound(hold) || !_holds.Apply(requestId, hold))
            {
                return Conflict();
            }

            return Reply(_holds.Find(requestId), hmac);
        }

        private static bool Exact(JsonElement node, params string[] names) =>
            node.ValueKind == JsonValueKind.Object && node.EnumerateObject().Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(names.OrderBy(x => x, StringComparer.Ordinal));
    }
}
