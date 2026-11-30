using System;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.RealTimeNotifier;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocorra.API.Services
{
    public sealed class SignalRSessionTerminator : IUserSessionTerminator
    {
        private readonly IRealTimeNotifier _notifier;
        private readonly ILogger<SignalRSessionTerminator> _logger;

        public SignalRSessionTerminator(IRealTimeNotifier notifier, ILogger<SignalRSessionTerminator>? logger = null)
        {
            _notifier = notifier;
            _logger = logger ?? NullLogger<SignalRSessionTerminator>.Instance;
        }

        public async Task TerminateAsync(Guid userId, string reason)
        {
            try
            {
                await _notifier.ForceLogoutAsync(userId, reason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ForceLogout broadcast for user {UserId} failed.", userId);
            }

            // Abort rather than purge the hubs' own trackers: the abort runs each hub's
            // OnDisconnectedAsync, which is what releases seats, stage slots and presence.
            foreach (var context in UserConnectionRegistry.TakeConnections(userId))
            {
                try
                {
                    context.Abort();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Aborting connection {ConnectionId} for user {UserId} failed.", context.ConnectionId, userId);
                }
            }
        }
    }
}
