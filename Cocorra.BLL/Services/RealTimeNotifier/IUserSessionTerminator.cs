using System;
using System.Threading.Tasks;

namespace Cocorra.BLL.Services.RealTimeNotifier
{
    /// <summary>
    /// Ends every live SignalR connection a user holds, on every hub. JWT revocation alone does
    /// not do this: a hub connection authenticates once, at connect time, and then stays open.
    /// </summary>
    public interface IUserSessionTerminator
    {
        /// <summary>Tells the user's clients why, then aborts their connections. Never throws.</summary>
        Task TerminateAsync(Guid userId, string reason);
    }
}
