using System;
using System.Threading.Tasks;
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
                _logger.LogWarning(ex, "Session termination for user {UserId} failed.", userId);
            }
        }
    }
}
