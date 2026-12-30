using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Ratings.Data;
using Jellyfin.Plugin.Ratings.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Api
{
    /// <summary>
    /// Social features API controller.
    /// </summary>
    [ApiController]
    [Route("Social")]
    [Produces(MediaTypeNames.Application.Json)]
    public class SocialController : ControllerBase
    {
        private readonly SocialRepository _socialRepository;
        private readonly RatingsRepository _ratingsRepository;
        private readonly IUserManager _userManager;
        private readonly ISessionManager _sessionManager;
        private readonly ILibraryManager _libraryManager;
        private readonly IUserDataManager _userDataManager;
        private readonly ILogger<SocialController> _logger;
        private readonly SocialWebSocketListener _webSocketListener;
        private readonly IApplicationPaths _appPaths;
        private readonly GenreAffinityService _genreAffinity;

        /// <summary>
        /// Initializes a new instance of the <see cref="SocialController"/> class.
        /// </summary>
        /// <param name="socialRepository">Social repository.</param>
        /// <param name="ratingsRepository">Ratings repository.</param>
        /// <param name="userManager">User manager.</param>
        /// <param name="sessionManager">Session manager.</param>
        /// <param name="libraryManager">Library manager.</param>
        /// <param name="userDataManager">User data manager.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="webSocketListener">WebSocket listener for real-time updates.</param>
        /// <param name="appPaths">Application paths (for stored profile media).</param>
        public SocialController(
            SocialRepository socialRepository,
            RatingsRepository ratingsRepository,
            IUserManager userManager,
            ISessionManager sessionManager,
            ILibraryManager libraryManager,
            IUserDataManager userDataManager,
            ILogger<SocialController> logger,
            SocialWebSocketListener webSocketListener,
            IApplicationPaths appPaths,
            GenreAffinityService genreAffinity)
        {
            _socialRepository = socialRepository;
            _ratingsRepository = ratingsRepository;
            _userManager = userManager;
            _sessionManager = sessionManager;
            _libraryManager = libraryManager;
            _userDataManager = userDataManager;
            _logger = logger;
            _webSocketListener = webSocketListener;
            _appPaths = appPaths;
            _genreAffinity = genreAffinity;
        }

        /// <summary>
        /// Gets debug information about the social system.
        /// </summary>
        /// <returns>Debug info.</returns>
        [HttpGet("Debug")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetDebugInfo()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Ordinary users only learn that the social API answers (ratings.js pings this on
            // start-up). The data path and the list of who is connected are for admins only.
            if (!IsAdmin(userId.Value))
            {
                return Ok(new { Initialized = true, CurrentUserId = userId.Value });
            }

            var repoDebugInfo = _socialRepository.GetDebugInfo();
            _logger.LogDebug("[Social] Debug info requested by user {UserId}", userId);

            var connectedUserIds = _webSocketListener.GetConnectedUserIds();
            var connectedUserNames = connectedUserIds
                .Select(id => _userManager.GetUserById(id)?.Username ?? id.ToString())
                .ToList();

            return Ok(new
            {
                Repository = repoDebugInfo,
                WebSocket = new
                {
                    ConnectedUsers = _webSocketListener.GetConnectedUserCount(),
                    TotalConnections = _webSocketListener.GetTotalConnectionCount(),
                    ConnectedUserNames = connectedUserNames
                },
                CurrentUserId = userId.Value,
                IsCurrentUserConnected = connectedUserIds.Contains(userId.Value)
            });
        }

        /// <summary>
        /// Searches for users by username.
        /// </summary>
        /// <param name="query">Search query.</param>
        /// <param name="limit">Max results.</param>
        /// <returns>List of matching users.</returns>
        [HttpGet("SearchUsers")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> SearchUsers([FromQuery] string query, [FromQuery] int limit = 10)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            {
                return Ok(new { users = new object[0] });
            }

            // Get all users and filter (version-agnostic: IUserManager.Users became GetUsers() mid-10.11)
            var allUsers = JellyfinCompat.GetAllUsers(_userManager);
            var queryLower = query.ToLowerInvariant();

            var results = allUsers
                .Where(u => u.Id != userId.Value && u.Username.ToLowerInvariant().Contains(queryLower))

                // Hidden profiles stay out of search too, or hiding would only cost a keystroke
                // to get round. Existing friends can still find each other.
                .Where(u => !IsProfileHidden(u.Id) || _socialRepository.AreFriends(userId.Value, u.Id))
                .Take(limit)
                .Select(u => {
                    var isFriend = _socialRepository.AreFriends(userId.Value, u.Id);
                    var hasPendingRequest = _socialRepository.HasPendingRequest(userId.Value, u.Id);
                    var hasIncomingRequest = _socialRepository.HasPendingRequest(u.Id, userId.Value);
                    var profile = _socialRepository.GetProfile(u.Id);
                    var allowsRequests = profile == null || profile.Privacy.AllowFriendRequests != "Nobody";

                    return new {
                        userId = u.Id,
                        username = u.Username,
                        isFriend,
                        hasPendingRequest,
                        hasIncomingRequest,
                        canSendRequest = !isFriend && !hasPendingRequest && !hasIncomingRequest && allowsRequests
                    };
                })
                .ToList();

            return Ok(new { users = results });
        }

        /// <summary>
        /// Lists which users have a Jellyfin profile picture, with a tag that changes when it does.
        /// </summary>
        /// <remarks>
        /// Profiles, friend lists and user lists used to show only the first letter of a name. The
        /// picture each user sets in Jellyfin (Settings, Profile) can be shown instead, but asking
        /// for it blindly costs a 404 for everyone who never set one - the reason the chat user
        /// picker stopped trying. One call tells the client which pictures exist. The pictures
        /// themselves are served by Jellyfin (/UserImage), which already hands them out without
        /// sign-in for its login screen, so this list reveals nothing new.
        /// </remarks>
        /// <returns>Map of user id (no dashes) to image tag.</returns>
        [HttpGet("Avatars")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetAvatars()
        {
            if (GetCurrentUserId() == null)
            {
                return Unauthorized();
            }

            var result = new Dictionary<string, string>();
            foreach (var user in JellyfinCompat.GetAllUsers(_userManager))
            {
                try
                {
                    var tag = AvatarTag(user);
                    if (tag != null)
                    {
                        result[user.Id.ToString("N")] = tag;
                    }
                }
                catch (Exception ex)
                {
                    // A server build without the property: everyone keeps their letter.
                    _logger.LogDebug(ex, "[Social] Could not read the profile picture of {UserId}", user.Id);
                    break;
                }
            }

            return Ok(result);
        }

        // Kept apart so a server whose User entity has no ProfileImage fails here, inside the
        // caller's try, rather than when GetAvatars itself is compiled.
        private static string? AvatarTag(Jellyfin.Database.Implementations.Entities.User user)
        {
            var image = user.ProfileImage;
            if (image == null || string.IsNullOrEmpty(image.Path))
            {
                return null;
            }

            return image.LastModified.Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Lists everyone on the server, so profiles can be browsed without knowing a name to
        /// search for.
        /// </summary>
        /// <remarks>
        /// SearchUsers only answers once you have typed two characters, which is no help if you do
        /// not already know who else is here. This backs the "Other Users" tab on the profile page.
        /// Users who have hidden their profile (Private) are omitted, and blocked users in either
        /// direction are hidden from each other. Admins can turn the list off with
        /// EnableOtherUsersList.
        /// </remarks>
        /// <param name="limit">Maximum users to return.</param>
        /// <returns>The list of users.</returns>
        [HttpGet("Users")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> ListUsers([FromQuery] int limit = 200)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Admins can switch the whole list off - it shows everyone on the server to everyone,
            // which not every household wants. The client hides the tab on the same setting.
            if (Plugin.Instance?.Configuration?.EnableOtherUsersList == false)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "The user list is turned off on this server" });
            }

            limit = Math.Clamp(limit, 1, 500);

            var results = JellyfinCompat.GetAllUsers(_userManager)
                .Where(u => u.Id != userId.Value)
                .Select(u =>
                {
                    var profile = _socialRepository.GetProfile(u.Id);
                    return new { User = u, Profile = profile };
                })
                .Where(x =>
                {
                    // Respect an explicit "Private" profile, and hide people who have blocked the
                    // viewer (or whom the viewer has blocked) from the browse list entirely.
                    if (x.Profile != null && x.Profile.Privacy.ProfileVisibility == "Private")
                    {
                        return false;
                    }

                    return !_socialRepository.IsBlockedEitherWay(userId.Value, x.User.Id);
                })
                .OrderBy(x => x.User.Username, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(x =>
                {
                    var isFriend = _socialRepository.AreFriends(userId.Value, x.User.Id);
                    var status = _socialRepository.GetOnlineStatus(x.User.Id);

                    return new
                    {
                        userId = x.User.Id,
                        username = x.User.Username,
                        bio = x.Profile?.Bio ?? string.Empty,
                        isFriend,
                        isFollowing = _socialRepository.IsFollowing(userId.Value, x.User.Id),
                        isOnline = status != null && !string.Equals(status.GetEffectiveStatus(), "Offline", StringComparison.OrdinalIgnoreCase)
                    };
                })
                .ToList();

            return Ok(new { users = results, total = results.Count });
        }

        /// <summary>
        /// Tells a client which plugin version is installed and what it can do.
        /// </summary>
        /// <remarks>
        /// Clients previously detected the plugin by calling MyProfile and seeing whether it 404'd,
        /// which costs a round trip on every launch and says nothing about which features exist.
        /// Check <c>features</c> rather than comparing version numbers.
        /// </remarks>
        /// <returns>Version and feature list.</returns>
        [HttpGet("Capabilities")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetCapabilities()
        {
            var config = Plugin.Instance?.Configuration;

            return Ok(new
            {
                plugin = "Jellyfin.Plugin.Ratings",
                version = Plugin.Instance?.Version.ToString() ?? "unknown",

                // Everything a client can rely on being present at this version.
                features = new[]
                {
                    "profile", "profile.full", "profile.style",
                    "ratings", "ratings.distribution", "ratings.external",
                    "reviews", "activity",
                    "friends", "followers", "following", "friendRequests",
                    "notifications", "presence", "genres", "similarUsers",
                    "lists", "chat", "directMessages", "capabilities",
                    "pagination"
                },

                // Server-side switches that decide whether a feature is usable at all.
                enabled = new
                {
                    ratings = config?.EnableRatings ?? true,
                    social = config?.EnableFriendsButton ?? false,
                    chat = config?.EnableChat ?? false,
                    requests = config?.EnableRequestButton ?? true
                },

                // How often a client should POST /Social/Heartbeat to stay "Online", and when the
                // server stops considering someone present. Documented so clients neither hammer
                // the server nor appear offline while watching.
                presence = new
                {
                    heartbeatSeconds = 30,
                    onlineWithinSeconds = 60,
                    awayWithinSeconds = 300,
                    offlineAfterSeconds = 300
                },

                // JSON is camelCase across every endpoint from this version onward.
                jsonCasing = "camelCase"
            });
        }

        /// <summary>
        /// Everything needed to render a profile page, in one request.
        /// </summary>
        /// <remarks>
        /// Rendering a profile previously took nine round trips. On a TV box over Wi-Fi the
        /// handshakes dominate, so this returns the profile, stats, style, genre breakdown and
        /// relationship counts together. Heavier lists (ratings, reviews, activity, followers)
        /// stay on their own paginated endpoints so this response cannot grow without bound.
        /// </remarks>
        /// <param name="userId">Profile to load.</param>
        /// <returns>Aggregated profile payload.</returns>
        [HttpGet("Profile/{userId}/Full")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetProfileFull([FromRoute] Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }
            // Same visibility rule as GetProfile - see CheckProfileVisibility. Without it these
            // endpoints returned a private profile's data to anyone who asked for it directly.
            var visibilityError = CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, currentUserId.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }


            var user = _userManager.GetUserById(userId);
            if (user == null)
            {
                return NotFound(new { error = "User not found" });
            }

            var profile = _socialRepository.GetProfile(userId);
            var status = _socialRepository.GetOnlineStatus(userId);
            var ratings = _ratingsRepository.GetUserRatings(userId);
            var genres = _genreAffinity.GetProfile(userId);

            var distribution = new int[10];
            foreach (var r in ratings)
            {
                // Ten whole-star buckets. Ratings carry a decimal now, so round to the nearest
                // star before indexing - truncating would push 7.6 into the 7 bucket, and the
                // index has to be an integer regardless.
                var bucket = Math.Clamp((int)Math.Round(r.Rating, MidpointRounding.AwayFromZero), 1, 10) - 1;
                if (bucket >= 0 && bucket < distribution.Length)
                {
                    distribution[bucket]++;
                }
            }

            var topGenres = genres.HasData
                ? genres.MinutesByGenre.OrderByDescending(kv => kv.Value).Take(6)
                    .Select(kv => new { name = kv.Key, percent = Math.Round(100 * kv.Value / genres.TotalMinutes, 1) })
                    .ToList<object>()
                : new List<object>();

            return Ok(new
            {
                userId,
                username = user.Username,
                bio = profile?.Bio ?? string.Empty,
                avatarUrl = profile?.AvatarUrl ?? string.Empty,
                headerMediaUrl = profile?.HeaderMediaUrl ?? string.Empty,
                headerMediaType = profile?.HeaderMediaType ?? string.Empty,
                createdAt = profile?.CreatedAt,
                privacy = profile?.Privacy,
                style = _socialRepository.GetProfileStyle(userId),
                onlineStatus = status?.GetEffectiveStatus() ?? "Offline",
                watching = status?.Watching,
                stats = new
                {
                    totalRatings = ratings.Count,
                    averageRating = ratings.Count > 0 ? Math.Round(ratings.Average(r => r.Rating), 2) : 0,
                    reviewCount = Plugin.ReviewsEnabled ? ratings.Count(r => !string.IsNullOrWhiteSpace(r.ReviewText)) : 0,
                    watchedMinutes = (long)Math.Round(genres.TotalMinutes),
                    watchedItems = genres.ItemCount
                },
                ratingDistribution = distribution,
                topGenres,
                counts = new
                {
                    friends = _socialRepository.GetFriendIds(userId).Count,
                    followers = _socialRepository.GetFollowerCount(userId),
                    following = _socialRepository.GetFollowingCount(userId),
                    profileLikes = _socialRepository.GetProfileLikeCount(userId)
                },
                viewer = new
                {
                    isSelf = currentUserId.Value == userId,
                    isFriend = _socialRepository.AreFriends(currentUserId.Value, userId),
                    isFollowing = _socialRepository.IsFollowing(currentUserId.Value, userId)
                }
            });
        }

        /// <summary>
        /// A user's rating histogram (1-10).
        /// </summary>
        /// <remarks>
        /// /Ratings/RatingDistribution is server-wide, computed from the most recent 1000 ratings
        /// across all users, so it cannot back the per-user chart shown on a profile.
        /// </remarks>
        /// <param name="userId">User to describe.</param>
        /// <returns>Counts for ratings 1 through 10.</returns>
        [HttpGet("Profile/{userId}/RatingDistribution")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetUserRatingDistribution([FromRoute] Guid userId)
        {
            if (GetCurrentUserId() == null)
            {
                return Unauthorized();
            }
            // Same visibility rule as GetProfile - see CheckProfileVisibility. Without it these
            // endpoints returned a private profile's data to anyone who asked for it directly.
            var visibilityError = CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, GetCurrentUserId()!.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }


            var ratings = _ratingsRepository.GetUserRatings(userId);
            var distribution = new int[10];

            foreach (var r in ratings)
            {
                // Ten whole-star buckets. Ratings carry a decimal now, so round to the nearest
                // star before indexing - truncating would push 7.6 into the 7 bucket, and the
                // index has to be an integer regardless.
                var bucket = Math.Clamp((int)Math.Round(r.Rating, MidpointRounding.AwayFromZero), 1, 10) - 1;
                if (bucket >= 0 && bucket < distribution.Length)
                {
                    distribution[bucket]++;
                }
            }

            return Ok(new
            {
                userId,
                distribution,
                total = ratings.Count,
                average = ratings.Count > 0 ? Math.Round(ratings.Average(r => r.Rating), 2) : 0
            });
        }

        /// <summary>
        /// A user's ratings, already carrying title, poster, year and type.
        /// </summary>
        /// <remarks>
        /// Rating records hold only an item id, so a client previously had to resolve every one
        /// separately - dozens of extra round trips to draw a single row on a TV. This resolves
        /// them in one library query, and falls back to the snapshot stored with the rating when
        /// the item has since been removed from the library.
        /// </remarks>
        /// <param name="userId">Whose ratings.</param>
        /// <param name="limit">Page size.</param>
        /// <param name="offset">Items to skip.</param>
        /// <param name="reviewsOnly">Only return ratings that carry review text.</param>
        /// <returns>Enriched, paginated ratings.</returns>
        [HttpGet("Profile/{userId}/Ratings")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetProfileRatings(
            [FromRoute] Guid userId,
            [FromQuery] int limit = 50,
            [FromQuery] int offset = 0,
            [FromQuery] bool reviewsOnly = false)
        {
            if (GetCurrentUserId() == null)
            {
                return Unauthorized();
            }
            // Same visibility rule as GetProfile - see CheckProfileVisibility. Without it these
            // endpoints returned a private profile's data to anyone who asked for it directly.
            var visibilityError = CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, GetCurrentUserId()!.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }


            limit = Math.Clamp(limit, 1, 200);
            offset = Math.Max(0, offset);

            var all = _ratingsRepository.GetUserRatings(userId);
            if (reviewsOnly)
            {
                // Reviews switched off: the Reviews tab is gone on the client, and this answers
                // empty rather than 403 so an older client just shows nothing.
                all = Plugin.ReviewsEnabled
                    ? all.Where(r => !string.IsNullOrWhiteSpace(r.ReviewText)).ToList()
                    : new List<UserRating>();
            }

            // Drop removed media before counting, so total and paging match what is returned
            // (EnrichRatingList hides those entries, issue #104).
            all = WithoutRemovedMedia(all);

            var total = all.Count;
            var page = all.OrderByDescending(r => r.UpdatedAt).Skip(offset).Take(limit).ToList();

            return Ok(new
            {
                userId,
                total,
                offset,
                limit,
                items = EnrichRatingList(page)
            });
        }

        /// <summary>
        /// A user's reviews (ratings that carry text), enriched the same way as ratings.
        /// </summary>
        /// <param name="userId">Whose reviews.</param>
        /// <param name="limit">Page size.</param>
        /// <param name="offset">Items to skip.</param>
        /// <returns>Enriched, paginated reviews.</returns>
        [HttpGet("Profile/{userId}/Reviews")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetProfileReviews(
            [FromRoute] Guid userId,
            [FromQuery] int limit = 50,
            [FromQuery] int offset = 0)
        {
            return GetProfileRatings(userId, limit, offset, true);
        }

        /// <summary>
        /// A user's recent activity, enriched with item metadata.
        /// </summary>
        /// <param name="userId">Whose activity.</param>
        /// <param name="limit">How many entries.</param>
        /// <returns>Enriched activity entries, newest first.</returns>
        [HttpGet("Profile/{userId}/Activity")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetProfileActivity([FromRoute] Guid userId, [FromQuery] int limit = 20)
        {
            if (GetCurrentUserId() == null)
            {
                return Unauthorized();
            }
            // Same visibility rule as GetProfile - see CheckProfileVisibility. Without it these
            // endpoints returned a private profile's data to anyone who asked for it directly.
            var visibilityError = CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, GetCurrentUserId()!.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }


            limit = Math.Clamp(limit, 1, 100);

            // Removed media is dropped first, so it does not eat into the requested count.
            var recent = WithoutRemovedMedia(_ratingsRepository.GetUserRatings(userId))
                .OrderByDescending(r => r.UpdatedAt)
                .Take(limit)
                .ToList();

            var enriched = EnrichRatingList(recent);

            return Ok(new
            {
                userId,
                total = enriched.Count,
                items = enriched
            });
        }

        /// <summary>
        /// Ratings whose item is still in the library, plus catalog-only (IsExternal) ones.
        /// </summary>
        /// <remarks>
        /// One library query for every id. If it fails the list is returned unfiltered, which is
        /// what this endpoint did before, rather than hiding everything.
        /// </remarks>
        /// <param name="ratings">Ratings to filter.</param>
        /// <returns>The ratings a profile shows.</returns>
        /// <summary>
        /// Looks items up and keeps the ones the signed-in viewer may open. Jellyfin ignores the
        /// user's library access on ItemIds queries, so each item is checked the way Jellyfin
        /// checks an item the viewer opens directly.
        /// </summary>
        /// <param name="ids">Item ids.</param>
        /// <returns>The items the viewer can open (all found items for API-key callers).</returns>
        private IEnumerable<BaseItem> ViewerItems(Guid[] ids)
        {
            var viewerId = GetCurrentUserId();
            var viewer = viewerId.HasValue ? _userManager.GetUserById(viewerId.Value) : null;
            var items = _libraryManager.GetItemList(viewer != null ? new InternalItemsQuery(viewer) { ItemIds = ids } : new InternalItemsQuery { ItemIds = ids });
            return viewer == null ? items : items.Where(i => RatingsController.CanOpen(viewer, i));
        }

        private List<UserRating> WithoutRemovedMedia(List<UserRating> ratings)
        {
            var ids = ratings.Where(r => !r.IsExternal && r.ItemId != Guid.Empty).Select(r => r.ItemId).Distinct().ToArray();
            if (ids.Length == 0)
            {
                return ratings;
            }

            try
            {
                // Looked up as the viewer, so a title in a library the viewer cannot open is left
                // out of someone else's profile like a removed one (library permissions).
                var present = new HashSet<Guid>(ViewerItems(ids).Select(i => i.Id));
                return ratings.Where(r => r.IsExternal || present.Contains(r.ItemId)).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Social] Could not check which rated items are still in the library");
                return ratings;
            }
        }

        /// <summary>
        /// Resolves item metadata for a set of ratings in one library query.
        /// </summary>
        /// <param name="ratings">Ratings to enrich.</param>
        /// <returns>Ratings with title, poster, year and type attached.</returns>
        private List<object> EnrichRatingList(List<UserRating> ratings)
        {
            var itemMap = new Dictionary<Guid, BaseItem>();

            try
            {
                var ids = ratings.Select(r => r.ItemId).Where(id => id != Guid.Empty).Distinct().ToArray();
                if (ids.Length > 0)
                {
                    foreach (var item in ViewerItems(ids))
                    {
                        itemMap[item.Id] = item;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Social] Could not resolve items while enriching ratings");
            }

            var result = new List<object>(ratings.Count);

            foreach (var r in ratings)
            {
                itemMap.TryGetValue(r.ItemId, out var item);
                var inLibrary = item != null;

                // Media removed from the server is hidden; catalog-only ratings are kept (see
                // RatingsController.EnrichRatings, issue #104).
                if (!inLibrary && !r.IsExternal)
                {
                    continue;
                }

                result.Add(new
                {
                    id = r.Id,
                    itemId = r.ItemId,
                    rating = r.Rating,
                    review = Plugin.ReviewsEnabled ? r.ReviewText : null,
                    createdAt = r.CreatedAt,
                    updatedAt = r.UpdatedAt,

                    // Falls back to the snapshot stored with the rating, so entries for media that
                    // has since been deleted still show a title and poster instead of bare stars.
                    title = item?.Name ?? r.Title,
                    year = item?.ProductionYear ?? r.Year,
                    mediaType = item?.GetType().Name ?? r.MediaType,
                    imageUrl = inLibrary
                        ? "/Items/" + item!.Id.ToString("N") + "/Images/Primary"
                        : r.PosterUrl,
                    inLibrary,
                    tmdbId = r.TmdbId,
                    imdbId = r.ImdbId
                });
            }

            return result;
        }

        /// <summary>
        /// Gets a user's viewing breakdown by genre, based on what they have actually watched.
        /// </summary>
        /// <remarks>
        /// Every other profile statistic in this plugin comes from ratings, which only reflects
        /// what people bother to rate. This uses Jellyfin's playback data, so it covers everything
        /// watched. Percentages are of total watch time; an item's runtime is split across its
        /// genres so the parts add up to the whole.
        /// </remarks>
        /// <param name="userId">User to describe.</param>
        /// <param name="limit">How many genres to return.</param>
        /// <returns>Top genres with minutes and share.</returns>
        [HttpGet("Profile/{userId}/Genres")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetGenreBreakdown([FromRoute] Guid userId, [FromQuery] int limit = 8)
        {
            if (GetCurrentUserId() == null)
            {
                return Unauthorized();
            }

            // Same visibility rule as GetProfile - see CheckProfileVisibility. This endpoint was
            // the one member of the profile family without it, so a private profile's viewing
            // habits were readable by anyone who asked for them directly.
            var visibilityError = CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, GetCurrentUserId()!.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }

            limit = Math.Clamp(limit, 3, 20);

            var profile = _genreAffinity.GetProfile(userId);
            if (!profile.HasData)
            {
                return Ok(new { hasData = false, genres = Array.Empty<object>(), totalMinutes = 0, itemCount = 0 });
            }

            var ordered = profile.MinutesByGenre
                .OrderByDescending(kv => kv.Value)
                .ToList();

            var top = ordered.Take(limit)
                .Select(kv => new
                {
                    name = kv.Key,
                    minutes = (long)Math.Round(kv.Value),
                    percent = Math.Round(100 * kv.Value / profile.TotalMinutes, 1)
                })
                .ToList();

            // Everything past the cut-off collapses into one slice, so the ring is always whole
            // rather than mysteriously not adding up.
            var otherMinutes = ordered.Skip(limit).Sum(kv => kv.Value);

            return Ok(new
            {
                hasData = true,
                genres = top,
                otherMinutes = (long)Math.Round(otherMinutes),
                otherPercent = otherMinutes > 0 ? Math.Round(100 * otherMinutes / profile.TotalMinutes, 1) : 0,
                totalMinutes = (long)Math.Round(profile.TotalMinutes),
                itemCount = profile.ItemCount
            });
        }

        /// <summary>
        /// Lists the titles behind a profile's Films or Shows count, or behind one genre of the
        /// taste chart.
        /// </summary>
        /// <remarks>
        /// The numbers on a profile could not be checked - there was no way to see which titles
        /// made "34 shows" (issue #107). Films and shows are counted exactly as in the profile
        /// stats: what is marked as watched (when the viewer may see watch history) plus what was
        /// rated. A genre lists the watched titles that fed that slice. Titles in libraries the
        /// viewer cannot open are left out and only counted, so the list never reveals them.
        /// </remarks>
        /// <param name="userId">Profile owner.</param>
        /// <param name="kind">"films", "shows" or "genre".</param>
        /// <param name="genre">The genre, when kind is "genre".</param>
        /// <returns>The titles, sorted by name.</returns>
        [HttpGet("Profile/{userId}/Titles")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetProfileTitles([FromRoute] Guid userId, [FromQuery] string kind = "films", [FromQuery] string? genre = null)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var profile = _socialRepository.GetProfile(userId);
            var visibilityError = CheckProfileVisibility(profile, userId, currentUserId.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }

            kind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            if (kind != "films" && kind != "shows" && kind != "genre")
            {
                return BadRequest(new { error = "kind must be films, shows or genre" });
            }

            // Same rule as the stats endpoint.
            var isOwnProfile = currentUserId.Value == userId;
            var areFriends = !isOwnProfile && _socialRepository.AreFriends(currentUserId.Value, userId);
            var canSeeWatchHistory = isOwnProfile ||
                profile?.Privacy.ShowWatchedHistory == "Everyone" ||
                (profile?.Privacy.ShowWatchedHistory == "Friends" && areFriends);

            var watched = canSeeWatchHistory ? _genreAffinity.GetProfile(userId) : null;
            var watchedIds = new HashSet<Guid>();
            var ratingById = new Dictionary<Guid, double>();

            if (kind == "genre")
            {
                // The taste chart itself is shown under the profile-visibility rule alone (see
                // GetGenreBreakdown), so its titles are too.
                watched ??= _genreAffinity.GetProfile(userId);
                if (string.IsNullOrWhiteSpace(genre) || !watched.TitlesByGenre.TryGetValue(genre.Trim(), out var titles))
                {
                    return Ok(new { kind, genre, total = 0, hidden = 0, items = Array.Empty<object>() });
                }

                watchedIds.UnionWith(titles);
            }
            else
            {
                if (watched != null)
                {
                    watchedIds.UnionWith(kind == "films" ? watched.PlayedMovieIds : watched.PlayedSeriesIds);
                }

                foreach (var r in _ratingsRepository.GetUserRatings(userId))
                {
                    if (r.ItemId != Guid.Empty)
                    {
                        ratingById[r.ItemId] = r.Rating;
                    }
                }
            }

            var candidates = watchedIds.Union(ratingById.Keys).ToArray();
            if (candidates.Length == 0)
            {
                return Ok(new { kind, genre, total = 0, hidden = 0, items = Array.Empty<object>() });
            }

            bool Wanted(BaseItem item) => kind switch
            {
                "films" => item is MediaBrowser.Controller.Entities.Movies.Movie,
                "shows" => item is MediaBrowser.Controller.Entities.TV.Series,
                _ => item is MediaBrowser.Controller.Entities.Movies.Movie || item is MediaBrowser.Controller.Entities.TV.Series,
            };

            // Everything that counts, then the part of it the viewer's own libraries can open.
            var all = _libraryManager.GetItemList(new InternalItemsQuery { ItemIds = candidates })
                .Where(Wanted)
                .ToList();
            var viewer = _userManager.GetUserById(currentUserId.Value);
            var visibleIds = viewer == null
                ? new HashSet<Guid>()
                : all.Where(i => RatingsController.CanOpen(viewer, i))
                    .Select(i => i.Id)
                    .ToHashSet();

            var items = all
                .Where(i => visibleIds.Contains(i.Id))
                .OrderBy(i => i.SortName ?? i.Name, StringComparer.OrdinalIgnoreCase)
                .Take(1000)
                .Select(i => new
                {
                    id = i.Id.ToString("N"),
                    name = i.Name,
                    year = i.ProductionYear,
                    type = i is MediaBrowser.Controller.Entities.TV.Series ? "Series" : "Movie",
                    watched = watchedIds.Contains(i.Id),
                    rated = ratingById.ContainsKey(i.Id),
                    rating = ratingById.TryGetValue(i.Id, out var v) ? v : (double?)null
                })
                .ToList();

            return Ok(new { kind, genre, total = all.Count, hidden = all.Count - visibleIds.Count, items });
        }

        /// <summary>
        /// Finds users whose viewing taste is closest to this user's.
        /// </summary>
        /// <remarks>
        /// Compares genre watch-time profiles, so the score answers "do we like the same things?"
        /// rather than "who watches most" - a light viewer and a heavy one can still match highly
        /// if their genre mix lines up.
        /// Everyone on the server is considered, including users with a private profile: the point
        /// is discovery, and what is revealed is an aggregate genre percentage rather than any
        /// particular title. Blocked users are still left out, in both directions.
        /// </remarks>
        /// <param name="userId">User to match against.</param>
        /// <param name="limit">How many matches to return.</param>
        /// <returns>Ranked matches with a percentage and shared genres.</returns>
        [HttpGet("Profile/{userId}/SimilarUsers")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<object> GetSimilarUsers([FromRoute] Guid userId, [FromQuery] int limit = 5)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            limit = Math.Clamp(limit, 1, 20);

            var target = _genreAffinity.GetProfile(userId);
            if (!target.HasData)
            {
                return Ok(new { hasData = false, matches = Array.Empty<object>() });
            }

            var matches = new List<(int Score, object Payload)>();

            foreach (var other in JellyfinCompat.GetAllUsers(_userManager))
            {
                if (other.Id == userId)
                {
                    continue;
                }

                // Privacy settings deliberately do NOT filter this list: the whole point is to
                // find everyone with similar taste, and what is exposed is an aggregate genre
                // percentage, not which titles anyone watched.
                // Blocking is still honoured - it is not a privacy preference but an explicit
                // "keep this person away from me", and the card offers a direct message button.
                if (_socialRepository.IsBlockedEitherWay(currentUserId.Value, other.Id))
                {
                    continue;
                }

                // A hidden profile is the one exception: its owner asked not to be listed
                // anywhere, and every match card links straight to the profile.
                if (other.Id != currentUserId.Value && IsProfileHidden(other.Id))
                {
                    continue;
                }

                var otherGenres = _genreAffinity.GetProfile(other.Id);
                var score = GenreAffinityService.Similarity(target, otherGenres);
                if (score <= 0)
                {
                    continue;
                }

                // The genres they have most in common, for a one-line "because you both watch..."
                var shared = target.MinutesByGenre.Keys
                    .Where(g => otherGenres.MinutesByGenre.ContainsKey(g))
                    .OrderByDescending(g => Math.Min(target.MinutesByGenre[g], otherGenres.MinutesByGenre[g]))
                    .Take(3)
                    .ToList();

                var percent = (int)Math.Round(score * 100);

                // Presence, so the card can show a green / light-green / grey dot and say what
                // someone is watching right now.
                var status = _socialRepository.GetOnlineStatus(other.Id);
                var effective = status?.GetEffectiveStatus() ?? "Offline";
                var online = !string.Equals(effective, "Offline", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effective, "Invisible", StringComparison.OrdinalIgnoreCase);

                // Treat a stale "watching" as not watching: the record lingers if a client dies
                // mid-playback, and a stuck progress bar is worse than none.
                var watching = online && status?.Watching != null
                    && (DateTime.UtcNow - status.LastHeartbeat).TotalMinutes < 5
                        ? status.Watching
                        : null;

                matches.Add((percent, new
                {
                    userId = other.Id,
                    username = other.Username,
                    matchPercent = percent,
                    sharedGenres = shared,
                    isFriend = _socialRepository.AreFriends(currentUserId.Value, other.Id),
                    canMessage = other.Id != currentUserId.Value,
                    isOnline = online,
                    status = effective,
                    watching = watching == null ? null : new
                    {
                        itemId = watching.ItemId,
                        title = watching.Title,
                        type = watching.Type,
                        seriesName = watching.SeriesName,
                        episodeInfo = watching.EpisodeInfo,
                        positionTicks = watching.PositionTicks,
                        durationTicks = watching.DurationTicks,

                        // The client ticks the clock forward from here rather than polling, so it
                        // needs to know how stale this reading already is.
                        reportedSecondsAgo = (int)Math.Max(0, (DateTime.UtcNow - status!.LastHeartbeat).TotalSeconds)
                    }
                }));
            }

            var ranked = matches
                .OrderByDescending(m => m.Score)
                .Take(limit)
                .Select(m => m.Payload)
                .ToList();

            return Ok(new { hasData = true, matches = ranked });
        }

        /// <summary>
        /// Gets the current user's profile.
        /// </summary>
        /// <returns>The user's profile.</returns>
        [HttpGet("MyProfile")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult<UserProfile>> GetMyProfile()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var user = _userManager.GetUserById(userId.Value);
            if (user == null)
            {
                return Unauthorized();
            }

            var profile = await _socialRepository.GetOrCreateProfileAsync(userId.Value, user.Username);
            _logger.LogDebug("[Social] Profile retrieved for user {Username}", user.Username);

            return Ok(profile);
        }

        /// <summary>
        /// Gets a user's profile by ID.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>The user's profile.</returns>
        [HttpGet("Profile/{userId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<UserProfile>> GetProfile([FromRoute] [Required] Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            // Get user from Jellyfin to ensure they exist and get current username
            var user = _userManager.GetUserById(userId);
            if (user == null)
            {
                return NotFound(new { error = "User not found" });
            }

            // Get or create profile
            var profile = await _socialRepository.GetOrCreateProfileAsync(userId, user.Username);

            // Check privacy settings
            var visibilityError = CheckProfileVisibility(profile, userId, currentUserId.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }

            // Get last seen from online status
            var onlineStatus = _socialRepository.GetOnlineStatus(userId);
            var lastSeen = onlineStatus?.LastSeen ?? profile.UpdatedAt;

            // Return explicit object to ensure correct data
            return Ok(new
            {
                id = profile.Id,
                userId = profile.UserId,
                username = user.Username,  // Always from Jellyfin
                bio = profile.Bio,
                avatarUrl = profile.AvatarUrl,
                headerMediaUrl = profile.HeaderMediaUrl,
                headerMediaType = profile.HeaderMediaType,
                createdAt = profile.CreatedAt,
                updatedAt = lastSeen,
                privacy = profile.Privacy,
                favorites = profile.Favorites ?? new List<FavoriteItem>(),
                favoriteRows = profile.FavoriteRows ?? new List<FavoriteRow>()
            });
        }

        /// <summary>
        /// Gets a user's profile statistics.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>The user's stats.</returns>
        [HttpGet("Profile/{userId}/Stats")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<object> GetProfileStats([FromRoute] [Required] Guid userId)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            // Get user from Jellyfin
            var user = _userManager.GetUserById(userId);
            if (user == null)
            {
                return NotFound(new { error = "User not found" });
            }

            // Get profile for privacy settings
            var profile = _socialRepository.GetProfile(userId);
            var isOwnProfile = currentUserId.Value == userId;
            var areFriends = !isOwnProfile && _socialRepository.AreFriends(currentUserId.Value, userId);

            // Check privacy for friends list visibility
            var canSeeFriendsList = isOwnProfile ||
                profile?.Privacy.ShowFriendsList == "Everyone" ||
                (profile?.Privacy.ShowFriendsList == "Friends" && areFriends);

            // Check privacy for watch history visibility
            var canSeeWatchHistory = isOwnProfile ||
                profile?.Privacy.ShowWatchedHistory == "Everyone" ||
                (profile?.Privacy.ShowWatchedHistory == "Friends" && areFriends);

            // Get friends count (respect privacy)
            int friendsCount = 0;
            if (canSeeFriendsList)
            {
                var friendIds = _socialRepository.GetFriendIds(userId);
                friendsCount = friendIds.Count;
            }

            // Get ratings data
            var userRatings = _ratingsRepository.GetUserRatings(userId);
            var ratingsCount = userRatings.Count;
            var reviewsCount = Plugin.ReviewsEnabled ? userRatings.Count(r => !string.IsNullOrWhiteSpace(r.ReviewText)) : 0;
            var averageRating = ratingsCount > 0
                ? Math.Round(userRatings.Average(r => r.Rating), 1)
                : 0;

            // Get how many ratings this user received (ratings on their reviews - not implemented yet)
            // For now, we can skip this or show 0

            // Calculate member duration
            var memberSince = profile?.CreatedAt ?? DateTime.UtcNow;
            var memberDays = (int)(DateTime.UtcNow - memberSince).TotalDays;

            // Films / shows / hours come from playback, folded together with anything the user
            // rated but never marked as played.
            //
            // Ratings alone used to be the only source, which reads 0 for anyone who watches
            // without rating - the common case on a family server. That rendered a profile
            // showing "0 FILMS / 0 HOURS" directly beside a taste chart reporting hundreds of
            // hours, both on the same screen and both correct by their own definition. Playback
            // alone has the opposite hole (people who rate without playing), so count the union.
            int moviesWatched = 0;
            int seriesWatched = 0;
            double totalMinutes = 0;
            IReadOnlySet<Guid> alreadyCounted = new HashSet<Guid>();

            if (canSeeWatchHistory)
            {
                // Cached, and the same profile the taste chart is drawn from, so the two panels
                // can no longer disagree about how much this person has watched.
                var watched = _genreAffinity.GetProfile(userId);
                moviesWatched = watched.MovieCount;
                seriesWatched = watched.SeriesCount;
                totalMinutes = watched.PlayedMinutes;
                // Played movies and episodes, plus the SERIES those episodes belong to: a rating on
                // a show is stored against the series, so without the series ids every show that
                // was both watched and rated was counted twice (issue #107).
                var counted = new HashSet<Guid>(watched.PlayedItemIds);
                counted.UnionWith(watched.PlayedSeriesIds);
                alreadyCounted = counted;
            }

            try
            {
                var ratedIds = userRatings
                    .Select(r => r.ItemId)
                    .Where(id => id != Guid.Empty && !alreadyCounted.Contains(id))
                    .Distinct()
                    .ToArray();

                if (ratedIds.Length > 0)
                {
                    foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { ItemIds = ratedIds }))
                    {
                        if (item is MediaBrowser.Controller.Entities.Movies.Movie)
                        {
                            moviesWatched++;
                        }
                        else if (item is MediaBrowser.Controller.Entities.TV.Series)
                        {
                            seriesWatched++;
                        }

                        if (item.RunTimeTicks.HasValue)
                        {
                            totalMinutes += item.RunTimeTicks.Value / (double)TimeSpan.TicksPerMinute;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fold rated items into stats for user {UserId}", userId);
            }

            var totalWatchHours = (int)(totalMinutes / 60);

            return Ok(new
            {
                friendsCount,
                ratingsCount,
                reviewsCount,
                averageRating,
                memberDays,
                moviesWatched,
                seriesWatched,
                totalWatchHours
            });
        }

        /// <summary>
        /// Registers that the current user is viewing a profile (for real-time updates).
        /// </summary>
        /// <param name="userId">The profile user ID being viewed.</param>
        /// <returns>Success status.</returns>
        [HttpPost("Profile/{userId}/View")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult RegisterProfileView([FromRoute] [Required] Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            _webSocketListener.RegisterProfileViewer(currentUserId.Value, userId);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Unregisters profile view (when closing profile modal).
        /// </summary>
        /// <returns>Success status.</returns>
        [HttpDelete("Profile/View")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult UnregisterProfileView()
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            _webSocketListener.UnregisterProfileViewer(currentUserId.Value);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Updates the current user's profile.
        /// </summary>
        /// <param name="request">The profile update request.</param>
        /// <returns>The updated profile.</returns>
        [HttpPost("Profile")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult<UserProfile>> UpdateProfile([FromBody] ProfileUpdateRequest request)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var user = _userManager.GetUserById(userId.Value);
            if (user == null)
            {
                return Unauthorized();
            }

            var profile = await _socialRepository.GetOrCreateProfileAsync(userId.Value, user.Username);

            // Update allowed fields (sanitize input)
            if (request.Bio != null)
            {
                // Limit bio length and sanitize
                profile.Bio = SanitizeInput(request.Bio, 500);
            }

            if (request.Privacy != null)
            {
                // Validate and apply privacy settings
                if (IsValidPrivacySetting(request.Privacy.ProfileVisibility))
                {
                    profile.Privacy.ProfileVisibility = request.Privacy.ProfileVisibility;
                }
                if (IsValidVisibilitySetting(request.Privacy.ShowOnlineStatus))
                {
                    profile.Privacy.ShowOnlineStatus = request.Privacy.ShowOnlineStatus;
                }
                if (IsValidVisibilitySetting(request.Privacy.ShowWatchedHistory))
                {
                    profile.Privacy.ShowWatchedHistory = request.Privacy.ShowWatchedHistory;
                }
                if (IsValidVisibilitySetting(request.Privacy.ShowFriendsList))
                {
                    profile.Privacy.ShowFriendsList = request.Privacy.ShowFriendsList;
                }
                if (IsValidVisibilitySetting(request.Privacy.ShowCurrentlyWatching))
                {
                    profile.Privacy.ShowCurrentlyWatching = request.Privacy.ShowCurrentlyWatching;
                }
                if (IsValidAllowSetting(request.Privacy.AllowFriendRequests))
                {
                    profile.Privacy.AllowFriendRequests = request.Privacy.AllowFriendRequests;
                }
                if (IsValidVisibilitySetting(request.Privacy.AllowMessages))
                {
                    profile.Privacy.AllowMessages = request.Privacy.AllowMessages;
                }
            }

            var updated = await _socialRepository.SaveProfileAsync(profile);
            _logger.LogInformation("[Social] Profile updated for user {Username}", user.Username);

            return Ok(updated);
        }

        private string HeaderMediaDir => System.IO.Path.Combine(_appPaths.DataPath, "ratings", "social", "media");

        /// <summary>
        /// Uploads a looping GIF/video shown behind the current user's profile header.
        /// </summary>
        /// <param name="file">The uploaded media file (GIF, MP4 or WEBM).</param>
        /// <returns>The stored media URL and type.</returns>

        /// <summary>
        /// Whether the leading bytes match the container the extension claimed.
        /// </summary>
        /// <remarks>
        /// GIF starts with GIF87a/GIF89a, WebM with the EBML magic, and ISO-BMFF (MP4) carries
        /// "ftyp" at offset 4 rather than at the start.
        /// </remarks>
        /// <param name="mediaType">"gif" or "video".</param>
        /// <param name="head">The first bytes of the upload.</param>
        /// <param name="read">How many bytes were actually read.</param>
        /// <returns>True when the bytes match.</returns>
        private static bool HeaderMediaBytesMatch(string mediaType, byte[] head, int read)
        {
            if (read < 12)
            {
                return false;
            }

            if (mediaType == "gif")
            {
                return head[0] == 0x47 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x38;
            }

            // WebM / Matroska
            if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            {
                return true;
            }

            // ISO base media (MP4): "ftyp" at offset 4
            return head[4] == 0x66 && head[5] == 0x74 && head[6] == 0x79 && head[7] == 0x70;
        }

        [HttpPost("MyProfile/HeaderMedia")]
        [Authorize]
        [RequestSizeLimit(26000000)]
        public async Task<ActionResult> UploadHeaderMedia(IFormFile file)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var user = _userManager.GetUserById(userId.Value);
            if (user == null)
            {
                return Unauthorized();
            }

            if (file == null || file.Length == 0)
            {
                return BadRequest("No file uploaded");
            }

            if (file.Length > 25_000_000)
            {
                return BadRequest("File too large (max 25 MB)");
            }

            var ext = (System.IO.Path.GetExtension(file.FileName) ?? string.Empty).ToLowerInvariant();
            string mediaType;
            if (ext == ".gif")
            {
                mediaType = "gif";
            }
            else if (ext == ".mp4" || ext == ".webm")
            {
                mediaType = "video";
            }
            else
            {
                return BadRequest("Unsupported file type. Use GIF, MP4 or WEBM.");
            }

            // The extension decided the type above, and the extension comes from the uploader.
            // Confirm the bytes agree before this lands in a directory served anonymously by
            // GetHeaderMedia, so the endpoint cannot be used to host arbitrary content from
            // this origin under an image or video content type.
            using (var probe = file.OpenReadStream())
            {
                var head = new byte[16];
                var read = await probe.ReadAsync(head, 0, head.Length).ConfigureAwait(false);
                if (!HeaderMediaBytesMatch(mediaType, head, read))
                {
                    return BadRequest("That file is not a valid GIF, MP4 or WEBM.");
                }
            }

            var dir = HeaderMediaDir;
            System.IO.Directory.CreateDirectory(dir);

            // Remove any previous header media for this user (any extension).
            var prefix = userId.Value.ToString("N") + "_header";
            foreach (var old in System.IO.Directory.GetFiles(dir, prefix + ".*"))
            {
                try { System.IO.File.Delete(old); } catch (System.IO.IOException) { }
            }

            var fullPath = System.IO.Path.Combine(dir, prefix + ext);
            using (var stream = System.IO.File.Create(fullPath))
            {
                await file.CopyToAsync(stream).ConfigureAwait(false);
            }

            var profile = await _socialRepository.GetOrCreateProfileAsync(userId.Value, user.Username);
            // Versioned URL so the browser refetches after a new upload.
            profile.HeaderMediaUrl = "/Social/Profile/" + userId.Value.ToString("N") + "/HeaderMedia?v=" + DateTime.UtcNow.Ticks;
            profile.HeaderMediaType = mediaType;
            await _socialRepository.SaveProfileAsync(profile);

            _logger.LogInformation("[Social] Header media uploaded for {Username} ({Type})", user.Username, mediaType);
            return Ok(new { headerMediaUrl = profile.HeaderMediaUrl, headerMediaType = mediaType });
        }

        /// <summary>
        /// Serves a user's uploaded header media. Anonymous so it works in plain img/video tags.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>The media file.</returns>
        [HttpGet("Profile/{userId}/HeaderMedia")]
        [AllowAnonymous]
        public ActionResult GetHeaderMedia([FromRoute] [Required] Guid userId)
        {
            var dir = HeaderMediaDir;
            if (!System.IO.Directory.Exists(dir))
            {
                return NotFound();
            }

            var files = System.IO.Directory.GetFiles(dir, userId.ToString("N") + "_header.*");
            if (files.Length == 0)
            {
                return NotFound();
            }

            var path = files[0];
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            var contentType = ext == ".gif" ? "image/gif" : (ext == ".webm" ? "video/webm" : "video/mp4");
            Response.Headers["Cache-Control"] = "public, max-age=86400";
            return PhysicalFile(path, contentType, enableRangeProcessing: true);
        }

        /// <summary>
        /// Removes the current user's header media.
        /// </summary>
        /// <returns>Success.</returns>
        [HttpDelete("MyProfile/HeaderMedia")]
        [Authorize]
        public async Task<ActionResult> DeleteHeaderMedia()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var user = _userManager.GetUserById(userId.Value);
            if (user == null)
            {
                return Unauthorized();
            }

            var dir = HeaderMediaDir;
            if (System.IO.Directory.Exists(dir))
            {
                foreach (var old in System.IO.Directory.GetFiles(dir, userId.Value.ToString("N") + "_header.*"))
                {
                    try { System.IO.File.Delete(old); } catch (System.IO.IOException) { }
                }
            }

            var profile = await _socialRepository.GetOrCreateProfileAsync(userId.Value, user.Username);
            profile.HeaderMediaUrl = string.Empty;
            profile.HeaderMediaType = string.Empty;
            await _socialRepository.SaveProfileAsync(profile);
            return Ok(new { success = true });
        }

        #region Friend Requests

        /// <summary>
        /// Sends a friend request to another user.
        /// </summary>
        /// <param name="targetUserId">The target user's ID.</param>
        /// <returns>The created friend request.</returns>
        [HttpPost("FriendRequest/{targetUserId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult<object>> SendFriendRequest([FromRoute] [Required] Guid targetUserId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Validation: Cannot send to self
            if (userId.Value == targetUserId)
            {
                _logger.LogWarning("[Social] User {UserId} tried to send friend request to self", userId);
                return BadRequest(new { success = false, error = "Cannot send friend request to yourself" });
            }

            // Get current user info
            var currentUser = _userManager.GetUserById(userId.Value);
            if (currentUser == null)
            {
                return Unauthorized();
            }

            // Get target user info
            var targetUser = _userManager.GetUserById(targetUserId);
            if (targetUser == null)
            {
                return BadRequest(new { success = false, error = "User not found" });
            }

            // Validation: Check if either user has blocked the other
            if (_socialRepository.IsBlockedEitherWay(userId.Value, targetUserId))
            {
                _logger.LogWarning("[Social] User {From} tried to send friend request to {To} but blocked", currentUser.Username, targetUser.Username);
                return BadRequest(new { success = false, error = "Cannot send friend request to this user" });
            }

            // Validation: Check if already friends
            if (_socialRepository.AreFriends(userId.Value, targetUserId))
            {
                _logger.LogWarning("[Social] User {From} tried to send friend request to {To} but already friends", currentUser.Username, targetUser.Username);
                return BadRequest(new { success = false, error = "Already friends with this user" });
            }

            // Validation: Check if request already pending (either direction)
            if (_socialRepository.HasPendingRequest(userId.Value, targetUserId))
            {
                _logger.LogWarning("[Social] User {From} tried to send duplicate friend request to {To}", currentUser.Username, targetUser.Username);
                return BadRequest(new { success = false, error = "Friend request already sent" });
            }

            if (_socialRepository.HasPendingRequest(targetUserId, userId.Value))
            {
                _logger.LogWarning("[Social] User {From} has pending request from {To}", currentUser.Username, targetUser.Username);
                return BadRequest(new { success = false, error = "This user already sent you a friend request" });
            }

            // Validation: Check if target allows friend requests
            var targetProfile = _socialRepository.GetProfile(targetUserId);
            if (targetProfile != null && targetProfile.Privacy.AllowFriendRequests == "Nobody")
            {
                _logger.LogWarning("[Social] User {From} tried to send friend request to {To} but requests disabled", currentUser.Username, targetUser.Username);
                return BadRequest(new { success = false, error = "This user is not accepting friend requests" });
            }

            // Create the friend request
            var request = new FriendRequest
            {
                FromUserId = userId.Value,
                FromUsername = currentUser.Username,
                ToUserId = targetUserId,
                ToUsername = targetUser.Username
            };

            var created = await _socialRepository.CreateFriendRequestAsync(request);

            // Create notification for target user
            await _socialRepository.CreateFriendRequestNotificationAsync(targetUserId, currentUser.Username, userId.Value);

            _logger.LogInformation("[Social] Friend request sent: {From} -> {To}", currentUser.Username, targetUser.Username);

            return Ok(new
            {
                success = true,
                requestId = created.Id,
                message = $"Friend request sent to {targetUser.Username}"
            });
        }

        /// <summary>
        /// Gets incoming friend requests for the current user.
        /// </summary>
        /// <returns>List of incoming requests.</returns>
        [HttpGet("FriendRequests/Incoming")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetIncomingFriendRequests()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var requests = _socialRepository.GetIncomingRequests(userId.Value);

            return Ok(new { requests });
        }

        /// <summary>
        /// Gets outgoing friend requests for the current user.
        /// </summary>
        /// <returns>List of outgoing requests.</returns>
        [HttpGet("FriendRequests/Outgoing")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetOutgoingFriendRequests()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var requests = _socialRepository.GetOutgoingRequests(userId.Value);

            return Ok(new { requests });
        }

        /// <summary>
        /// Accepts a friend request.
        /// </summary>
        /// <param name="requestId">The request ID.</param>
        /// <returns>Success status.</returns>
        [HttpPost("FriendRequest/{requestId}/Accept")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> AcceptFriendRequest([FromRoute] [Required] Guid requestId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var request = _socialRepository.GetFriendRequest(requestId);
            if (request == null)
            {
                return NotFound(new { success = false, error = "Friend request not found" });
            }

            // Only the target can accept
            if (request.ToUserId != userId.Value)
            {
                return BadRequest(new { success = false, error = "You cannot accept this request" });
            }

            // Must be pending
            if (request.Status != "pending")
            {
                return BadRequest(new { success = false, error = "Request is no longer pending" });
            }

            // Update request status
            await _socialRepository.UpdateFriendRequestStatusAsync(requestId, "accepted");

            // Create friendship
            await _socialRepository.CreateFriendshipAsync(request.FromUserId, request.ToUserId);

            // Notify the original sender that their request was accepted
            var currentUser = _userManager.GetUserById(userId.Value);
            if (currentUser != null)
            {
                await _socialRepository.CreateFriendAcceptedNotificationAsync(request.FromUserId, currentUser.Username, userId.Value);
            }

            _logger.LogInformation("[Social] Friend request accepted: {From} <-> {To}", request.FromUsername, request.ToUsername);

            return Ok(new
            {
                success = true,
                message = $"You are now friends with {request.FromUsername}"
            });
        }

        /// <summary>
        /// Rejects a friend request.
        /// </summary>
        /// <param name="requestId">The request ID.</param>
        /// <returns>Success status.</returns>
        [HttpPost("FriendRequest/{requestId}/Reject")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> RejectFriendRequest([FromRoute] [Required] Guid requestId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var request = _socialRepository.GetFriendRequest(requestId);
            if (request == null)
            {
                return NotFound(new { success = false, error = "Friend request not found" });
            }

            // Only the target can reject
            if (request.ToUserId != userId.Value)
            {
                return BadRequest(new { success = false, error = "You cannot reject this request" });
            }

            // Must be pending
            if (request.Status != "pending")
            {
                return BadRequest(new { success = false, error = "Request is no longer pending" });
            }

            // Update request status
            await _socialRepository.UpdateFriendRequestStatusAsync(requestId, "rejected");

            _logger.LogInformation("[Social] Friend request rejected: {From} -> {To}", request.FromUsername, request.ToUsername);

            return Ok(new
            {
                success = true,
                message = "Friend request rejected"
            });
        }

        /// <summary>
        /// Cancels an outgoing friend request.
        /// </summary>
        /// <param name="requestId">The request ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("FriendRequest/{requestId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> CancelFriendRequest([FromRoute] [Required] Guid requestId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var request = _socialRepository.GetFriendRequest(requestId);
            if (request == null)
            {
                return NotFound(new { success = false, error = "Friend request not found" });
            }

            // Only the sender can cancel
            if (request.FromUserId != userId.Value)
            {
                return BadRequest(new { success = false, error = "You cannot cancel this request" });
            }

            // Must be pending
            if (request.Status != "pending")
            {
                return BadRequest(new { success = false, error = "Request is no longer pending" });
            }

            // Delete request
            await _socialRepository.DeleteFriendRequestAsync(requestId);

            _logger.LogInformation("[Social] Friend request cancelled: {From} -> {To}", request.FromUsername, request.ToUsername);

            return Ok(new
            {
                success = true,
                message = "Friend request cancelled"
            });
        }

        /// <summary>
        /// Gets the current user's friends list.
        /// </summary>
        /// <returns>List of friends.</returns>
        [HttpGet("Friends")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFriends()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var friendIds = _socialRepository.GetFriendIds(userId.Value);
            var friends = new System.Collections.Generic.List<object>();

            foreach (var friendId in friendIds)
            {
                var user = _userManager.GetUserById(friendId);
                var profile = _socialRepository.GetProfile(friendId);
                var friendship = _socialRepository.GetFriendships(userId.Value)
                    .FirstOrDefault(f => f.UserId1 == friendId || f.UserId2 == friendId);

                friends.Add(new
                {
                    userId = friendId,
                    username = user?.Username ?? "Unknown",
                    avatarUrl = profile?.AvatarUrl ?? string.Empty,
                    friendsSince = friendship?.CreatedAt
                });
            }

            return Ok(new
            {
                friends,
                totalCount = friends.Count
            });
        }

        /// <summary>
        /// Removes a friend.
        /// </summary>
        /// <param name="friendUserId">The friend's user ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("Friend/{friendUserId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> RemoveFriend([FromRoute] [Required] Guid friendUserId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            if (!_socialRepository.AreFriends(userId.Value, friendUserId))
            {
                return BadRequest(new { success = false, error = "Not friends with this user" });
            }

            await _socialRepository.DeleteFriendshipAsync(userId.Value, friendUserId);

            var friendUser = _userManager.GetUserById(friendUserId);
            _logger.LogInformation("[Social] Friendship removed: {User1} <-> {User2}", userId, friendUserId);

            return Ok(new
            {
                success = true,
                message = $"Removed {friendUser?.Username ?? "user"} from friends"
            });
        }

        #endregion

        #region Notifications

        /// <summary>
        /// Gets notifications for the current user.
        /// </summary>
        /// <param name="unreadOnly">Only return unread notifications.</param>
        /// <param name="limit">Maximum number to return.</param>
        /// <param name="offset">Offset for pagination.</param>
        /// <returns>List of notifications.</returns>
        [HttpGet("Notifications")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetNotifications([FromQuery] bool unreadOnly = false, [FromQuery] int limit = 20, [FromQuery] int offset = 0)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var notifications = _socialRepository.GetNotifications(userId.Value, unreadOnly, limit, offset);
            var unreadCount = _socialRepository.GetUnreadNotificationCount(userId.Value);

            return Ok(new
            {
                notifications,
                unreadCount
            });
        }

        /// <summary>
        /// Gets unread notification count.
        /// </summary>
        /// <returns>Unread count.</returns>
        [HttpGet("Notifications/UnreadCount")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetUnreadNotificationCount()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var count = _socialRepository.GetUnreadNotificationCount(userId.Value);

            return Ok(new { unreadCount = count });
        }

        /// <summary>
        /// Marks a notification as read.
        /// </summary>
        /// <param name="notificationId">The notification ID.</param>
        /// <returns>Success status.</returns>
        [HttpPost("Notifications/{notificationId}/Read")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> MarkNotificationAsRead([FromRoute] [Required] Guid notificationId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var success = await _socialRepository.MarkNotificationAsReadAsync(notificationId, userId.Value);
            if (!success)
            {
                return NotFound(new { success = false, error = "Notification not found" });
            }

            return Ok(new { success = true });
        }

        /// <summary>
        /// Marks all notifications as read.
        /// </summary>
        /// <returns>Number marked.</returns>
        [HttpPost("Notifications/ReadAll")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> MarkAllNotificationsAsRead()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var count = await _socialRepository.MarkAllNotificationsAsReadAsync(userId.Value);

            return Ok(new { success = true, markedCount = count });
        }

        /// <summary>
        /// Deletes a notification.
        /// </summary>
        /// <param name="notificationId">The notification ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("Notifications/{notificationId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> DeleteNotification([FromRoute] [Required] Guid notificationId)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var success = await _socialRepository.DeleteNotificationAsync(notificationId, userId.Value);
            if (!success)
            {
                return NotFound(new { success = false, error = "Notification not found" });
            }

            return Ok(new { success = true });
        }

        #endregion

        #region Online Status

        /// <summary>
        /// Updates the user's heartbeat (marks them as online).
        /// </summary>
        /// <param name="request">Optional watching info from client for instant updates.</param>
        /// <returns>Current status info.</returns>
        [HttpPost("Heartbeat")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> Heartbeat()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Heartbeat ONLY updates online status, NOT watching
            var status = await _socialRepository.UpdateHeartbeatOnlyAsync(userId.Value);

            // Broadcast status update (with current watching info from repository)
            var user = _userManager.GetUserById(userId.Value);
            if (user != null)
            {
                _ = _webSocketListener.BroadcastStatusUpdateAsync(userId.Value, user.Username, status, status.Watching);
            }

            return Ok(new { status = status.Status });
        }

        /// <summary>
        /// Sets what the user is currently watching. Completely separate from online status.
        /// </summary>
        [HttpPost("Watching")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> SetWatching([FromBody] WatchingInfo watching)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var currentWatching = new CurrentlyWatching
            {
                ItemId = watching.ItemId,
                Title = watching.Title ?? "Unknown",
                Type = watching.Type ?? "Video",
                SeriesName = watching.SeriesName,
                EpisodeInfo = watching.EpisodeInfo,
                PositionTicks = watching.PositionTicks,
                DurationTicks = watching.DurationTicks,
                StartedAt = DateTime.UtcNow
            };

            // ONLY update watching - this does NOT affect online status
            await _socialRepository.SetWatchingOnlyAsync(userId.Value, currentWatching);

            // Broadcast ONLY the watching update, not status
            var user = _userManager.GetUserById(userId.Value);
            if (user != null)
            {
                _ = _webSocketListener.BroadcastWatchingUpdateAsync(userId.Value, user.Username, currentWatching);
            }

            return Ok(new { success = true });
        }

        /// <summary>
        /// Clears what the user is watching. Completely separate from online status.
        /// </summary>
        [HttpPost("StopWatching")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> StopWatching()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // ONLY clear watching - this does NOT affect online status
            await _socialRepository.ClearWatchingOnlyAsync(userId.Value);

            // Broadcast ONLY the watching update (cleared), not status
            var user = _userManager.GetUserById(userId.Value);
            if (user != null)
            {
                _ = _webSocketListener.BroadcastWatchingUpdateAsync(userId.Value, user.Username, null);
            }

            return Ok(new { success = true });
        }

        // Legacy endpoint for backwards compatibility - redirects to new endpoints
        [HttpPost("HeartbeatLegacy")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> HeartbeatLegacy([FromBody] HeartbeatRequest? request = null)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            CurrentlyWatching? watching = null;
            if (request?.Watching != null)
            {
                watching = new CurrentlyWatching
                {
                    ItemId = request.Watching.ItemId,
                    Title = request.Watching.Title ?? "Unknown",
                    Type = request.Watching.Type ?? "Video",
                    SeriesName = request.Watching.SeriesName,
                    EpisodeInfo = request.Watching.EpisodeInfo,
                    PositionTicks = request.Watching.PositionTicks,
                    DurationTicks = request.Watching.DurationTicks,
                    StartedAt = DateTime.UtcNow
                };
            }

            var status = await _socialRepository.UpdateHeartbeatAsync(userId.Value, watching);
            var user = _userManager.GetUserById(userId.Value);
            if (user != null)
            {
                _ = _webSocketListener.BroadcastStatusUpdateAsync(userId.Value, user.Username, status, watching);
            }

            return Ok(new
            {
                status = status.Status,
                watching = watching != null ? new
                {
                    title = watching.Title,
                    type = watching.Type,
                    seriesName = watching.SeriesName,
                    episodeInfo = watching.EpisodeInfo,
                    position = watching.FormattedPosition,
                    duration = watching.FormattedDuration,
                    progress = watching.ProgressPercent
                } : null
            });
        }

        /// <summary>
        /// Marks the user as offline (called on logout or page unload).
        /// </summary>
        /// <returns>Success status.</returns>
        [HttpPost("Offline")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> GoOffline()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Set user's status to offline
            var status = _socialRepository.SetUserOffline(userId.Value);

            // Broadcast offline status to friends and profile viewers (skip rate limit for immediate update)
            var user = _userManager.GetUserById(userId.Value);
            if (user != null && status != null)
            {
                await _webSocketListener.BroadcastStatusUpdateAsync(userId.Value, user.Username, status, null, skipRateLimit: true);
            }

            return Ok(new { success = true });
        }

        /// <summary>
        /// Gets online status for all friends.
        /// </summary>
        /// <returns>Friends' online statuses.</returns>
        [HttpGet("OnlineStatus")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetOnlineStatus()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Get friend IDs
            var friendIds = _socialRepository.GetFriendIds(userId.Value);

            // Get their online statuses
            var statuses = _socialRepository.GetOnlineStatuses(friendIds);

            // Build response respecting privacy settings
            var friends = new System.Collections.Generic.List<object>();

            foreach (var friendId in friendIds)
            {
                var user = _userManager.GetUserById(friendId);
                var profile = _socialRepository.GetProfile(friendId);
                statuses.TryGetValue(friendId, out var friendStatus);

                // Check privacy - respect ShowOnlineStatus and ShowCurrentlyWatching
                var showStatus = profile == null ||
                    profile.Privacy.ShowOnlineStatus == "Everyone" ||
                    (profile.Privacy.ShowOnlineStatus == "Friends" && _socialRepository.AreFriends(userId.Value, friendId));

                var showWatching = profile == null ||
                    profile.Privacy.ShowCurrentlyWatching == "Everyone" ||
                    (profile.Privacy.ShowCurrentlyWatching == "Friends" && _socialRepository.AreFriends(userId.Value, friendId));

                // Handle Invisible - appears as Offline
                var effectiveStatus = friendStatus?.Status ?? "Offline";
                if (effectiveStatus == "Invisible")
                {
                    effectiveStatus = "Offline";
                }

                friends.Add(new
                {
                    userId = friendId,
                    username = user?.Username ?? "Unknown",
                    status = showStatus ? effectiveStatus : "Offline",
                    lastSeen = showStatus ? friendStatus?.LastSeen : null,
                    watching = showWatching && effectiveStatus != "Offline" && friendStatus?.Watching != null ? new
                    {
                        itemId = friendStatus.Watching.ItemId,
                        title = friendStatus.Watching.Title,
                        type = friendStatus.Watching.Type,
                        seriesName = friendStatus.Watching.SeriesName,
                        episodeInfo = friendStatus.Watching.EpisodeInfo,
                        position = friendStatus.Watching.FormattedPosition,
                        duration = friendStatus.Watching.FormattedDuration,
                        progress = friendStatus.Watching.ProgressPercent
                    } : null
                });
            }

            return Ok(new { friends });
        }

        /// <summary>
        /// Gets all online users (for testing/discovery).
        /// </summary>
        /// <returns>All users with online status.</returns>
        [HttpGet("AllOnlineUsers")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetAllOnlineUsers()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Get all users except current user
            var allUsers = JellyfinCompat.GetAllUsers(_userManager).Where(u => u.Id != userId.Value).ToList();
            var userIds = allUsers.Select(u => u.Id).ToList();

            // Get their online statuses
            var statuses = _socialRepository.GetOnlineStatuses(userIds);

            // Build response
            var users = new System.Collections.Generic.List<object>();

            foreach (var user in allUsers)
            {
                var profile = _socialRepository.GetProfile(user.Id);
                statuses.TryGetValue(user.Id, out var userStatus);
                var isFriend = _socialRepository.AreFriends(userId.Value, user.Id);

                // Check privacy - respect ShowOnlineStatus
                var showStatus = profile == null ||
                    profile.Privacy.ShowOnlineStatus == "Everyone" ||
                    (profile.Privacy.ShowOnlineStatus == "Friends" && isFriend);

                // Handle Invisible - appears as Offline
                var effectiveStatus = userStatus?.Status ?? "Offline";
                if (effectiveStatus == "Invisible")
                {
                    effectiveStatus = "Offline";
                }

                // Only show users who are Online (skip Away and Offline)
                var displayStatus = showStatus ? effectiveStatus : "Offline";
                if (displayStatus != "Online")
                {
                    continue; // Skip non-online users
                }

                users.Add(new
                {
                    userId = user.Id,
                    username = user.Username,
                    status = displayStatus,
                    isFriend,
                    lastSeen = showStatus ? userStatus?.LastSeen : null
                });
            }

            // Sort by username
            var sortedUsers = users
                .OrderBy(u => ((dynamic)u).username)
                .ToList();

            return Ok(new { users = sortedUsers });
        }

        /// <summary>
        /// Sets the user's manual status.
        /// </summary>
        /// <param name="request">Status request.</param>
        /// <returns>Success status.</returns>
        [HttpPost("Status")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> SetStatus([FromBody] SetStatusRequest request)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            // Validate status value
            var validStatuses = new[] { "Online", "Away", "DoNotDisturb", "Invisible", null };
            if (!validStatuses.Contains(request.Status))
            {
                return BadRequest(new { success = false, error = "Invalid status. Valid values: Online, Away, DoNotDisturb, Invisible, or null to clear." });
            }

            await _socialRepository.SetManualStatusAsync(userId.Value, request.Status);

            return Ok(new
            {
                success = true,
                status = request.Status ?? "auto",
                message = request.Status == null ? "Status set to automatic" : $"Status set to {request.Status}"
            });
        }

        #endregion

        #region Helper Methods

        // Token -> user cache for the rare path that still has to ask the session manager.
        // See GetCurrentUserId: the claim below covers virtually every real request, so this
        // exists to keep the fallback from blocking a thread more than once per token.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Guid UserId, DateTime Expires)> _tokenUserCache
            = new(StringComparer.Ordinal);

        /// <summary>
        /// Resolves the calling user.
        /// </summary>
        /// <remarks>
        /// This used to read ONLY the raw <c>X-Emby-Token</c> header. Jellyfin accepts a token in
        /// several forms - that header, <c>Authorization: MediaBrowser ... Token="..."</c>,
        /// <c>X-Emby-Authorization</c>, and API keys - so any client using the standard form got a
        /// 401 from every /Social endpoint while the identical request succeeded against /Ratings,
        /// which reads the claim. That made the social API unusable from anything but the bundled
        /// web client (reported by a TV client author).
        ///
        /// The claim is now checked first. Jellyfin's authentication middleware populates it
        /// however the token arrived, so this is both correct for all callers and synchronous -
        /// which also takes the old <c>.Result</c> sync-over-async off the request path.
        /// </remarks>
        /// <returns>The user id, or null when unauthenticated.</returns>
        /// <summary>
        /// Keeps profile style values to plain CSS values. They are shown to everyone who opens
        /// the profile, so nothing that can close a declaration, a rule or a tag is stored, each
        /// value is length-capped, and the background image must be an http(s) or same-server URL.
        /// </summary>
        /// <param name="style">The submitted style, cleaned in place.</param>
        private static void SanitizeProfileStyle(UserProfileStyle style)
        {
            static string Css(string? value, string fallback, int max = 200)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return fallback;
                }

                var v = value.Trim();
                if (v.Length > max || v.IndexOfAny(new[] { '<', '>', ';', '{', '}', '\\', '"', '`' }) >= 0
                    || v.Contains("url(", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("expression", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("@import", StringComparison.OrdinalIgnoreCase))
                {
                    return fallback;
                }

                return v;
            }

            var d = new UserProfileStyle();
            style.BackgroundType = Css(style.BackgroundType, d.BackgroundType, 20);
            style.BackgroundColor = Css(style.BackgroundColor, d.BackgroundColor);
            style.BackgroundGradient = string.IsNullOrWhiteSpace(style.BackgroundGradient) ? null : Css(style.BackgroundGradient, string.Empty, 400);
            style.Theme = Css(style.Theme, d.Theme, 20);
            style.AccentColor = Css(style.AccentColor, d.AccentColor);
            style.FontFamily = Css(style.FontFamily, d.FontFamily);
            style.UsernameColor = Css(style.UsernameColor, d.UsernameColor);
            style.BioColor = Css(style.BioColor, d.BioColor);
            style.StatsNumberColor = Css(style.StatsNumberColor, d.StatsNumberColor);
            style.StatsLabelColor = Css(style.StatsLabelColor, d.StatsLabelColor);
            style.TabActiveColor = Css(style.TabActiveColor, d.TabActiveColor);
            style.TabInactiveColor = Css(style.TabInactiveColor, d.TabInactiveColor);
            style.SectionHeaderColor = Css(style.SectionHeaderColor, d.SectionHeaderColor);
            style.CardBackgroundColor = Css(style.CardBackgroundColor, d.CardBackgroundColor);
            style.CardBorderColor = Css(style.CardBorderColor, d.CardBorderColor);
            style.CardTextColor = Css(style.CardTextColor, d.CardTextColor);
            style.CardShadow = Css(style.CardShadow, d.CardShadow);
            style.ReviewTextColor = Css(style.ReviewTextColor, d.ReviewTextColor);
            style.PosterBorderColor = Css(style.PosterBorderColor, d.PosterBorderColor);
            style.PosterShadow = Css(style.PosterShadow, d.PosterShadow);
            style.PosterHoverEffect = Css(style.PosterHoverEffect, d.PosterHoverEffect, 20);
            style.RatingStarsColor = Css(style.RatingStarsColor, d.RatingStarsColor);
            style.LinkColor = Css(style.LinkColor, d.LinkColor);
            style.LikeColor = Css(style.LikeColor, d.LikeColor);
            style.BackgroundBlur = Math.Clamp(style.BackgroundBlur, 0, 50);
            style.BackgroundOverlayOpacity = Math.Clamp(style.BackgroundOverlayOpacity, 0, 100);
            style.CardBorderRadius = Math.Clamp(style.CardBorderRadius, 0, 50);

            var img = style.BackgroundImageUrl?.Trim();
            if (string.IsNullOrEmpty(img))
            {
                style.BackgroundImageUrl = null;
            }
            else if (img.Length > 1000 || img.IndexOfAny(new[] { '"', '\'', '(', ')', '<', '>', '\\', ' ' }) >= 0)
            {
                style.BackgroundImageUrl = null;
            }
            else if (img.StartsWith('/') && !img.StartsWith("//", StringComparison.Ordinal))
            {
                style.BackgroundImageUrl = img;
            }
            else
            {
                style.BackgroundImageUrl = Uri.TryCreate(img, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? img : null;
            }
        }

        private bool IsAdmin(Guid userId)
        {
            try
            {
                var user = _userManager.GetUserById(userId);
                return user != null && user.HasPermission(PermissionKind.IsAdministrator);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private Guid? GetCurrentUserId()
        {
            // 1. The normal path: whatever scheme was used, Jellyfin has already resolved it.
            var claimUserId = User.GetUserId();
            if (claimUserId != Guid.Empty)
            {
                return claimUserId;
            }

            // 2. Fall back to a raw token, accepting every form a client might send it in.
            var token = Request.Headers["X-Emby-Token"].FirstOrDefault();

            if (string.IsNullOrEmpty(token))
            {
                var authHeader = Request.Headers["X-Emby-Authorization"].FirstOrDefault()
                              ?? Request.Headers["Authorization"].FirstOrDefault();

                if (!string.IsNullOrEmpty(authHeader))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(authHeader, @"Token=""([^""]+)""");
                    if (match.Success)
                    {
                        token = match.Groups[1].Value;
                    }
                    else if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        token = authHeader.Substring(7).Trim();
                    }
                }
            }

            // Some clients still pass it as a query parameter.
            if (string.IsNullOrEmpty(token))
            {
                token = Request.Query["api_key"].FirstOrDefault() ?? Request.Query["ApiKey"].FirstOrDefault();
            }

            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var now = DateTime.UtcNow;
            if (_tokenUserCache.TryGetValue(token, out var cached) && cached.Expires > now)
            {
                return cached.UserId == Guid.Empty ? null : cached.UserId;
            }

            try
            {
                // Blocking, but only ever on a cache miss for a client that bypassed the claim.
                var session = _sessionManager.GetSessionByAuthenticationToken(token, null, null)
                    .GetAwaiter().GetResult();

                var userId = session?.UserId ?? Guid.Empty;
                _tokenUserCache[token] = (userId, now.AddMinutes(1));

                if (_tokenUserCache.Count > 512)
                {
                    foreach (var entry in _tokenUserCache)
                    {
                        if (entry.Value.Expires <= now)
                        {
                            _tokenUserCache.TryRemove(entry.Key, out _);
                        }
                    }
                }

                return userId == Guid.Empty ? null : userId;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Social] Could not resolve token to a user");
                return null;
            }
        }

        private static string SanitizeInput(string input, int maxLength)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            // Remove HTML tags
            var sanitized = System.Text.RegularExpressions.Regex.Replace(input, "<.*?>", string.Empty);

            // Trim and limit length
            sanitized = sanitized.Trim();
            if (sanitized.Length > maxLength)
            {
                sanitized = sanitized.Substring(0, maxLength);
            }

            return sanitized;
        }

        private static bool IsValidPrivacySetting(string? value)
        {
            return value == "Public" || value == "Friends" || value == "Private";
        }

        private static bool IsValidVisibilitySetting(string? value)
        {
            return value == "Everyone" || value == "Friends" || value == "Nobody";
        }

        private static bool IsValidAllowSetting(string? value)
        {
            return value == "Everyone" || value == "Nobody";
        }

        #endregion

        #region Privacy Settings

        /// <summary>
        /// Gets the current user's privacy settings.
        /// </summary>
        /// <returns>Privacy settings.</returns>
        [HttpGet("Settings")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetSettings()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var profile = _socialRepository.GetProfile(userId.Value);
            var settings = profile?.Privacy ?? new UserPrivacySettings();

            return Ok(new
            {
                profileVisibility = settings.ProfileVisibility,
                showOnlineStatus = settings.ShowOnlineStatus,
                showWatchedHistory = settings.ShowWatchedHistory,
                showFriendsList = settings.ShowFriendsList,
                showCurrentlyWatching = settings.ShowCurrentlyWatching,
                allowFriendRequests = settings.AllowFriendRequests,
                allowMessages = settings.AllowMessages
            });
        }

        /// <summary>
        /// Updates the current user's privacy settings.
        /// </summary>
        /// <param name="request">The settings to update.</param>
        /// <returns>Updated settings.</returns>
        [HttpPost("Settings")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> UpdateSettings([FromBody] PrivacySettingsRequest request)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var profile = _socialRepository.GetProfile(userId.Value);
            if (profile == null)
            {
                // Create profile if it doesn't exist
                var user = _userManager.GetUserById(userId.Value);
                profile = new UserProfile
                {
                    UserId = userId.Value,
                    Username = user?.Username ?? "Unknown"
                };
            }

            // Update individual settings if provided and valid
            if (request.ProfileVisibility != null && IsValidPrivacySetting(request.ProfileVisibility))
            {
                profile.Privacy.ProfileVisibility = request.ProfileVisibility;
            }
            if (request.ShowOnlineStatus != null && IsValidVisibilitySetting(request.ShowOnlineStatus))
            {
                profile.Privacy.ShowOnlineStatus = request.ShowOnlineStatus;
            }
            if (request.ShowWatchedHistory != null && IsValidVisibilitySetting(request.ShowWatchedHistory))
            {
                profile.Privacy.ShowWatchedHistory = request.ShowWatchedHistory;
            }
            if (request.ShowFriendsList != null && IsValidVisibilitySetting(request.ShowFriendsList))
            {
                profile.Privacy.ShowFriendsList = request.ShowFriendsList;
            }
            if (request.ShowCurrentlyWatching != null && IsValidVisibilitySetting(request.ShowCurrentlyWatching))
            {
                profile.Privacy.ShowCurrentlyWatching = request.ShowCurrentlyWatching;
            }
            if (request.AllowFriendRequests != null && IsValidAllowSetting(request.AllowFriendRequests))
            {
                profile.Privacy.AllowFriendRequests = request.AllowFriendRequests;
            }
            if (request.AllowMessages != null && IsValidVisibilitySetting(request.AllowMessages))
            {
                profile.Privacy.AllowMessages = request.AllowMessages;
            }

            // Simple toggles from the profile settings dialog, mapped onto the granular model so
            // both UIs stay in sync (issue #72).
            if (request.ShowRatings.HasValue)
            {
                profile.Privacy.RatingsVisibleRegular = request.ShowRatings.Value;
                profile.Privacy.RatingsVisibleFriends = request.ShowRatings.Value;
                profile.Privacy.ReviewsVisibleRegular = request.ShowRatings.Value;
                profile.Privacy.ReviewsVisibleFriends = request.ShowRatings.Value;
            }

            if (request.ShowActivity.HasValue)
            {
                profile.Privacy.WatchHistoryVisibleRegular = request.ShowActivity.Value;
                profile.Privacy.WatchHistoryVisibleFriends = request.ShowActivity.Value;
                profile.Privacy.ShowWatchedHistory = request.ShowActivity.Value ? "Everyone" : "Nobody";
            }

            if (request.AllowFollows.HasValue)
            {
                profile.Privacy.AllowFriendRequests = request.AllowFollows.Value ? "Everyone" : "Nobody";
            }

            profile.UpdatedAt = DateTime.UtcNow;
            await _socialRepository.SaveProfileAsync(profile).ConfigureAwait(false);

            _logger.LogInformation("[Social] User {UserId} updated privacy settings", userId);

            return Ok(new
            {
                success = true,
                message = "Settings updated",
                settings = new
                {
                    profileVisibility = profile.Privacy.ProfileVisibility,
                    showOnlineStatus = profile.Privacy.ShowOnlineStatus,
                    showWatchedHistory = profile.Privacy.ShowWatchedHistory,
                    showFriendsList = profile.Privacy.ShowFriendsList,
                    showCurrentlyWatching = profile.Privacy.ShowCurrentlyWatching,
                    allowFriendRequests = profile.Privacy.AllowFriendRequests,
                    allowMessages = profile.Privacy.AllowMessages
                }
            });
        }

        /// <summary>
        /// Applies a privacy preset.
        /// </summary>
        /// <param name="preset">The preset name: Public, FriendsOnly, or Private.</param>
        /// <returns>Updated settings.</returns>
        [HttpPost("Settings/Preset/{preset}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> ApplyPreset(string preset)
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var profile = _socialRepository.GetProfile(userId.Value);
            if (profile == null)
            {
                var user = _userManager.GetUserById(userId.Value);
                profile = new UserProfile
                {
                    UserId = userId.Value,
                    Username = user?.Username ?? "Unknown"
                };
            }

            // Ensure Privacy is initialized
            if (profile.Privacy == null)
            {
                profile.Privacy = new UserPrivacySettings();
            }

            switch (preset.ToLowerInvariant())
            {
                case "public":
                    profile.Privacy.ProfileVisibility = "Public";
                    profile.Privacy.ShowOnlineStatus = "Everyone";
                    profile.Privacy.ShowWatchedHistory = "Everyone";
                    profile.Privacy.ShowFriendsList = "Everyone";
                    profile.Privacy.ShowCurrentlyWatching = "Everyone";
                    profile.Privacy.AllowFriendRequests = "Everyone";
                    profile.Privacy.AllowMessages = "Everyone";
                    break;

                case "friendsonly":
                case "friends":
                    profile.Privacy.ProfileVisibility = "Friends";
                    profile.Privacy.ShowOnlineStatus = "Friends";
                    profile.Privacy.ShowWatchedHistory = "Friends";
                    profile.Privacy.ShowFriendsList = "Friends";
                    profile.Privacy.ShowCurrentlyWatching = "Friends";
                    profile.Privacy.AllowFriendRequests = "Everyone";
                    profile.Privacy.AllowMessages = "Friends";
                    break;

                case "private":
                    profile.Privacy.ProfileVisibility = "Private";
                    profile.Privacy.ShowOnlineStatus = "Nobody";
                    profile.Privacy.ShowWatchedHistory = "Nobody";
                    profile.Privacy.ShowFriendsList = "Nobody";
                    profile.Privacy.ShowCurrentlyWatching = "Nobody";
                    profile.Privacy.AllowFriendRequests = "Nobody";
                    profile.Privacy.AllowMessages = "Nobody";
                    break;

                default:
                    return BadRequest(new { message = "Invalid preset. Use: Public, FriendsOnly, or Private" });
            }

            profile.UpdatedAt = DateTime.UtcNow;
            await _socialRepository.SaveProfileAsync(profile).ConfigureAwait(false);

            _logger.LogInformation("[Social] User {UserId} applied privacy preset: {Preset}", userId, preset);

            return Ok(new
            {
                success = true,
                message = $"Applied '{preset}' preset",
                settings = new
                {
                    profileVisibility = profile.Privacy.ProfileVisibility,
                    showOnlineStatus = profile.Privacy.ShowOnlineStatus,
                    showWatchedHistory = profile.Privacy.ShowWatchedHistory,
                    showFriendsList = profile.Privacy.ShowFriendsList,
                    showCurrentlyWatching = profile.Privacy.ShowCurrentlyWatching,
                    allowFriendRequests = profile.Privacy.AllowFriendRequests,
                    allowMessages = profile.Privacy.AllowMessages
                }
            });
        }

        #endregion

        #region Block System

        /// <summary>
        /// Blocks a user.
        /// </summary>
        /// <param name="userId">The user to block.</param>
        /// <returns>Result of the operation.</returns>
        [HttpPost("Block/{userId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> BlockUser(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            if (userId == currentUserId.Value)
            {
                return BadRequest(new { message = "Cannot block yourself" });
            }

            // Check if target user exists
            var targetUser = _userManager.GetUserById(userId);
            if (targetUser == null)
            {
                return BadRequest(new { message = "User not found" });
            }

            var block = await _socialRepository.BlockUserAsync(currentUserId.Value, userId).ConfigureAwait(false);

            _logger.LogInformation("[Social] User {UserId} blocked {BlockedUserId}", currentUserId, userId);

            return Ok(new
            {
                success = true,
                message = "User blocked",
                blockedUser = new
                {
                    userId = userId,
                    username = targetUser.Username,
                    blockedAt = block.CreatedAt
                }
            });
        }

        /// <summary>
        /// Unblocks a user.
        /// </summary>
        /// <param name="userId">The user to unblock.</param>
        /// <returns>Result of the operation.</returns>
        [HttpDelete("Block/{userId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> UnblockUser(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var unblocked = await _socialRepository.UnblockUserAsync(currentUserId.Value, userId).ConfigureAwait(false);

            if (!unblocked)
            {
                return NotFound(new { message = "User was not blocked" });
            }

            _logger.LogInformation("[Social] User {UserId} unblocked {BlockedUserId}", currentUserId, userId);

            return Ok(new
            {
                success = true,
                message = "User unblocked"
            });
        }

        /// <summary>
        /// Gets the list of blocked users.
        /// </summary>
        /// <returns>List of blocked users.</returns>
        [HttpGet("Blocked")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetBlockedUsers()
        {
            var userId = GetCurrentUserId();
            if (userId == null)
            {
                return Unauthorized();
            }

            var blockedUsers = _socialRepository.GetBlockedUsers(userId.Value);

            var result = blockedUsers.Select(b =>
            {
                var user = _userManager.GetUserById(b.BlockedUserId);
                return new
                {
                    userId = b.BlockedUserId,
                    username = user?.Username ?? "Unknown",
                    blockedAt = b.CreatedAt
                };
            }).ToList();

            return Ok(new { blockedUsers = result, count = result.Count });
        }

        /// <summary>
        /// Checks if a user is blocked.
        /// </summary>
        /// <param name="userId">The user to check.</param>
        /// <returns>Block status.</returns>
        [HttpGet("Block/{userId}/Status")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetBlockStatus(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var iBlocked = _socialRepository.HasBlocked(currentUserId.Value, userId);
            var theyBlocked = _socialRepository.HasBlocked(userId, currentUserId.Value);

            return Ok(new
            {
                iBlockedThem = iBlocked,
                theyBlockedMe = theyBlocked,
                isBlockedEitherWay = iBlocked || theyBlocked
            });
        }

        #endregion

        #region Following System

        /// <summary>
        /// Follow a user.
        /// </summary>
        /// <param name="userId">The user to follow.</param>
        /// <returns>The follow relationship.</returns>
        [HttpPost("Follow/{userId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> FollowUser(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            if (currentUserId.Value == userId)
            {
                return BadRequest(new { error = "Cannot follow yourself" });
            }

            // Check if blocked
            if (_socialRepository.IsBlockedEitherWay(currentUserId.Value, userId))
            {
                return BadRequest(new { error = "Cannot follow blocked user" });
            }

            var follow = await _socialRepository.FollowUserAsync(currentUserId.Value, userId).ConfigureAwait(false);

            // Create notification for the followed user
            var currentUser = _userManager.GetUserById(currentUserId.Value);
            if (currentUser != null)
            {
                var notification = new SocialNotification
                {
                    UserId = userId,
                    Type = "NewFollower",
                    Title = "New Follower",
                    Message = $"{currentUser.Username} started following you"
                };
                notification.Data["fromUserId"] = currentUserId.Value.ToString();
                notification.Data["fromUsername"] = currentUser.Username;
                await _socialRepository.CreateNotificationAsync(notification).ConfigureAwait(false);
            }

            return Ok(new
            {
                success = true,
                isFollowing = true,
                isMutual = _socialRepository.AreMutualFollowers(currentUserId.Value, userId)
            });
        }

        /// <summary>
        /// Unfollow a user.
        /// </summary>
        /// <param name="userId">The user to unfollow.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("Follow/{userId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> UnfollowUser(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            await _socialRepository.UnfollowUserAsync(currentUserId.Value, userId).ConfigureAwait(false);

            return Ok(new { success = true, isFollowing = false });
        }

        /// <summary>
        /// Get followers of a user.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>List of followers.</returns>
        [HttpGet("Profile/{userId}/Followers")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFollowers(Guid userId, [FromQuery] int limit = 100, [FromQuery] int offset = 0)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            limit = Math.Clamp(limit, 1, 500);
            offset = Math.Max(0, offset);

            var all = _socialRepository.GetFollowers(userId);
            var total = all.Count;
            var followers = all.OrderByDescending(f => f.CreatedAt).Skip(offset).Take(limit);
            var result = followers.Select(f =>
            {
                var user = _userManager.GetUserById(f.FollowerId);
                var profile = _socialRepository.GetProfile(f.FollowerId);
                return new
                {
                    userId = f.FollowerId,
                    username = user?.Username ?? "Unknown",
                    avatarUrl = profile?.AvatarUrl,
                    followedAt = f.CreatedAt
                };
            }).ToList();

            // 'count' stays for existing clients; 'total' is the unpaginated size.
            return Ok(new { followers = result, count = result.Count, total, offset, limit });
        }

        /// <summary>
        /// Get users that a user is following.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>List of following.</returns>
        [HttpGet("Profile/{userId}/Following")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFollowing(Guid userId, [FromQuery] int limit = 100, [FromQuery] int offset = 0)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            limit = Math.Clamp(limit, 1, 500);
            offset = Math.Max(0, offset);

            var all = _socialRepository.GetFollowing(userId);
            var total = all.Count;
            var following = all.OrderByDescending(f => f.CreatedAt).Skip(offset).Take(limit);
            var result = following.Select(f =>
            {
                var user = _userManager.GetUserById(f.FollowingId);
                var profile = _socialRepository.GetProfile(f.FollowingId);
                return new
                {
                    userId = f.FollowingId,
                    username = user?.Username ?? "Unknown",
                    avatarUrl = profile?.AvatarUrl,
                    followedAt = f.CreatedAt
                };
            }).ToList();

            return Ok(new { following = result, count = result.Count, total, offset, limit });
        }

        /// <summary>
        /// Get follow status for a user.
        /// </summary>
        /// <param name="userId">The user to check.</param>
        /// <returns>Follow status.</returns>
        [HttpGet("Follow/{userId}/Status")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFollowStatus(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            // Get follower and following counts for the target user
            var followers = _socialRepository.GetFollowers(userId);
            var following = _socialRepository.GetFollowing(userId);

            return Ok(new
            {
                isFollowing = _socialRepository.IsFollowing(currentUserId.Value, userId),
                isFollowedBy = _socialRepository.IsFollowing(userId, currentUserId.Value),
                isMutual = _socialRepository.AreMutualFollowers(currentUserId.Value, userId),
                followersCount = followers.Count,
                followingCount = following.Count
            });
        }

        #endregion

        #region Profile Likes

        /// <summary>
        /// Like a user's profile.
        /// </summary>
        /// <param name="userId">The profile to like.</param>
        /// <returns>Like status.</returns>
        [HttpPost("Profile/{userId}/Like")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> LikeProfile(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            if (currentUserId.Value == userId)
            {
                return BadRequest(new { error = "Cannot like your own profile" });
            }

            await _socialRepository.LikeProfileAsync(userId, currentUserId.Value).ConfigureAwait(false);

            // Create notification
            var currentUser = _userManager.GetUserById(currentUserId.Value);
            if (currentUser != null)
            {
                var notification = new SocialNotification
                {
                    UserId = userId,
                    Type = "ProfileLike",
                    Title = "Profile Liked",
                    Message = $"{currentUser.Username} liked your profile"
                };
                notification.Data["fromUserId"] = currentUserId.Value.ToString();
                notification.Data["fromUsername"] = currentUser.Username;
                await _socialRepository.CreateNotificationAsync(notification).ConfigureAwait(false);
            }

            return Ok(new
            {
                success = true,
                liked = true,
                likeCount = _socialRepository.GetProfileLikeCount(userId)
            });
        }

        /// <summary>
        /// Unlike a user's profile.
        /// </summary>
        /// <param name="userId">The profile to unlike.</param>
        /// <returns>Like status.</returns>
        [HttpDelete("Profile/{userId}/Like")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> UnlikeProfile(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            await _socialRepository.UnlikeProfileAsync(userId, currentUserId.Value).ConfigureAwait(false);

            return Ok(new
            {
                success = true,
                liked = false,
                likeCount = _socialRepository.GetProfileLikeCount(userId)
            });
        }

        /// <summary>
        /// Get profile likes.
        /// </summary>
        /// <param name="userId">The profile user ID.</param>
        /// <returns>Like count and likers.</returns>
        [HttpGet("Profile/{userId}/Likes")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetProfileLikes(Guid userId)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var currentUserId = GetCurrentUserId();
            var likers = _socialRepository.GetProfileLikers(userId);
            var profile = _socialRepository.GetProfile(userId);

            // Check privacy settings for showing likers
            var showLikers = profile?.Privacy?.ProfileLikersVisibleRegular == true ||
                             (profile?.Privacy?.ProfileLikersVisibleFriends == true &&
                              _socialRepository.AreFriends(currentUserId ?? Guid.Empty, userId));

            var likersResult = showLikers ? likers.Select(l =>
            {
                var user = _userManager.GetUserById(l.LikerUserId);
                var likerProfile = _socialRepository.GetProfile(l.LikerUserId);
                return new
                {
                    userId = l.LikerUserId,
                    username = user?.Username ?? "Unknown",
                    avatarUrl = likerProfile?.AvatarUrl,
                    likedAt = l.CreatedAt
                };
            }).ToList() : null;

            return Ok(new
            {
                likeCount = likers.Count,
                hasLiked = currentUserId.HasValue && _socialRepository.HasLikedProfile(userId, currentUserId.Value),
                likers = likersResult
            });
        }

        #endregion

        #region Media Lists

        /// <summary>
        /// Create a new media list.
        /// </summary>
        /// <param name="request">List creation request.</param>
        /// <returns>The created list.</returns>
        [HttpPost("Lists")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<UserMediaList>> CreateList([FromBody] CreateListRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            try
            {
                var list = new UserMediaList
                {
                    UserId = currentUserId.Value,
                    Title = request.Title,
                    Description = request.Description ?? string.Empty,
                    ListType = request.ListType ?? "Mixed",
                    MaxItems = Math.Min(request.MaxItems ?? 10, 50),
                    VisibleToRegularUsers = request.VisibleToRegularUsers ?? true,
                    VisibleToFriends = request.VisibleToFriends ?? true,
                    IsFavorites = request.IsFavorites ?? false,
                    IsWatchlist = request.IsWatchlist ?? false
                };

                var created = await _socialRepository.CreateListAsync(list).ConfigureAwait(false);
                return Ok(created);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        /// <summary>
        /// Get user's own lists.
        /// </summary>
        /// <returns>List of user's media lists.</returns>
        [HttpGet("MyLists")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetMyLists()
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var lists = _socialRepository.GetUserLists(currentUserId.Value);
            var result = lists.Select(l => new
            {
                id = l.Id,
                title = l.Title,
                description = l.Description,
                listType = l.ListType,
                maxItems = l.MaxItems,
                itemCount = _socialRepository.GetListItems(l.Id).Count,
                visibleToRegularUsers = l.VisibleToRegularUsers,
                visibleToFriends = l.VisibleToFriends,
                isFavorites = l.IsFavorites,
                isWatchlist = l.IsWatchlist,
                clonedFrom = l.ClonedFromUsername,
                createdAt = l.CreatedAt,
                updatedAt = l.UpdatedAt
            }).ToList();

            return Ok(new { lists = result, count = result.Count });
        }

        /// <summary>
        /// Get a user's visible lists.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>List of visible media lists.</returns>
        [HttpGet("Profile/{userId}/Lists")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetUserLists(Guid userId)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var currentUserId = GetCurrentUserId();
            var isFriend = currentUserId.HasValue && _socialRepository.AreFriends(currentUserId.Value, userId);
            var isOwner = currentUserId.HasValue && currentUserId.Value == userId;

            var lists = isOwner
                ? _socialRepository.GetUserLists(userId)
                : _socialRepository.GetVisibleLists(userId, currentUserId ?? Guid.Empty, isFriend);

            var result = lists.Select(l => new
            {
                id = l.Id,
                title = l.Title,
                description = l.Description,
                listType = l.ListType,
                itemCount = _socialRepository.GetListItems(l.Id).Count,
                clonedFrom = l.ClonedFromUsername,
                createdAt = l.CreatedAt
            }).ToList();

            return Ok(new { lists = result, count = result.Count });
        }

        /// <summary>
        /// Get a single list with items.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <returns>The list with items.</returns>
        [HttpGet("Lists/{listId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<object> GetList(Guid listId)
        {
            var list = _socialRepository.GetList(listId);
            if (list == null)
            {
                return NotFound(new { error = "List not found" });
            }

            var currentUserId = GetCurrentUserId();
            var isFriend = currentUserId.HasValue && _socialRepository.AreFriends(currentUserId.Value, list.UserId);
            var isOwner = currentUserId.HasValue && currentUserId.Value == list.UserId;

            // Check visibility
            if (!isOwner && !((isFriend && list.VisibleToFriends) || (!isFriend && list.VisibleToRegularUsers)))
            {
                return NotFound(new { error = "List not found" });
            }

            var items = _socialRepository.GetListItems(listId);
            var ownerProfile = _socialRepository.GetProfile(list.UserId);
            var owner = _userManager.GetUserById(list.UserId);

            return Ok(new
            {
                id = list.Id,
                title = list.Title,
                description = list.Description,
                listType = list.ListType,
                maxItems = list.MaxItems,
                visibleToRegularUsers = list.VisibleToRegularUsers,
                visibleToFriends = list.VisibleToFriends,
                isFavorites = list.IsFavorites,
                isWatchlist = list.IsWatchlist,
                clonedFromUserId = list.ClonedFromUserId,
                clonedFromUsername = list.ClonedFromUsername,
                owner = new
                {
                    userId = list.UserId,
                    username = owner?.Username ?? "Unknown",
                    avatarUrl = ownerProfile?.AvatarUrl
                },
                items = items.Select(i => new
                {
                    id = i.Id,
                    itemId = i.ItemId,
                    imdbId = i.ImdbId,
                    title = i.CachedTitle,
                    imageUrl = i.CachedImageUrl,
                    overview = i.CachedOverview,
                    year = i.CachedYear,
                    mediaType = i.CachedMediaType,
                    note = i.Note,
                    position = i.Position,
                    addedAt = i.AddedAt
                }).ToList(),
                isOwner = isOwner,
                createdAt = list.CreatedAt,
                updatedAt = list.UpdatedAt
            });
        }

        /// <summary>
        /// Update a list.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <param name="request">Update request.</param>
        /// <returns>Updated list.</returns>
        [HttpPut("Lists/{listId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<UserMediaList>> UpdateList(Guid listId, [FromBody] UpdateListRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null)
            {
                return NotFound(new { error = "List not found" });
            }

            if (list.UserId != currentUserId.Value)
            {
                return Forbid();
            }

            if (request.Title != null) list.Title = request.Title;
            if (request.Description != null) list.Description = request.Description;
            if (request.ListType != null) list.ListType = request.ListType;
            if (request.MaxItems.HasValue) list.MaxItems = Math.Min(request.MaxItems.Value, 50);
            if (request.VisibleToRegularUsers.HasValue) list.VisibleToRegularUsers = request.VisibleToRegularUsers.Value;
            if (request.VisibleToFriends.HasValue) list.VisibleToFriends = request.VisibleToFriends.Value;

            var updated = await _socialRepository.UpdateListAsync(list).ConfigureAwait(false);
            return Ok(updated);
        }

        /// <summary>
        /// Delete a list.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("Lists/{listId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<object>> DeleteList(Guid listId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null)
            {
                return NotFound(new { error = "List not found" });
            }

            if (list.UserId != currentUserId.Value)
            {
                return Forbid();
            }

            await _socialRepository.DeleteListAsync(listId).ConfigureAwait(false);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Clone a list.
        /// </summary>
        /// <param name="listId">The list ID to clone.</param>
        /// <returns>The cloned list.</returns>
        [HttpPost("Lists/{listId}/Clone")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<UserMediaList>> CloneList(Guid listId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            // Cloning hands the caller a copy of the contents, so it needs the SAME visibility
            // check as reading the list. Without it a private list could be read by cloning it
            // and then opening the copy, which the caller owns.
            var source = _socialRepository.GetList(listId);
            if (source == null)
            {
                return NotFound(new { error = "List not found" });
            }

            if (source.UserId != currentUserId.Value)
            {
                var isFriend = _socialRepository.AreFriends(currentUserId.Value, source.UserId);
                if (!((isFriend && source.VisibleToFriends) || (!isFriend && source.VisibleToRegularUsers)))
                {
                    return NotFound(new { error = "List not found" });
                }
            }

            var currentUser = _userManager.GetUserById(currentUserId.Value);
            try
            {
                var cloned = await _socialRepository.CloneListAsync(listId, currentUserId.Value, currentUser?.Username ?? "Unknown").ConfigureAwait(false);
                return Ok(cloned);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        /// <summary>
        /// Add item to list.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <param name="request">Add item request.</param>
        /// <returns>The added item.</returns>
        [HttpPost("Lists/{listId}/Items")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<UserMediaListItem>> AddListItem(Guid listId, [FromBody] AddListItemRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null || list.UserId != currentUserId.Value)
            {
                return NotFound(new { error = "List not found" });
            }

            try
            {
                var item = new UserMediaListItem
                {
                    ListId = listId,
                    ItemId = request.ItemId,
                    ImdbId = request.ImdbId,
                    CachedTitle = request.Title ?? string.Empty,
                    CachedImageUrl = request.ImageUrl,
                    CachedOverview = request.Overview,
                    CachedYear = request.Year,
                    CachedMediaType = request.MediaType,
                    CachedGenres = request.Genres,
                    CachedAt = DateTime.UtcNow,
                    Note = request.Note
                };

                // If itemId provided, get metadata from Jellyfin
                if (request.ItemId.HasValue)
                {
                    var jellyfinItem = _libraryManager.GetItemById(request.ItemId.Value);
                    if (jellyfinItem != null)
                    {
                        item.CachedTitle = jellyfinItem.Name;
                        item.CachedYear = jellyfinItem.ProductionYear;
                        item.CachedOverview = jellyfinItem.Overview;
                        item.CachedMediaType = jellyfinItem.GetType().Name;
                        item.CachedImageUrl = jellyfinItem.PrimaryImagePath;
                    }
                }

                var added = await _socialRepository.AddListItemAsync(item).ConfigureAwait(false);
                return Ok(added);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        /// <summary>
        /// Update list item.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <param name="itemId">The item ID.</param>
        /// <param name="request">Update request.</param>
        /// <returns>Updated item.</returns>
        [HttpPut("Lists/{listId}/Items/{itemId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<UserMediaListItem>> UpdateListItem(Guid listId, Guid itemId, [FromBody] UpdateListItemRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null || list.UserId != currentUserId.Value)
            {
                return NotFound(new { error = "List not found" });
            }

            var items = _socialRepository.GetListItems(listId);
            var item = items.FirstOrDefault(i => i.Id == itemId);
            if (item == null)
            {
                return NotFound(new { error = "Item not found" });
            }

            if (request.Note != null) item.Note = request.Note;
            if (request.Position.HasValue) item.Position = request.Position.Value;

            var updated = await _socialRepository.UpdateListItemAsync(item).ConfigureAwait(false);
            return Ok(updated);
        }

        /// <summary>
        /// Remove item from list.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <param name="itemId">The item ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("Lists/{listId}/Items/{itemId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> RemoveListItem(Guid listId, Guid itemId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null || list.UserId != currentUserId.Value)
            {
                return NotFound(new { error = "List not found" });
            }

            // The item must be in this list: the owner check above is on the list in the URL,
            // so without this an item id from someone else's list could be removed through your own.
            if (!_socialRepository.GetListItems(listId).Any(i => i.Id == itemId))
            {
                return NotFound(new { error = "Item not found" });
            }

            await _socialRepository.RemoveListItemAsync(itemId).ConfigureAwait(false);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Reorder list items.
        /// </summary>
        /// <param name="listId">The list ID.</param>
        /// <param name="request">Reorder request.</param>
        /// <returns>Success status.</returns>
        [HttpPut("Lists/{listId}/Reorder")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> ReorderListItems(Guid listId, [FromBody] ReorderItemsRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var list = _socialRepository.GetList(listId);
            if (list == null || list.UserId != currentUserId.Value)
            {
                return NotFound(new { error = "List not found" });
            }

            await _socialRepository.ReorderListItemsAsync(listId, request.ItemIds).ConfigureAwait(false);
            return Ok(new { success = true });
        }

        #endregion

        #region Profile Styles

        /// <summary>
        /// Get profile style settings.
        /// </summary>
        /// <returns>Style settings.</returns>
        [HttpGet("MyProfile/Style")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<UserProfileStyle> GetMyProfileStyle()
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var style = _socialRepository.GetOrCreateProfileStyle(currentUserId.Value);
            return Ok(style);
        }

        /// <summary>
        /// Get a user's profile style.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>Style settings.</returns>
        [HttpGet("Profile/{userId}/Style")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<UserProfileStyle> GetProfileStyle(Guid userId)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var style = _socialRepository.GetProfileStyle(userId);
            if (style == null)
            {
                // Return default style
                return Ok(new UserProfileStyle { UserId = userId });
            }
            return Ok(style);
        }

        /// <summary>
        /// Update profile style settings.
        /// </summary>
        /// <param name="style">Style settings.</param>
        /// <returns>Updated style.</returns>
        [HttpPut("MyProfile/Style")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<UserProfileStyle>> UpdateMyProfileStyle([FromBody] UserProfileStyle style)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            if (style == null)
            {
                return BadRequest(new { error = "Style is required" });
            }

            SanitizeProfileStyle(style);
            style.UserId = currentUserId.Value;
            var updated = await _socialRepository.SaveProfileStyleAsync(style).ConfigureAwait(false);
            return Ok(updated);
        }

        /// <summary>
        /// Applies a profile's visibility setting, or null when the viewer may see it.
        ///
        /// This check used to live inline in GetProfile only. The endpoints added later to make a
        /// profile page cheaper to build - Full, Ratings, Reviews, Activity, RatingDistribution,
        /// Stats/Full - returned the same information without it, so a private profile could be
        /// read by asking a different endpoint. Shared here so every one of them uses it.
        /// </summary>
        /// <param name="profile">The profile being requested.</param>
        /// <param name="userId">The profile's owner.</param>
        /// <param name="currentUserId">The viewer.</param>
        /// <returns>A result to return, or null if viewing is allowed.</returns>
        private ActionResult? CheckProfileVisibility(UserProfile? profile, Guid userId, Guid currentUserId)
        {
            if (profile == null || profile.UserId == currentUserId)
            {
                return null;
            }

            var visibility = profile.Privacy?.ProfileVisibility;
            if (visibility == "Private")
            {
                return NotFound(new { error = "Profile is private" });
            }

            if (visibility == "Friends" && !_socialRepository.AreFriends(currentUserId, userId))
            {
                return NotFound(new { error = "Profile is friends-only" });
            }

            return null;
        }

        /// <summary>
        /// CheckProfileVisibility for the endpoints that only have a user id to go on.
        /// </summary>
        /// <remarks>
        /// Followers, lists, stats, style and featured reviews all answered for a hidden profile,
        /// so hiding it stopped nothing but the header - anyone who kept the id could still pull
        /// the rest.
        /// </remarks>
        /// <param name="userId">The profile's owner.</param>
        /// <returns>A result to return, or null if viewing is allowed.</returns>
        private ActionResult? GuardProfile(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            return CheckProfileVisibility(_socialRepository.GetProfile(userId), userId, currentUserId.Value);
        }

        /// <summary>
        /// Whether someone has hidden their profile, so lists of other people leave them out.
        /// </summary>
        private bool IsProfileHidden(Guid userId)
        {
            return _socialRepository.GetProfile(userId)?.Privacy?.ProfileVisibility == "Private";
        }

        /// <summary>
        /// Keeps only values a favourite entry is allowed to hold.
        ///
        /// ItemId must be a Jellyfin id or empty; TmdbId digits only. Both are drawn into markup
        /// by every viewer of the profile, so they are constrained here at the point of storage
        /// rather than relying on each render site to escape correctly.
        /// </summary>
        /// <param name="item">The submitted entry.</param>
        /// <returns>The entry with unusable identifiers cleared.</returns>
        private static FavoriteItem SanitizeFavoriteItem(FavoriteItem item)
        {
            if (item == null)
            {
                return new FavoriteItem();
            }

            if (!string.IsNullOrEmpty(item.ItemId) && !Guid.TryParse(item.ItemId, out _))
            {
                item.ItemId = string.Empty;
            }

            if (!string.IsNullOrEmpty(item.TmdbId) && !item.TmdbId.All(char.IsDigit))
            {
                item.TmdbId = string.Empty;
            }

            return item;
        }

        /// <summary>
        /// Update profile favorite rows.
        /// </summary>
        /// <remarks>
        /// The route attributes must sit directly on this method. From 2.0.369.0 two helpers were
        /// inserted between them and this method, so [HttpPut] landed on the private
        /// CheckProfileVisibility instead and every save answered 404 (issue #105).
        /// </remarks>
        /// <param name="request">Favorites request.</param>
        /// <returns>Success status.</returns>
        [HttpPut("MyProfile/Favorites")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult> UpdateMyProfileFavorites([FromBody] FavoritesRequest request)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var user = _userManager.GetUserById(currentUserId.Value);
            if (user == null)
            {
                return Unauthorized();
            }

            var profile = await _socialRepository.GetOrCreateProfileAsync(currentUserId.Value, user.Username).ConfigureAwait(false);

            // Update favorite rows (max 5 rows, each with max 30 items)
            if (request.FavoriteRows != null)
            {
                profile.FavoriteRows = request.FavoriteRows
                    .Take(5)
                    .Select(row => new FavoriteRow
                    {
                        Title = row.Title ?? string.Empty,
                        // ItemId is a free-form string on the model, and the web UI puts it inside
                        // a CSS url() and an attribute when drawing the row - which every viewer
                        // of the profile renders, not just its owner. Anything that is not a real
                        // Jellyfin id is blanked here so a crafted value cannot be stored at all.
                        // Empty is legitimate: a catalog title is identified by its TMDB id.
                        Items = (row.Items ?? new List<FavoriteItem>())
                            .Take(30)
                            .Select(SanitizeFavoriteItem)
                            .ToList()
                    })
                    .ToList();
            }

            // Legacy support
            if (request.Favorites != null)
            {
                profile.Favorites = request.Favorites.Take(4).ToList();
            }

            profile.UpdatedAt = DateTime.UtcNow;

            _logger.LogInformation(
                "[Social] UpdateFavorites user={User} rowsReceived={Rows} itemsReceived={Items} rowsSaved={Saved}",
                currentUserId,
                request?.FavoriteRows?.Count ?? 0,
                request?.FavoriteRows?.Sum(r => r.Items?.Count ?? 0) ?? 0,
                profile.FavoriteRows?.Count ?? 0);

            await _socialRepository.SaveProfileAsync(profile).ConfigureAwait(false);

            return Ok(new { success = true });
        }

        #endregion

        #region Enhanced Stats

        /// <summary>
        /// Get full profile stats for header display.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>Full stats object.</returns>
        [HttpGet("Profile/{userId}/Stats/Full")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFullProfileStats(Guid userId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            var profile = _socialRepository.GetProfile(userId);
            var user = _userManager.GetUserById(userId);

            if (user == null)
            {
                return NotFound(new { error = "User not found" });
            }

            // Same visibility rule as GetProfile - see CheckProfileVisibility.
            var visibilityError = CheckProfileVisibility(profile, userId, currentUserId.Value);
            if (visibilityError != null)
            {
                return visibilityError;
            }

            // Get all ratings for the user
            var userRatings = _ratingsRepository.GetUserRatings(userId);
            var currentYear = DateTime.UtcNow.Year;
            var ratingsThisYear = userRatings.Where(r => r.CreatedAt.Year == currentYear).ToList();

            // Count movies and series
            var movieCount = 0;
            var seriesCount = 0;
            foreach (var rating in userRatings)
            {
                var item = _libraryManager.GetItemById(rating.ItemId);
                if (item != null)
                {
                    if (item.GetType().Name == "Movie") movieCount++;
                    else if (item.GetType().Name == "Series") seriesCount++;
                }
            }

            // Get review likes/dislikes
            var totalLikes = 0;
            var totalDislikes = 0;
            foreach (var rating in userRatings.Where(r => !string.IsNullOrEmpty(r.ReviewText)))
            {
                var (likes, dislikes) = _ratingsRepository.GetReviewLikeCounts(userId, rating.ItemId);
                totalLikes += likes;
                totalDislikes += dislikes;
            }

            return Ok(new
            {
                userId = userId,
                username = user.Username,
                bio = profile?.Bio ?? string.Empty,
                avatarUrl = profile?.AvatarUrl,
                films = movieCount,
                series = seriesCount,
                thisYear = ratingsThisYear.Count,
                lists = _socialRepository.GetListCount(userId),
                following = _socialRepository.GetFollowingCount(userId),
                followers = _socialRepository.GetFollowerCount(userId),
                profileLikes = _socialRepository.GetProfileLikeCount(userId),
                reviewLikesReceived = totalLikes,
                reviewDislikesReceived = totalDislikes,
                totalRatings = userRatings.Count,
                averageRating = userRatings.Any() ? Math.Round(userRatings.Average(r => r.Rating), 1) : 0,
                memberSince = profile?.CreatedAt ?? DateTime.UtcNow,
                isOnline = _socialRepository.GetOnlineStatus(userId)?.GetEffectiveStatus() == "Online",
                isFollowing = currentUserId.HasValue && _socialRepository.IsFollowing(currentUserId.Value, userId),
                isFollowedBy = currentUserId.HasValue && _socialRepository.IsFollowing(userId, currentUserId.Value),
                isFriend = currentUserId.HasValue && _socialRepository.AreFriends(currentUserId.Value, userId),
                hasLikedProfile = currentUserId.HasValue && _socialRepository.HasLikedProfile(userId, currentUserId.Value)
            });
        }

        /// <summary>
        /// Get stats for a specific year.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <param name="year">The year.</param>
        /// <returns>Yearly stats.</returns>
        [HttpGet("Profile/{userId}/Stats/Year/{year}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetYearlyStats(Guid userId, int year)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            var userRatings = _ratingsRepository.GetUserRatings(userId);
            var yearRatings = userRatings.Where(r => r.CreatedAt.Year == year).ToList();

            var movieCount = 0;
            var seriesCount = 0;
            var totalMinutes = 0L;

            foreach (var rating in yearRatings)
            {
                var item = _libraryManager.GetItemById(rating.ItemId);
                if (item != null)
                {
                    if (item.GetType().Name == "Movie")
                    {
                        movieCount++;
                        totalMinutes += item.RunTimeTicks.HasValue ? item.RunTimeTicks.Value / 600000000 : 0;
                    }
                    else if (item.GetType().Name == "Series")
                    {
                        seriesCount++;
                    }
                }
            }

            // Get rating distribution for the year
            var distribution = new int[10];
            foreach (var rating in yearRatings)
            {
                if (rating.Rating >= 1 && rating.Rating <= 10)
                {
                    // Whole-star bucket - see the note on the other distributions.
                    // Clamped: anything under 0.5 rounds to 0, which indexed -1 and threw.
                    distribution[Math.Clamp((int)Math.Round(rating.Rating, MidpointRounding.AwayFromZero), 1, 10) - 1]++;
                }
            }

            return Ok(new
            {
                year = year,
                films = movieCount,
                series = seriesCount,
                totalRatings = yearRatings.Count,
                averageRating = yearRatings.Any() ? Math.Round(yearRatings.Average(r => r.Rating), 1) : 0,
                hoursWatched = Math.Round(totalMinutes / 60.0, 1),
                reviewsWritten = yearRatings.Count(r => !string.IsNullOrEmpty(r.ReviewText)),
                distribution = distribution
            });
        }

        #endregion

        #region Featured Reviews

        /// <summary>
        /// Feature a review.
        /// </summary>
        /// <param name="itemId">The item ID.</param>
        /// <returns>Success status.</returns>
        [HttpPut("MyReviews/{itemId}/Feature")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<object>> FeatureReview(Guid itemId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            if (!Plugin.ReviewsEnabled)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Reviews are turned off on this server" });
            }

            // Check if user has a review for this item
            var rating = _ratingsRepository.GetUserRating(currentUserId.Value, itemId);
            if (rating == null || string.IsNullOrEmpty(rating.ReviewText))
            {
                return BadRequest(new { error = "You don't have a review for this item" });
            }

            try
            {
                await _socialRepository.FeatureReviewAsync(currentUserId.Value, itemId).ConfigureAwait(false);
                return Ok(new { success = true, featured = true });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        /// <summary>
        /// Unfeature a review.
        /// </summary>
        /// <param name="itemId">The item ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("MyReviews/{itemId}/Feature")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> UnfeatureReview(Guid itemId)
        {
            var currentUserId = GetCurrentUserId();
            if (currentUserId == null)
            {
                return Unauthorized();
            }

            await _socialRepository.UnfeatureReviewAsync(currentUserId.Value, itemId).ConfigureAwait(false);
            return Ok(new { success = true, featured = false });
        }

        /// <summary>
        /// Get featured reviews for a user.
        /// </summary>
        /// <param name="userId">The user ID.</param>
        /// <returns>Featured reviews.</returns>
        [HttpGet("Profile/{userId}/FeaturedReviews")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetFeaturedReviews(Guid userId)
        {
            var hiddenError = GuardProfile(userId);
            if (hiddenError != null)
            {
                return hiddenError;
            }

            if (!Plugin.ReviewsEnabled)
            {
                return Ok(new { featuredReviews = Array.Empty<object>() });
            }

            var featured = _socialRepository.GetFeaturedReviews(userId);
            var result = featured.Select(f =>
            {
                var rating = _ratingsRepository.GetUserRating(userId, f.ItemId);
                var item = _libraryManager.GetItemById(f.ItemId);
                var (likes, dislikes) = _ratingsRepository.GetReviewLikeCounts(userId, f.ItemId);

                return new
                {
                    itemId = f.ItemId,
                    title = item?.Name ?? "Unknown",
                    year = item?.ProductionYear,
                    imageUrl = item?.PrimaryImagePath,
                    rating = rating?.Rating,
                    reviewText = rating?.ReviewText,
                    reviewDate = rating?.CreatedAt,
                    likes = likes,
                    dislikes = dislikes,
                    position = f.Position
                };
            }).ToList();

            return Ok(new { featuredReviews = result });
        }

        #endregion

        #region IMDB Lookup

        /// <summary>
        /// Get cached IMDB item or lookup.
        /// </summary>
        /// <param name="imdbId">The IMDB ID.</param>
        /// <returns>Cached IMDB data.</returns>
        [HttpGet("IMDB/{imdbId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<ImdbCacheItem> GetImdbItem(string imdbId)
        {
            var cached = _socialRepository.GetImdbCache(imdbId);
            if (cached != null)
            {
                return Ok(cached);
            }

            // Return empty item indicating not found
            return NotFound(new { error = "IMDB item not found in cache", imdbId = imdbId });
        }

        /// <summary>
        /// Save IMDB cache item (for manual entry).
        /// </summary>
        /// <param name="item">The IMDB cache item.</param>
        /// <returns>Saved item.</returns>
        [HttpPost("IMDB")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<ImdbCacheItem>> SaveImdbItem([FromBody] ImdbCacheItem item)
        {
            // The cache is shared by every user, so only an admin may write into it.
            var userId = GetCurrentUserId();
            if (userId == null || !IsAdmin(userId.Value))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only administrators can change the IMDb cache" });
            }

            if (item == null || string.IsNullOrEmpty(item.ImdbId) || !System.Text.RegularExpressions.Regex.IsMatch(item.ImdbId, @"^tt\d{1,10}$"))
            {
                return BadRequest(new { error = "IMDB ID is required" });
            }

            item.FetchSuccess = true;
            var saved = await _socialRepository.SaveImdbCacheAsync(item).ConfigureAwait(false);
            return Ok(saved);
        }

        /// <summary>
        /// Refresh IMDB cache (remove cached item).
        /// </summary>
        /// <param name="imdbId">The IMDB ID.</param>
        /// <returns>Success status.</returns>
        [HttpDelete("IMDB/{imdbId}")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<object>> RefreshImdbItem(string imdbId)
        {
            var userId = GetCurrentUserId();
            if (userId == null || !IsAdmin(userId.Value))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only administrators can change the IMDb cache" });
            }

            await _socialRepository.RemoveImdbCacheAsync(imdbId).ConfigureAwait(false);
            return Ok(new { success = true, message = "Cache cleared. Re-lookup to refresh." });
        }

        #endregion
    }

    /// <summary>
    /// Request model for profile updates.
    /// </summary>
    public class ProfileUpdateRequest
    {
        /// <summary>
        /// Gets or sets the bio.
        /// </summary>
        public string? Bio { get; set; }

        /// <summary>
        /// Gets or sets the privacy settings.
        /// </summary>
        public UserPrivacySettings? Privacy { get; set; }
    }

    /// <summary>
    /// Request model for setting status.
    /// </summary>
    public class SetStatusRequest
    {
        /// <summary>
        /// Gets or sets the status. Valid values: Online, Away, DoNotDisturb, Invisible, or null to clear.
        /// </summary>
        public string? Status { get; set; }
    }

    /// <summary>
    /// Request model for updating profile favorites.
    /// </summary>
    public class FavoritesRequest
    {
        /// <summary>
        /// Gets or sets the favorite items (legacy, max 4).
        /// </summary>
        public List<FavoriteItem>? Favorites { get; set; }

        /// <summary>
        /// Gets or sets the favorite rows (max 5 rows, each with max 30 items).
        /// </summary>
        public List<FavoriteRow>? FavoriteRows { get; set; }
    }

    /// <summary>
    /// Request model for updating privacy settings.
    /// </summary>
    public class PrivacySettingsRequest
    {
        /// <summary>
        /// Gets or sets profile visibility. Values: Public, Friends, Private.
        /// </summary>
        public string? ProfileVisibility { get; set; }

        /// <summary>
        /// Gets or sets who can see online status. Values: Everyone, Friends, Nobody.
        /// </summary>
        public string? ShowOnlineStatus { get; set; }

        /// <summary>
        /// Gets or sets who can see watched history. Values: Everyone, Friends, Nobody.
        /// </summary>
        public string? ShowWatchedHistory { get; set; }

        /// <summary>
        /// Gets or sets who can see friends list. Values: Everyone, Friends, Nobody.
        /// </summary>
        public string? ShowFriendsList { get; set; }

        /// <summary>
        /// Gets or sets who can see currently watching. Values: Everyone, Friends, Nobody.
        /// </summary>
        public string? ShowCurrentlyWatching { get; set; }

        /// <summary>
        /// Gets or sets who can send friend requests. Values: Everyone, Nobody.
        /// </summary>
        public string? AllowFriendRequests { get; set; }

        /// <summary>
        /// Gets or sets who can send messages. Values: Everyone, Friends, Nobody.
        /// </summary>
        public string? AllowMessages { get; set; }

        // The three below back the simple toggles in the profile settings dialog. That dialog used
        // to PUT /Social/MyProfile, a route that never existed - Jellyfin answered 405 with
        // "Allow: GET" and the Save button silently did nothing (issue #72).

        /// <summary>
        /// Gets or sets whether this user's ratings and reviews are visible to others.
        /// </summary>
        public bool? ShowRatings { get; set; }

        /// <summary>
        /// Gets or sets whether this user's watch activity is visible to others.
        /// </summary>
        public bool? ShowActivity { get; set; }

        /// <summary>
        /// Gets or sets whether others may follow / send friend requests to this user.
        /// </summary>
        public bool? AllowFollows { get; set; }
    }

    /// <summary>
    /// Request model for creating a list.
    /// </summary>
    public class CreateListRequest
    {
        /// <summary>
        /// Gets or sets the title.
        /// </summary>
        [Required]
        public string Title { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the description.
        /// </summary>
        public string? Description { get; set; }

        /// <summary>
        /// Gets or sets the list type (Movies, Series, Mixed).
        /// </summary>
        public string? ListType { get; set; }

        /// <summary>
        /// Gets or sets the max items (up to 50).
        /// </summary>
        public int? MaxItems { get; set; }

        /// <summary>
        /// Gets or sets visibility to regular users.
        /// </summary>
        public bool? VisibleToRegularUsers { get; set; }

        /// <summary>
        /// Gets or sets visibility to friends.
        /// </summary>
        public bool? VisibleToFriends { get; set; }

        /// <summary>
        /// Gets or sets whether this is a favorites list.
        /// </summary>
        public bool? IsFavorites { get; set; }

        /// <summary>
        /// Gets or sets whether this is a watchlist.
        /// </summary>
        public bool? IsWatchlist { get; set; }
    }

    /// <summary>
    /// Request model for updating a list.
    /// </summary>
    public class UpdateListRequest
    {
        /// <summary>
        /// Gets or sets the title.
        /// </summary>
        public string? Title { get; set; }

        /// <summary>
        /// Gets or sets the description.
        /// </summary>
        public string? Description { get; set; }

        /// <summary>
        /// Gets or sets the list type.
        /// </summary>
        public string? ListType { get; set; }

        /// <summary>
        /// Gets or sets the max items.
        /// </summary>
        public int? MaxItems { get; set; }

        /// <summary>
        /// Gets or sets visibility to regular users.
        /// </summary>
        public bool? VisibleToRegularUsers { get; set; }

        /// <summary>
        /// Gets or sets visibility to friends.
        /// </summary>
        public bool? VisibleToFriends { get; set; }
    }

    /// <summary>
    /// Request model for adding a list item.
    /// </summary>
    public class AddListItemRequest
    {
        /// <summary>
        /// Gets or sets the Jellyfin item ID.
        /// </summary>
        public Guid? ItemId { get; set; }

        /// <summary>
        /// Gets or sets the IMDB ID (for external items).
        /// </summary>
        public string? ImdbId { get; set; }

        /// <summary>
        /// Gets or sets the title.
        /// </summary>
        public string? Title { get; set; }

        /// <summary>
        /// Gets or sets the image URL.
        /// </summary>
        public string? ImageUrl { get; set; }

        /// <summary>
        /// Gets or sets the overview.
        /// </summary>
        public string? Overview { get; set; }

        /// <summary>
        /// Gets or sets the year.
        /// </summary>
        public int? Year { get; set; }

        /// <summary>
        /// Gets or sets the media type.
        /// </summary>
        public string? MediaType { get; set; }

        /// <summary>
        /// Gets or sets genres as JSON.
        /// </summary>
        public string? Genres { get; set; }

        /// <summary>
        /// Gets or sets the note.
        /// </summary>
        public string? Note { get; set; }
    }

    /// <summary>
    /// Request model for updating a list item.
    /// </summary>
    public class UpdateListItemRequest
    {
        /// <summary>
        /// Gets or sets the note.
        /// </summary>
        public string? Note { get; set; }

        /// <summary>
        /// Gets or sets the position.
        /// </summary>
        public int? Position { get; set; }
    }

    /// <summary>
    /// Request model for reordering items.
    /// </summary>
    public class ReorderItemsRequest
    {
        /// <summary>
        /// Gets or sets the item IDs in new order.
        /// </summary>
        [Required]
        public System.Collections.Generic.List<Guid> ItemIds { get; set; } = new System.Collections.Generic.List<Guid>();
    }
}
