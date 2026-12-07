using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings
{
    /// <summary>
    /// Drops a user's cached watch profile as soon as anything they have watched changes.
    /// </summary>
    /// <remarks>
    /// Profile stats (films, shows, hours) and the taste chart come from a per-user profile that
    /// is cached for half an hour (<see cref="GenreAffinityService"/>). Nothing cleared it early,
    /// so marking a show unwatched left the numbers unchanged until the cache ran out, which read
    /// as the stats not following the watched mark at all (issue #107). Any change to a user's
    /// play state - marked watched or unwatched, playback finished - now drops that user's entry,
    /// and the next profile view recomputes it.
    /// </remarks>
    public class WatchedStatsInvalidationService : IHostedService, IDisposable
    {
        private readonly IUserDataManager _userDataManager;
        private readonly ILogger<WatchedStatsInvalidationService> _logger;
        private bool _subscribed;

        /// <summary>
        /// Initializes a new instance of the <see cref="WatchedStatsInvalidationService"/> class.
        /// </summary>
        /// <param name="userDataManager">User data manager.</param>
        /// <param name="logger">Logger.</param>
        public WatchedStatsInvalidationService(IUserDataManager userDataManager, ILogger<WatchedStatsInvalidationService> logger)
        {
            _userDataManager = userDataManager;
            _logger = logger;
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            // A failure here must never stop the server from starting; the stats then simply
            // refresh on the cache timer, as before.
            try
            {
                Subscribe();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Ratings: could not watch play-state changes; profile stats refresh every 30 minutes instead");
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken)
        {
            Unsubscribe();
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Unsubscribe();
            GC.SuppressFinalize(this);
        }

        // Kept in their own methods so a server whose event has a different shape fails inside
        // StartAsync's try, not when StartAsync itself is compiled.
        private void Subscribe()
        {
            _userDataManager.UserDataSaved += OnUserDataSaved;
            _subscribed = true;
        }

        private void Unsubscribe()
        {
            if (!_subscribed)
            {
                return;
            }

            try
            {
                _userDataManager.UserDataSaved -= OnUserDataSaved;
            }
            catch (Exception)
            {
                // Shutting down; nothing to do.
            }

            _subscribed = false;
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            try
            {
                if (e != null && !e.UserId.Equals(Guid.Empty))
                {
                    GenreAffinityService.Invalidate(e.UserId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ratings: could not refresh profile stats after a play-state change");
            }
        }
    }
}
