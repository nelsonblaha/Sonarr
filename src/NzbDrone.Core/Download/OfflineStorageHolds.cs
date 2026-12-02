using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Download
{
    public sealed class OfflineItem
    {
        public OfflineItem(int id, string external, int? season, int? episode)
        {
            Id = id;
            External = external;
            Season = season;
            Episode = episode;
        }

        public int Id { get; }
        public string External { get; }
        public int? Season { get; }
        public int? Episode { get; }
    }

    public class OfflineStorageHolds
    {
        private const string Key = "offline_storage_holds_v1";
        private static readonly string ProcessInstance = Guid.NewGuid().ToString("N");
        private static readonly object Gate = new object();
        private static int _dispatches;
        private static int _imports;
        private readonly IConfigRepository _config;

        public OfflineStorageHolds(IConfigRepository config)
        {
            _config = config;
        }

        public static OfflineItem Item(Series series, Episode episode)
        {
            if (series != null && (series.TvdbId <= 0 || (episode != null && episode.SeriesId != series.Id)))
            {
                return new OfflineItem(0, null, null, null);
            }

            return new OfflineItem(series?.Id ?? episode?.SeriesId ?? 0, series == null ? null : "tvdb:" + series.TvdbId, episode?.SeasonNumber, episode?.Id);
        }

        public static IEnumerable<OfflineItem> Members(RemoteEpisode release)
        {
            if (release.Series != null && release.Episodes?.Any(e => e == null || e.SeriesId != release.Series.Id) == true)
            {
                return new[] { new OfflineItem(0, null, null, null) };
            }

            if (release.Series == null || release.Episodes == null || release.Episodes.Count == 0 ||
                release.ParsedEpisodeInfo == null || release.ParsedEpisodeInfo.IsMultiSeason)
            {
                return new[] { Item(release.Series, null) };
            }

            var members = release.Episodes.Select(e => Item(release.Series, e));
            if (release.ParsedEpisodeInfo.FullSeason || release.ParsedEpisodeInfo.IsPartialSeason)
            {
                return members.Concat(release.Episodes.Select(e => new OfflineItem(release.Series.Id, "tvdb:" + release.Series.TvdbId, e.SeasonNumber, null)));
            }

            if (release.ParsedEpisodeInfo.EpisodeNumbers?.Length > release.Episodes.Count)
            {
                return new[] { Item(release.Series, null) };
            }

            return members;
        }

        private Dictionary<string, OfflineHold> Read()
        {
            var row = _config.Get(Key);
            if (row == null)
            {
                return new Dictionary<string, OfflineHold>();
            }

            var records = JsonSerializer.Deserialize<Dictionary<string, OfflineHold>>(row.Value);
            if (records == null || records.Any(entry => !Regex.IsMatch(entry.Key, @"\A[0-9a-f]{32}\z") || !WellFormed(entry.Value)))
            {
                throw new InvalidOperationException("Unreadable offline holds");
            }

            return records;
        }

        public static bool WellFormed(OfflineHold hold)
        {
            return hold?.source?.app == "sonarr" && hold.source.id > 0 && hold.scope != null &&
                Regex.IsMatch(hold.source.external_id ?? "", @"\Atvdb:[1-9][0-9]*\z") && ((hold.scope.kind == "season" && hold.scope.number >= 0) || (hold.scope.kind == "episode" && hold.scope.number > 0)) &&
                Regex.IsMatch(hold.receipt_id ?? "", @"\A[0-9a-f]{64}\z") &&
                (hold.@protected ? hold.revision == 1 && hold.online_receipt_id == null :
                    hold.revision == 2 && Regex.IsMatch(hold.online_receipt_id ?? "", @"\A[0-9a-f]{64}\z"));
        }

        private static bool Covers(OfflineHold hold, OfflineItem item)
        {
            if (!hold.@protected)
            {
                return false;
            }

            if (item.Id <= 0 && string.IsNullOrEmpty(item.External))
            {
                return true;
            }

            if (hold.source.id != item.Id && hold.source.external_id != item.External)
            {
                return false;
            }

            return hold.scope.kind switch
            {
                "episode" => item.Episode == null || hold.scope.number == item.Episode,
                "season" => item.Season == null || hold.scope.number == item.Season,
                _ => true
            };
        }

        public bool Covered(OfflineItem item)
        {
            lock (Gate)
            {
                return Read().Values.Any(hold => Covers(hold, item));
            }
        }

        // Admission and registration run together. An arm cannot acknowledge while
        // an earlier grab/import is still inside the native side-effecting call.
        public IDisposable Admit(IEnumerable<OfflineItem> candidates, bool importing = false)
        {
            lock (Gate)
            {
                var holds = Read().Values.Where(hold => hold.@protected).ToArray();
                var members = importing ? candidates : candidates.DefaultIfEmpty(new OfflineItem(0, null, null, null));
                if (holds.Length != 0 && members.Any(item => holds.Any(hold => Covers(hold, item))))
                {
                    throw new InvalidOperationException("Item protected by offline storage");
                }

                if (importing)
                {
                    _imports++;
                }
                else
                {
                    _dispatches++;
                }

                return new Operation(importing);
            }
        }

        private sealed class Operation : IDisposable
        {
            private readonly bool _importing;
            private int _closed;

            public Operation(bool importing)
            {
                _importing = importing;
            }

            public void Dispose()
            {
                lock (Gate)
                {
                    if (Interlocked.Exchange(ref _closed, 1) == 0)
                    {
                        if (_importing)
                        {
                            _imports--;
                        }
                        else
                        {
                            _dispatches--;
                        }
                    }
                }
            }
        }

        public OfflineObservation Find(string requestId)
        {
            lock (Gate)
            {
                var hold = Read().GetValueOrDefault(requestId);
                return hold == null ? null : new OfflineObservation(requestId, hold, _dispatches, _imports, ProcessInstance);
            }
        }

        public bool Apply(string requestId, OfflineHold desired)
        {
            lock (Gate)
            {
                var holds = Read();
                if (!WellFormed(desired))
                {
                    return false;
                }

                var prior = holds.GetValueOrDefault(requestId);
                if (prior == desired)
                {
                    return true;
                }

                if (_imports != 0 || _dispatches != 0 || (prior == null ? !desired.@protected || desired.revision != 1 :
                    !prior.@protected || desired.@protected || desired.revision != 2 || desired.source != prior.source ||
                    desired.scope != prior.scope || desired.receipt_id != prior.receipt_id))
                {
                    return false;
                }

                holds[requestId] = desired;
                _config.Upsert(Key, JsonSerializer.Serialize(holds));
                return Read().GetValueOrDefault(requestId) == desired;
            }
        }
    }
}
