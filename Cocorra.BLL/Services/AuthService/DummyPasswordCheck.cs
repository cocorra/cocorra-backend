using System;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Identity;

namespace Cocorra.BLL.Services.Auth
{
    /// <summary>
    /// Runs a password hash check for an email that has no account, so "unknown email" takes as
    /// long as "wrong password" and response times don't reveal which emails exist.
    /// </summary>
    internal static class DummyPasswordCheck
    {
        private static string? _dummyPasswordHash;

        public static void Run(IPasswordHasher<ApplicationUser> hasher, string? password)
        {
            var dummyUser = new ApplicationUser();
            _dummyPasswordHash ??= hasher.HashPassword(dummyUser, Guid.NewGuid().ToString());
            hasher.VerifyHashedPassword(dummyUser, _dummyPasswordHash, password ?? string.Empty);
        }
    }
}
