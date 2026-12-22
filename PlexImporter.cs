using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Ratings
{
    /// <summary>
    /// A rating found on a Plex server.
    /// </summary>
    public sealed class PlexRatedItem
    {
        /// <summary>Gets or sets "movie", "show" or "episode".</summary>
        public string Kind { get; set; } = "movie";

        /// <summary>Gets or sets the title (for an episode, the episode's own title).</summary>
        public string Title { get; set; } = string.Empty;

        /// <summary>Gets or sets the release year.</summary>
        public int? Year { get; set; }

        /// <summary>Gets or sets the Plex rating, 0-10 (two points per star).</summary>
        public double Rating { get; set; }

        /// <summary>Gets or sets when it was rated in Plex.</summary>
        public DateTime? RatedAt { get; set; }

        /// <summary>Gets or sets the IMDb id.</summary>
        public string? Imdb { get; set; }

        /// <summary>Gets or sets the TMDb id.</summary>
        public string? Tmdb { get; set; }

        /// <summary>Gets or sets the TVDb id.</summary>
        public string? Tvdb { get; set; }

        /// <summary>Gets or sets the show's Plex ratingKey (episodes).</summary>
        public string? ShowKey { get; set; }

        /// <summary>Gets or sets the show title (episodes).</summary>
        public string? ShowTitle { get; set; }

        /// <summary>Gets or sets the season number (episodes).</summary>
        public int? Season { get; set; }

        /// <summary>Gets or sets the episode number (episodes).</summary>
        public int? Episode { get; set; }

        /// <summary>Gets a display label.</summary>
        public string Label => Kind == "episode"
            ? string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00} {3}", ShowTitle, Season ?? 0, Episode ?? 0, Title).Trim()
            : (Year.HasValue ? Title + " (" + Year.Value.ToString(CultureInfo.InvariantCulture) + ")" : Title);
    }

    /// <summary>
    /// Everything read from Plex for one import.
    /// </summary>
    public sealed class PlexScan
    {
        /// <summary>Gets the rated items.</summary>
        public List<PlexRatedItem> Rated { get; } = new();

        /// <summary>Gets every show (rated or not) by ratingKey, so a rated episode can find its show.</summary>
        public Dictionary<string, PlexRatedItem> Shows { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets the names of the libraries read.</summary>
        public List<string> Libraries { get; } = new();

        /// <summary>Gets or sets how many items were looked at.</summary>
        public int ItemsScanned { get; set; }
    }

    /// <summary>
    /// Plex refused the token.
    /// </summary>
    public sealed class PlexAuthException : Exception
    {
        /// <summary>Initializes a new instance of the <see cref="PlexAuthException"/> class.</summary>
        public PlexAuthException()
            : base("Plex rejected the token")
        {
        }

        /// <summary>Initializes a new instance of the <see cref="PlexAuthException"/> class.</summary>
        /// <param name="message">Message.</param>
        public PlexAuthException(string message)
            : base(message)
        {
        }

        /// <summary>Initializes a new instance of the <see cref="PlexAuthException"/> class.</summary>
        /// <param name="message">Message.</param>
        /// <param name="inner">Inner exception.</param>
        public PlexAuthException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    /// <summary>
    /// Reads a user's ratings from a Plex Media Server and finds the matching Jellyfin items
    /// (issue #108 - moving years of ratings over by hand is not realistic).
    /// </summary>
    /// <remarks>
    /// Plex keeps ratings per Plex account, on the library items themselves, as userRating on a
    /// 0-10 scale (two points per star, so half stars are odd numbers) - the same scale this
    /// plugin stores. Which account's ratings come back is decided by the token. Items are
    /// matched by IMDb / TMDb / TVDb id first, then by title and year when that is unambiguous;
    /// episodes through their show plus season and episode number.
    /// </remarks>
    public static class PlexImporter
    {
        private const int PageSize = 1000;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private static readonly Regex ImdbInText = new Regex(@"\btt\d{6,10}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        private static readonly Regex Brackets = new Regex(@"\[[^\]]*\]|\([^)]*\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        private static readonly Regex NonAlnum = new Regex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        /// <summary>
        /// Reads every rated movie, show and episode from a Plex server.
        /// </summary>
        /// <param name="serverUrl">Plex server address, e.g. http://192.168.1.10:32400.</param>
        /// <param name="token">X-Plex-Token of the account whose ratings to read.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>What was found.</returns>
        public static async Task<PlexScan> ScanAsync(string serverUrl, string token, CancellationToken cancellationToken)
        {
            var baseUrl = serverUrl.TrimEnd('/');
            var scan = new PlexScan();

            using var sections = await GetAsync(baseUrl, "/library/sections", token, null, cancellationToken).ConfigureAwait(false);
            var container = Container(sections.RootElement);
            if (!container.TryGetProperty("Directory", out var dirs) || dirs.ValueKind != JsonValueKind.Array)
            {
                return scan;
            }

            foreach (var dir in dirs.EnumerateArray())
            {
                var type = Str(dir, "type");
                var key = Str(dir, "key");
                if (string.IsNullOrEmpty(key) || (type != "movie" && type != "show"))
                {
                    continue;
                }

                scan.Libraries.Add(Str(dir, "title") ?? key);
                var path = "/library/sections/" + Uri.EscapeDataString(key) + "/all";

                if (type == "movie")
                {
                    await ReadAllAsync(baseUrl, path, "type=1&includeGuids=1", token, scan, cancellationToken, m =>
                    {
                        var item = Parse(m, "movie");
                        if (item.Rating > 0)
                        {
                            scan.Rated.Add(item);
                        }
                    }).ConfigureAwait(false);
                }
                else
                {
                    await ReadAllAsync(baseUrl, path, "type=2&includeGuids=1", token, scan, cancellationToken, m =>
                    {
                        var show = Parse(m, "show");
                        var rk = Str(m, "ratingKey");
                        if (!string.IsNullOrEmpty(rk))
                        {
                            scan.Shows[rk] = show;
                        }

                        if (show.Rating > 0)
                        {
                            scan.Rated.Add(show);
                        }
                    }).ConfigureAwait(false);

                    await ReadAllAsync(baseUrl, path, "type=4&includeGuids=1", token, scan, cancellationToken, m =>
                    {
                        var ep = Parse(m, "episode");
                        if (ep.Rating > 0)
                        {
                            scan.Rated.Add(ep);
                        }
                    }).ConfigureAwait(false);
                }
            }

            return scan;
        }

        /// <summary>
        /// Builds a lookup of the Jellyfin library for matching.
        /// </summary>
        /// <param name="libraryManager">Library manager.</param>
        /// <returns>The index.</returns>
        public static LibraryIndex BuildIndex(ILibraryManager libraryManager)
        {
            var index = new LibraryIndex(libraryManager);
            var items = libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
                Recursive = true
            });

            foreach (var item in items)
            {
                var kind = item is Series ? "show" : "movie";
                foreach (var (provider, value) in ProviderValues(item))
                {
                    index.AddId(kind, provider, value, item);
                }

                // Unidentified files often still carry "[tt1234567]" in their name or path.
                foreach (var text in new[] { item.Name, item.Path })
                {
                    if (string.IsNullOrEmpty(text))
                    {
                        continue;
                    }

                    foreach (Match m in ImdbInText.Matches(text))
                    {
                        index.AddId(kind, "imdb", m.Value.ToLowerInvariant(), item);
                    }
                }

                index.AddTitle(kind, NormalizeTitle(item.Name), item.ProductionYear, item);
                if (!string.IsNullOrEmpty(item.OriginalTitle))
                {
                    index.AddTitle(kind, NormalizeTitle(item.OriginalTitle), item.ProductionYear, item);
                }
            }

            return index;
        }

        /// <summary>
        /// Normalizes a title for comparison: no bracketed parts, punctuation or case.
        /// </summary>
        /// <param name="title">Title.</param>
        /// <returns>Comparable form.</returns>
        public static string NormalizeTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return string.Empty;
            }

            var t = Brackets.Replace(title, " ");
            t = NonAlnum.Replace(t.ToLowerInvariant(), " ").Trim();
            return Regex.Replace(t, @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(100));
        }

        private static IEnumerable<(string Provider, string Value)> ProviderValues(BaseItem item)
        {
            if (item.ProviderIds == null)
            {
                yield break;
            }

            foreach (var kv in item.ProviderIds)
            {
                if (string.IsNullOrWhiteSpace(kv.Value))
                {
                    continue;
                }

                var p = kv.Key.ToLowerInvariant();
                if (p == "imdb" || p == "tmdb" || p == "tvdb")
                {
                    yield return (p, kv.Value.Trim().ToLowerInvariant());
                }
            }
        }

        private static async Task ReadAllAsync(string baseUrl, string path, string query, string token, PlexScan scan, CancellationToken ct, Action<JsonElement> onItem)
        {
            for (var start = 0; ; start += PageSize)
            {
                using var doc = await GetAsync(baseUrl, path + "?" + query, token, start, ct).ConfigureAwait(false);
                var container = Container(doc.RootElement);
                var count = 0;
                if (container.TryGetProperty("Metadata", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in list.EnumerateArray())
                    {
                        count++;
                        onItem(m);
                    }
                }

                scan.ItemsScanned += count;

                var total = Int(container, "totalSize");
                if (count < PageSize || (total.HasValue && start + count >= total.Value))
                {
                    return;
                }
            }
        }

        private static async Task<JsonDocument> GetAsync(string baseUrl, string pathAndQuery, string token, int? start, CancellationToken ct)
        {
            var url = baseUrl + pathAndQuery;
            if (start.HasValue)
            {
                url += (url.Contains('?', StringComparison.Ordinal) ? "&" : "?")
                    + "X-Plex-Container-Start=" + start.Value.ToString(CultureInfo.InvariantCulture)
                    + "&X-Plex-Container-Size=" + PageSize.ToString(CultureInfo.InvariantCulture);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
            request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", "jellyfin-plugin-ratings");
            request.Headers.TryAddWithoutValidation("X-Plex-Product", "Jellyfin Ratings Plugin");
            if (start.HasValue)
            {
                request.Headers.TryAddWithoutValidation("X-Plex-Container-Start", start.Value.ToString(CultureInfo.InvariantCulture));
                request.Headers.TryAddWithoutValidation("X-Plex-Container-Size", PageSize.ToString(CultureInfo.InvariantCulture));
            }

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new PlexAuthException();
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException("Plex answered HTTP " + (int)response.StatusCode + " for " + pathAndQuery.Split('?')[0]);
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                return JsonDocument.Parse(body);
            }
            catch (JsonException ex)
            {
                // An XML or HTML answer means the address is not a Plex server (or a proxy page).
                throw new HttpRequestException("The address did not answer like a Plex server", ex);
            }
        }

        private static JsonElement Container(JsonElement root)
            => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("MediaContainer", out var c) ? c : root;

        private static PlexRatedItem Parse(JsonElement m, string kind)
        {
            var item = new PlexRatedItem
            {
                Kind = kind,
                Title = Str(m, "title") ?? string.Empty,
                Year = Int(m, "year"),
                Rating = Num(m, "userRating") ?? 0
            };

            var rated = Num(m, "lastRatedAt");
            if (rated.HasValue && rated.Value > 0)
            {
                item.RatedAt = DateTimeOffset.FromUnixTimeSeconds((long)rated.Value).UtcDateTime;
            }

            if (kind == "episode")
            {
                item.ShowKey = Str(m, "grandparentRatingKey");
                item.ShowTitle = Str(m, "grandparentTitle");
                item.Season = Int(m, "parentIndex");
                item.Episode = Int(m, "index");
            }

            // New Plex agents: "Guid": [{"id": "imdb://tt0111161"}, {"id": "tmdb://278"}, ...].
            if (m.TryGetProperty("Guid", out var guids) && guids.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in guids.EnumerateArray())
                {
                    ApplyGuid(item, Str(g, "id"), false);
                }
            }

            // Legacy agents: a single "guid" such as com.plexapp.agents.imdb://tt0111161?lang=en.
            ApplyGuid(item, Str(m, "guid"), true);
            return item;
        }

        private static void ApplyGuid(PlexRatedItem item, string? guid, bool legacy)
        {
            if (string.IsNullOrEmpty(guid))
            {
                return;
            }

            var sep = guid.IndexOf("://", StringComparison.Ordinal);
            if (sep <= 0)
            {
                return;
            }

            var scheme = guid.Substring(0, sep).ToLowerInvariant();
            var value = guid.Substring(sep + 3);
            var cut = value.IndexOfAny(new[] { '?', '/' });

            // A legacy TVDb episode guid is "<series>/<season>/<episode>": the id is the series'.
            if (legacy && item.Kind == "episode" && cut >= 0 && value[cut] == '/')
            {
                return;
            }

            if (cut >= 0)
            {
                value = value.Substring(0, cut);
            }

            value = value.Trim().ToLowerInvariant();
            if (value.Length == 0)
            {
                return;
            }

            if (scheme.EndsWith("imdb", StringComparison.Ordinal))
            {
                item.Imdb ??= value;
            }
            else if (scheme.EndsWith("tmdb", StringComparison.Ordinal) || scheme.EndsWith("themoviedb", StringComparison.Ordinal))
            {
                item.Tmdb ??= value;
            }
            else if (scheme.EndsWith("tvdb", StringComparison.Ordinal) || scheme.EndsWith("thetvdb", StringComparison.Ordinal))
            {
                item.Tvdb ??= value;
            }
        }

        private static string? Str(JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            {
                return null;
            }

            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null
            };
        }

        private static double? Num(JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            {
                return null;
            }

            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d))
            {
                return d;
            }

            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            {
                return d;
            }

            return null;
        }

        private static int? Int(JsonElement e, string name)
        {
            var d = Num(e, name);
            return d.HasValue ? (int)d.Value : null;
        }

        /// <summary>
        /// The Jellyfin library, indexed for matching Plex items.
        /// </summary>
        public sealed class LibraryIndex
        {
            private readonly ILibraryManager _libraryManager;
            private readonly Dictionary<string, BaseItem> _byId = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<BaseItem>> _byTitle = new(StringComparer.Ordinal);
            private readonly Dictionary<Guid, List<BaseItem>> _episodes = new();

            internal LibraryIndex(ILibraryManager libraryManager)
            {
                _libraryManager = libraryManager;
            }

            /// <summary>
            /// Finds the Jellyfin movie or show for a Plex movie or show.
            /// </summary>
            /// <param name="p">Plex item.</param>
            /// <param name="how">How it matched.</param>
            /// <returns>The item, or null.</returns>
            public BaseItem? FindTitle(PlexRatedItem p, out string how)
            {
                var kind = p.Kind == "show" ? "show" : "movie";
                foreach (var (provider, value) in new[] { ("imdb", p.Imdb), ("tmdb", p.Tmdb), ("tvdb", p.Tvdb) })
                {
                    if (!string.IsNullOrEmpty(value) && _byId.TryGetValue(kind + ":" + provider + ":" + value, out var hit))
                    {
                        how = provider;
                        return hit;
                    }
                }

                how = "title";
                var title = NormalizeTitle(p.Title);
                if (title.Length == 0 || !_byTitle.TryGetValue(kind + ":" + title, out var candidates))
                {
                    return null;
                }

                // Same year first; a year either side only if that is the one candidate. Release
                // years differ by one between databases often enough to matter.
                if (p.Year.HasValue)
                {
                    var exact = candidates.Where(c => c.ProductionYear == p.Year).Distinct().ToList();
                    if (exact.Count == 1)
                    {
                        return exact[0];
                    }

                    if (exact.Count > 1)
                    {
                        return null;
                    }

                    var near = candidates.Where(c => c.ProductionYear.HasValue && Math.Abs(c.ProductionYear.Value - p.Year.Value) == 1).Distinct().ToList();
                    return near.Count == 1 ? near[0] : null;
                }

                var all = candidates.Distinct().ToList();
                return all.Count == 1 ? all[0] : null;
            }

            /// <summary>
            /// Finds the Jellyfin episode for a Plex episode, through its show.
            /// </summary>
            /// <param name="p">Plex episode.</param>
            /// <param name="show">The Plex show it belongs to, if known.</param>
            /// <returns>The episode, or null.</returns>
            public BaseItem? FindEpisode(PlexRatedItem p, PlexRatedItem? show)
            {
                var series = show != null
                    ? FindTitle(show, out _)
                    : FindTitle(new PlexRatedItem { Kind = "show", Title = p.ShowTitle ?? string.Empty }, out _);
                if (series == null)
                {
                    return null;
                }

                if (!_episodes.TryGetValue(series.Id, out var episodes))
                {
                    episodes = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { BaseItemKind.Episode },
                        AncestorIds = new[] { series.Id },
                        Recursive = true
                    }).ToList();
                    _episodes[series.Id] = episodes;
                }

                if (p.Season.HasValue && p.Episode.HasValue)
                {
                    var hit = episodes.FirstOrDefault(e => e.ParentIndexNumber == p.Season && e.IndexNumber == p.Episode);
                    if (hit != null)
                    {
                        return hit;
                    }
                }

                // Numbering can differ (absolute vs. seasonal order); an episode id still matches.
                foreach (var e in episodes)
                {
                    foreach (var (provider, value) in ProviderValues(e))
                    {
                        if ((provider == "tvdb" && value == p.Tvdb) || (provider == "imdb" && value == p.Imdb) || (provider == "tmdb" && value == p.Tmdb))
                        {
                            return e;
                        }
                    }
                }

                return null;
            }

            internal void AddId(string kind, string provider, string value, BaseItem item)
                => _byId.TryAdd(kind + ":" + provider + ":" + value, item);

            internal void AddTitle(string kind, string title, int? year, BaseItem item)
            {
                if (title.Length == 0)
                {
                    return;
                }

                var key = kind + ":" + title;
                if (!_byTitle.TryGetValue(key, out var list))
                {
                    list = new List<BaseItem>();
                    _byTitle[key] = list;
                }

                list.Add(item);
            }
        }
    }
}
