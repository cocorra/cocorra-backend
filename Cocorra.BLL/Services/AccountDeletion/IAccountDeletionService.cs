using System;
using System.Threading.Tasks;
using Cocorra.BLL.Base;

namespace Cocorra.BLL.Services.AccountDeletion
{
    /// <summary>
    /// Permanently deletes an account. Both entry points run the same guards and the same
    /// erasure, so the in-app button and the public /delete-account page behave identically.
    /// </summary>
    public interface IAccountDeletionService
    {
        /// <summary>Deletes the account of an authenticated caller.</summary>
        Task<Response<string>> DeleteOwnAccountAsync(Guid userId);

        /// <summary>
        /// Deletes an account from outside the app. A wrong password and an unknown email return
        /// the same response, and lockout is only revealed once the password is verified.
        /// </summary>
        Task<Response<string>> DeleteWithCredentialsAsync(string email, string password);
    }
}
