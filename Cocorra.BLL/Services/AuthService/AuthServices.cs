using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.Auth;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.BLL.Base;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.ProfileService;
using Microsoft.Extensions.Logging;

namespace Cocorra.BLL.Services.AuthServices
{
    public class AuthServices : ResponseHandler, IAuthServices
    {
        // Every refresh pushes the expiry forward again, so this is how long a user can go without
        // opening the app before having to log in again.
        private const int RefreshTokenLifetimeDays = 30;

        public const string ForgotPasswordGenericMessage = "If your email is registered, you will receive a password reset code shortly.";

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole<Guid>> _roleManager;
        private readonly IConfiguration _configuration;
        private readonly IUploadVoice _uploadVoice;
        private readonly AppDbContext _context;
        private readonly IEmailQueue _emailQueue;
        private readonly IUploadImage _uploadImage;
        private readonly IRoomRepository _roomRepository;
        private readonly IEventTracker _eventTracker;
        private readonly IBlockedDevicesService _blockedDevicesService;
        private readonly IOtpAttemptLimiter _otpAttemptLimiter;
        private readonly IOtpCodeService _otpCodes;
        private readonly ILogger<AuthServices>? _logger;

        public AuthServices(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole<Guid>> roleManager,
            IConfiguration configuration,
            IUploadVoice uploadVoice,
            IEmailQueue emailQueue,
            IUploadImage uploadImage,
            AppDbContext context,
            IRoomRepository roomRepository,
            IEventTracker eventTracker,
            IBlockedDevicesService blockedDevicesService,
            IOtpAttemptLimiter otpAttemptLimiter,
            IOtpCodeService otpCodes,
            ILogger<AuthServices>? logger = null)
        {
            _blockedDevicesService = blockedDevicesService;
            _uploadImage = uploadImage;
            _context = context;
            _uploadVoice = uploadVoice;
            _userManager = userManager;
            _roleManager = roleManager;
            _emailQueue = emailQueue;
            _configuration = configuration;
            _roomRepository = roomRepository;
            _eventTracker = eventTracker;
            _otpAttemptLimiter = otpAttemptLimiter;
            _otpCodes = otpCodes;
            _logger = logger;
        }

        public async Task<Response<object>> RegisterAsync(RegisterDto dto, DeviceInfoDto? device = null)
        {
            // Model validation already enforces this on the HTTP path; checked again here so no
            // caller can create an under-18 account, and before any voice/photo upload happens.
            var age = dto.BirthDate is { } birthDate
                ? AgePolicy.AgeFromBirthDate(birthDate, DateTime.UtcNow)
                : dto.Age;
            if (!AgePolicy.IsAllowed(age))
                return BadRequest<object>(AgePolicy.RangeErrorMessage).WithErrorCode(ErrorCodes.AgeNotAllowed);

            string preferredLanguage;
            if (string.IsNullOrWhiteSpace(dto.PreferredLanguage))
            {
                preferredLanguage = SupportedLanguages.Default;
            }
            else if (!SupportedLanguages.TryNormalize(dto.PreferredLanguage, out preferredLanguage))
            {
                return BadRequest<object>(LanguagePreferenceService.UnsupportedLanguageMessage)
                    .WithErrorCode(ErrorCodes.UnsupportedLanguage);
            }

            var strategy = _context.Database.CreateExecutionStrategy();
            Guid? registeredUserId = null;
            var response = await strategy.ExecuteAsync(async () =>
            {
                using var transaction = await _context.Database.BeginTransactionAsync();
                string? voicePathToDelete = null;
                string? profilePicturePathToDelete = null;

                try
                {
                    var existingUser = await _userManager.FindByEmailAsync(dto.Email!);
                    if (existingUser is not null)
                        return BadRequest<object>("Email is already registered").WithErrorCode(ErrorCodes.EmailAlreadyRegistered);

                    var voicePath = await _uploadVoice.SaveVoice(dto.VoiceVerification!);
                    if (voicePath.StartsWith("Error"))
                        return BadRequest<object>(voicePath).WithErrorCode(UploadErrorCodes.FromUploadResult(voicePath));
                    voicePathToDelete = voicePath;
                    var profilePicturePath = await _uploadImage.SaveImageAsync(dto.ProfilePicture!);
                    if (profilePicturePath.StartsWith("Error"))
                    {
                        await _uploadVoice.DeleteVoiceAsync(voicePathToDelete, null, "RegistrationRollback");
                        return BadRequest<object>(profilePicturePath).WithErrorCode(UploadErrorCodes.FromUploadResult(profilePicturePath));
                    }
                    profilePicturePathToDelete = profilePicturePath;
                    var submittedAtUtc = DateTime.UtcNow;
                    var user = new ApplicationUser
                    {
                        UserName = dto.Email,
                        Email = dto.Email,
                        FirstName = dto.FirstName!,
                        LastName = dto.LastName!,
                        Age = age,
                        BirthDate = dto.BirthDate,
                        Status = UserStatus.Pending,
                        VoiceVerificationPath = voicePath,
                        VoiceVerificationVersion = 1,
                        VoiceVerificationSubmittedAtUtc = submittedAtUtc,
                        EmailConfirmed = false,
                        CreatedAt = submittedAtUtc,
                        ProfilePicturePath = profilePicturePath,
                        PreferredLanguage = preferredLanguage
                    };

                    var result = await _userManager.CreateAsync(user, dto.Password!);
                    if (!result.Succeeded)
                    {
                        await _uploadVoice.DeleteVoiceAsync(voicePathToDelete, null, "RegistrationRollback");
                        var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                        var failure = BadRequest<object>($"Registration failed: {errors}");
                        var errorCode = ResolveRegistrationIdentityErrorCode(result.Errors);
                        return errorCode != null ? failure.WithErrorCode(errorCode) : failure;
                    }

                    if (!await _roleManager.RoleExistsAsync("User"))
                        await _roleManager.CreateAsync(new IdentityRole<Guid>("User"));

                    var roleResult = await _userManager.AddToRoleAsync(user, "User");
                    if (!roleResult.Succeeded)
                        throw new Exception("Failed to assign role");
                    var (restrictedToken, restrictedRoles) = await GenerateJwtToken(user);
                    var restrictedRefreshToken = GenerateRefreshToken();
                    user.RefreshToken = restrictedRefreshToken;
                    user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(RefreshTokenLifetimeDays);
                    await _userManager.UpdateAsync(user);

                    _eventTracker.Track(EventTypes.UserRegistered, user.Id);
                    _eventTracker.Track(EventTypes.VoiceVerificationSubmitted, user.Id);

                    var restrictedAuth = new AuthModel
                    {
                        Email = user.Email,
                        Username = user.UserName,
                        Token = new JwtSecurityTokenHandler().WriteToken(restrictedToken),
                        ExpiresOn = restrictedToken.ValidTo,
                        Roles = restrictedRoles.ToList(),
                        RefreshToken = restrictedRefreshToken,
                        RefreshTokenExpiration = user.RefreshTokenExpiryTime,
                        UserStatus = user.Status.ToString()
                    };

                    await transaction.CommitAsync();
                    registeredUserId = user.Id;

                    // Send the verification email only AFTER the account is committed. A mail-provider
                    // failure must not roll back the registration; the user can request a new code
                    // via ResendOtp.
                    var fullImagePath = EmailTemplates.ResolveLogoUrl(_configuration["EmailSettings:LogoUrl"]);
                    _otpAttemptLimiter.TryBeginSend(user.Email!, OtpPurposes.EmailConfirmation);
                    if (!_emailQueue.TryEnqueueOtpEmail(user.Id, OtpPurposes.EmailConfirmation, user.Email!, user.FirstName, fullImagePath, user.PreferredLanguage))
                    {
                        _logger?.LogError("Email queue full; verification email for user {UserId} was not sent", user.Id);
                    }

                    return Created<object>(restrictedAuth, meta: new { message = "Registration successful! Check Your Email ." });
                }
                catch (Exception ex)
                {
                    try
                    {
                        await transaction.RollbackAsync();
                    }
                    catch (Exception rollbackEx)
                    {
                        _logger?.LogError(rollbackEx, "Failed to roll back registration transaction");
                    }

                    await _uploadVoice.DeleteVoiceAsync(voicePathToDelete, null, "RegistrationRollback");
                    _uploadImage.DeleteImage(profilePicturePathToDelete);
                    _logger?.LogError(ex, "Registration failed");
                    return BadRequest<object>("Registration failed. Please try again.");
                }
            });

            // Record the device outside the strategy delegate: inside it EF suspends retries
            // on nested saves, and an error there would run the cleanup that deletes files
            // for an already-committed registration.
            if (registeredUserId is { } userId)
                await _blockedDevicesService.RegisterDeviceAsync(userId, device);

            return response;
        }

        public async Task<Response<object>> LoginAsync(LoginDto dto, DeviceInfoDto? device = null)
        {
            var user = await _userManager.FindByEmailAsync(dto.Email!);
            if (user == null || user.Status == UserStatus.Deleted)
            {
                DummyPasswordCheck.Run(_userManager.PasswordHasher, dto.Password);
                return BadRequest<object>("Invalid Email or Password").WithErrorCode(ErrorCodes.InvalidCredentials);
            }

            if (!await _userManager.CheckPasswordAsync(user, dto.Password!))
            {
                return BadRequest<object>("Invalid Email or Password").WithErrorCode(ErrorCodes.InvalidCredentials);
            }

            // SECURITY: Check lockout only AFTER the password is verified. Checking it first
            // would tell anyone who knows just the email that the account exists and is banned.
            if (await _userManager.IsLockedOutAsync(user))
            {
                return Forbidden<object>("Account is locked or banned.", new { lockoutEnd = user.LockoutEnd })
                    .WithErrorCode(LockoutErrorCodeFor(user));
            }

            // Clear any accumulated failed access attempts on successful login.
            await _userManager.ResetAccessFailedCountAsync(user);

            if (!user.EmailConfirmed)
            {
                return BadRequest<object>("Please confirm your email before logging in.").WithErrorCode(ErrorCodes.EmailNotConfirmed);
            }
            switch (user.Status)
            {
                case UserStatus.Pending:
                case UserStatus.ReRecord:
                    // SECURITY: Issue a RESTRICTED JWT for verification-stage users.
                    // The JWT contains VerificationStatus=Pending/ReRecord, which is enforced
                    // by the "VerificationOnly" policy. All other endpoints use the default
                    // "FullAccess" policy (requires VerificationStatus=Active) and will reject this token.
                    var (restrictedToken, restrictedRoles) = await GenerateJwtToken(user);
                    var restrictedRefreshToken = GenerateRefreshToken();
                    user.RefreshToken = restrictedRefreshToken;
                    user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(RefreshTokenLifetimeDays);
                    await _userManager.UpdateAsync(user);

                    // Register here too: verification-stage users hold a real (restricted)
                    // session, and they are exactly the cohort that gets banned for a bad
                    // voice sample. Skipping them would leave their devices unbannable.
                    await _blockedDevicesService.RegisterDeviceAsync(user.Id, device);

                    var restrictedAuth = new AuthModel
                    {
                        Email = user.Email,
                        Username = user.UserName,
                        Token = new JwtSecurityTokenHandler().WriteToken(restrictedToken),
                        ExpiresOn = restrictedToken.ValidTo,
                        Roles = restrictedRoles.ToList(),
                        RefreshToken = restrictedRefreshToken,
                        RefreshTokenExpiration = user.RefreshTokenExpiryTime,
                        UserStatus = user.Status.ToString()
                    };
                    return Success<object>(restrictedAuth, meta: new { userStatus = user.Status.ToString() });
                case UserStatus.Rejected:
                    return BadRequest<object>(new { userStatus = user.Status.ToString() }, "Your account has been rejected.")
                        .WithErrorCode(ErrorCodes.AccountRejected);
                case UserStatus.Banned:
                    return BadRequest<object>(new { userStatus = user.Status.ToString() }, "Your account has been banned.")
                        .WithErrorCode(ErrorCodes.AccountBanned);
                case UserStatus.Active:
                    break;
                default:
                    return BadRequest<object>("Invalid user status.").WithErrorCode(ErrorCodes.AccountNotActive);
            }

            var (jwtToken, roles) = await GenerateJwtToken(user);
            var refreshToken = GenerateRefreshToken();
            user.RefreshToken = refreshToken;
            user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(RefreshTokenLifetimeDays);
            await _userManager.UpdateAsync(user);

            await _blockedDevicesService.RegisterDeviceAsync(user.Id, device);

            var authModel = new AuthModel
            {
                Email = user.Email,
                Username = user.UserName,
                Token = new JwtSecurityTokenHandler().WriteToken(jwtToken),
                ExpiresOn = jwtToken.ValidTo,
                Roles = roles.ToList(),
                RefreshToken = refreshToken,
                RefreshTokenExpiration = user.RefreshTokenExpiryTime,
                UserStatus = user.Status.ToString()
            };
            return Success<object>(authModel);
        }

        public async Task<Response<string>> SubmitMbtiAsync(Guid userId, SubmitMbtiDto dto)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return BadRequest<string>("User not found.");

            user.MBTI = dto.MBTI;
            var result = await _userManager.UpdateAsync(user);

            if (result.Succeeded)
            {
                _eventTracker.Track(EventTypes.MbtiSubmitted, userId, new { mbti = dto.MBTI });
                return Success("MBTI updated successfully.");
            }

            return BadRequest<string>("Failed to update MBTI.");
        }

        public async Task<Response<string>> ForgotPasswordAsync(ForgotPasswordDto dto)
        {
            var user = await _userManager.FindByEmailAsync(dto.Email!);
            // SECURITY: every branch (unknown, cooldown, sent, send failed) returns the same
            // message so the endpoint cannot be used to discover registered emails.
            if (user == null)
                return Success(ForgotPasswordGenericMessage);

            // Anti email-bombing: skip the send inside the cooldown window, same response.
            // Requesting a new code does NOT reset the failed-attempt counter.
            if (!_otpAttemptLimiter.TryBeginSend(dto.Email!, OtpPurposes.PasswordReset))
                return Success(ForgotPasswordGenericMessage);

            var fullImagePath = EmailTemplates.ResolveLogoUrl(_configuration["EmailSettings:LogoUrl"]);

            // Issued and sent in the background, not awaited: doing that work only for real
            // accounts would let the response time reveal which emails are registered.
            if (!_emailQueue.TryEnqueueOtpEmail(user.Id, OtpPurposes.PasswordReset, user.Email!, user.FirstName, fullImagePath, user.PreferredLanguage))
            {
                _logger?.LogError("Email queue full; password reset email for user {UserId} was not sent", user.Id);
            }

            return Success(ForgotPasswordGenericMessage);
        }


        // Same rule as RoomService/AdminService/UserRepository: stored paths are full storage URLs
        // (returned as-is) or legacy wwwroot-relative paths (prefixed with AppSettings:BaseUrl).
        private string? BuildFullUrl(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return null;

            if (relativePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return relativePath;
            }

            var baseUrl = _configuration["AppSettings:BaseUrl"]?.TrimEnd('/') ?? "";
            return $"{baseUrl}/{relativePath.Replace("\\", "/").TrimStart('/')}";
        }

        private async Task<(JwtSecurityToken Token, IList<string> Roles)> GenerateJwtToken(ApplicationUser user)
        {
            var userRoles = await _userManager.GetRolesAsync(user);
            var claims = new List<Claim>
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email!),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.UserName!),
                // profile Picture URL claim
                new Claim("profilePicture", BuildFullUrl(user.ProfilePicturePath) ?? ""),
                // SECURITY: Embed verification status for policy-based authorization.
                // This claim determines whether the user can access full app features (Active)
                // or only verification endpoints (Pending/ReRecord).
                new Claim("VerificationStatus", user.Status.ToString()),
                // SECURITY: lets OnTokenValidated reject this token once the password changes.
                new Claim(SecurityStampClaim.Type, SecurityStampClaim.Compute(user.SecurityStamp))
            };

            foreach (var role in userRoles) claims.Add(new Claim(ClaimTypes.Role, role));

            var key = Encoding.ASCII.GetBytes(_configuration["JWTSetting:securityKey"]!);
            var authKey = new SymmetricSecurityKey(key);

            var token = new JwtSecurityToken(
                audience: _configuration["JWTSetting:ValidAudience"],
                issuer: _configuration["JWTSetting:ValidIssuer"],
                expires: DateTime.UtcNow.AddDays(1),
                claims: claims,
                signingCredentials: new SigningCredentials(authKey, SecurityAlgorithms.HmacSha256)
            );

            return (token, userRoles);
        }
        public async Task<Response<string>> UpdateFcmTokenAsync(Guid userId, string fcmToken)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return BadRequest<string>("User not found.");

            if (!string.IsNullOrWhiteSpace(fcmToken))
            {
                var staleUsers = await _userManager.Users
                    .Where(u => u.FcmToken == fcmToken && u.Id != userId)
                    .ToListAsync();

                foreach (var staleUser in staleUsers)
                {
                    staleUser.FcmToken = null;
                    await _userManager.UpdateAsync(staleUser);
                }
            }

            user.FcmToken = fcmToken;
            await _userManager.UpdateAsync(user);

            return Success("FCM Token updated successfully.");
        }
        /// <summary>Runs Identity's password validators; returns the joined errors, or null if valid.</summary>
        private async Task<string?> ValidateNewPasswordAsync(string password)
        {
            var errors = new List<string>();
            foreach (var validator in _userManager.PasswordValidators)
            {
                var result = await validator.ValidateAsync(_userManager, new ApplicationUser(), password);
                if (!result.Succeeded)
                    errors.AddRange(result.Errors.Select(e => e.Description));
            }
            return errors.Count == 0 ? null : string.Join(", ", errors);
        }

        public async Task<Response<string>> ResetPasswordAsync(ResetPasswordDto dto)
        {
            // Check the new password BEFORE the code: a valid code is used up when checked, so a
            // rejected password afterwards would force the user to request another one. The
            // password rules do not depend on the account, so this reveals nothing about it.
            var passwordErrors = await ValidateNewPasswordAsync(dto.NewPassword);
            if (passwordErrors != null)
                return BadRequest<string>($"Password reset failed: {passwordErrors}").WithErrorCode(ErrorCodes.PasswordRejected);

            // Reserve the attempt atomically BEFORE verifying, so concurrent bursts cannot
            // all pass the check before any failure is recorded.
            if (!_otpAttemptLimiter.TryRegisterAttempt(dto.Email, OtpPurposes.PasswordReset))
                return TooManyRequests<string>("Too many failed attempts. Please try again later.").WithErrorCode(ErrorCodes.TooManyOtpAttempts);

            var user = await _userManager.FindByEmailAsync(dto.Email);

            // Unknown user is indistinguishable from a wrong code (the attempt is already counted).
            // The lookup still runs for an unknown user (with an id no code can match) so both
            // cases cost the same database round trip.
            var isValidOtp = await _otpCodes.TryConsumeAsync(user?.Id ?? Guid.Empty, OtpPurposes.PasswordReset, dto.OtpCode);
            if (user == null || !isValidOtp)
                return BadRequest<string>("Invalid or expired OTP code.").WithErrorCode(ErrorCodes.InvalidOtp);

            _otpAttemptLimiter.Reset(dto.Email, OtpPurposes.PasswordReset);

            var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
            var result = await _userManager.ResetPasswordAsync(user, resetToken, dto.NewPassword);

            if (!result.Succeeded)
            {
                var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                var failure = BadRequest<string>($"Password reset failed: {errors}");
                return AllErrorsArePasswordRules(result.Errors)
                    ? failure.WithErrorCode(ErrorCodes.PasswordRejected)
                    : failure;
            }

            await RevokeSessionsAsync(user);

            return Success("Password has been reset successfully.");
        }
        public async Task<Response<string>> ReRecordVoiceAsync(string email, Microsoft.AspNetCore.Http.IFormFile voiceFile)
        {
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null) return BadRequest<string>("User not found.");

            if (user.Status != UserStatus.ReRecord)
                return BadRequest<string>("You can only re-record your voice when your status is 'ReRecord'.")
                    .WithErrorCode(ErrorCodes.ReRecordNotAllowed);

            var newVoicePath = await _uploadVoice.SaveVoice(voiceFile);
            if (newVoicePath.StartsWith("Error"))
                return BadRequest<string>(newVoicePath).WithErrorCode(UploadErrorCodes.FromUploadResult(newVoicePath));

            var replacedVoicePath = user.VoiceVerificationPath;
            user.VoiceVerificationPath = newVoicePath;
            user.VoiceVerificationVersion += 1;
            user.VoiceVerificationSubmittedAtUtc = DateTime.UtcNow;
            user.Status = UserStatus.Pending;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
            {
                await _uploadVoice.DeleteVoiceAsync(newVoicePath, user.Id, "ReRecordUpdateFailed");
                return BadRequest<string>("Failed to update voice verification.");
            }

            await _uploadVoice.DeleteVoiceAsync(replacedVoicePath, user.Id, "ReRecordUpload");

            _eventTracker.Track(EventTypes.VoiceVerificationSubmitted, user.Id);

            return Success("Voice re-recorded successfully. Your account is now pending review.");
        }

        public async Task<Response<string>> UpdatePasswordAsync(Guid userId, string currentPassword, string newPassword)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return BadRequest<string>("User not found.");

            var result = await _userManager.ChangePasswordAsync(user, currentPassword, newPassword);
            if (!result.Succeeded)
            {
                var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                var failure = BadRequest<string>($"Password update failed: {errors}");
                if (result.Errors.Any(e =>
                        string.Equals(e.Code, nameof(IdentityErrorDescriber.PasswordMismatch), StringComparison.OrdinalIgnoreCase)))
                    return failure.WithErrorCode(ErrorCodes.InvalidCredentials);

                return AllErrorsArePasswordRules(result.Errors)
                    ? failure.WithErrorCode(ErrorCodes.PasswordRejected)
                    : failure;
            }

            await RevokeSessionsAsync(user);

            return Success("Password updated successfully.");
        }

        /// <summary>
        /// Ends every existing session after a password reset or change, so whoever had the old
        /// password loses access. Access tokens are already dead: the password change rotated the
        /// security stamp, which OnTokenValidated checks. This kills the refresh token, and clears
        /// the push token so notifications stop going to the old device.
        /// </summary>
        private async Task RevokeSessionsAsync(ApplicationUser user)
        {
            user.RefreshToken = null;
            user.RefreshTokenExpiryTime = DateTime.UtcNow;
            user.FcmToken = null;
            await _userManager.UpdateAsync(user);
        }

        private string GenerateRefreshToken()
        {
            var randomNumber = new byte[32];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(randomNumber);
            return Convert.ToBase64String(randomNumber);
        }

        public async Task<Response<AuthModel>> RefreshTokenAsync(RefreshTokenDto dto, DeviceInfoDto? device = null)
        {
            var user = await _userManager.Users
                .SingleOrDefaultAsync(u => u.RefreshToken == dto.RefreshToken);

            if (user == null || user.Status == UserStatus.Deleted || user.RefreshTokenExpiryTime <= DateTime.UtcNow)
            {
                return BadRequest<AuthModel>("Invalid or expired refresh token.").WithErrorCode(ErrorCodes.InvalidRefreshToken);
            }

            if (user.Status is UserStatus.Banned or UserStatus.Rejected)
            {
                await TryClearRefreshTokenAsync(user);
                return BuildLockoutForbiddenResponse(user);
            }

            if (await _userManager.IsLockedOutAsync(user))
            {
                return BuildLockoutForbiddenResponse(user);
            }

            var (newAccessToken, roles) = await GenerateJwtToken(user);
            var newRefreshToken = GenerateRefreshToken();

            user.RefreshToken = newRefreshToken;
            user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(RefreshTokenLifetimeDays);

            if (!await TryPersistRefreshTokenAsync(user))
            {
                return await ResolveRefreshUpdateConflictAsync(user.Id);
            }

            // Refresh is the only auth traffic a long-lived session generates, so this is
            // what keeps LastSeenAt current and catches devices added after the last login.
            await _blockedDevicesService.RegisterDeviceAsync(user.Id, device);

            return Success(new AuthModel
            {
                Token = new JwtSecurityTokenHandler().WriteToken(newAccessToken),
                RefreshToken = newRefreshToken,
                ExpiresOn = newAccessToken.ValidTo,
                RefreshTokenExpiration = user.RefreshTokenExpiryTime,
                Email = user.Email,
                Username = user.UserName,
                Roles = roles.ToList(),
                UserStatus = user.Status.ToString()
            });
        }

        private async Task TryClearRefreshTokenAsync(ApplicationUser user)
        {
            user.RefreshToken = null;
            try
            {
                await _userManager.UpdateAsync(user);
            }
            catch (DbUpdateConcurrencyException)
            {
            }
        }

        private async Task<bool> TryPersistRefreshTokenAsync(ApplicationUser user)
        {
            try
            {
                var result = await _userManager.UpdateAsync(user);
                return result is { Succeeded: true };
            }
            catch (DbUpdateConcurrencyException)
            {
                return false;
            }
        }

        private async Task<Response<AuthModel>> ResolveRefreshUpdateConflictAsync(Guid userId)
        {
            var freshUser = await _context.Users
                .AsNoTracking()
                .SingleOrDefaultAsync(u => u.Id == userId);

            if (freshUser != null
                && (freshUser.Status is UserStatus.Banned or UserStatus.Rejected
                    || await _userManager.IsLockedOutAsync(freshUser)))
            {
                return BuildLockoutForbiddenResponse(freshUser);
            }

            return Conflict<AuthModel>("Refresh token was already used or the account changed. Please try again.");
        }

        private Response<AuthModel> BuildLockoutForbiddenResponse(ApplicationUser user) =>
            Forbidden<AuthModel>("Account is locked or banned.", new { lockoutEnd = user.LockoutEnd })
                .WithErrorCode(LockoutErrorCodeFor(user));

        public async Task<Response<string>> RevokeTokenAsync(Guid userId)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return BadRequest<string>("Invalid user");

            if (string.IsNullOrEmpty(user.RefreshToken) && string.IsNullOrEmpty(user.FcmToken))
                return Success<string>("Token already revoked.");

            user.RefreshToken = null;
            user.RefreshTokenExpiryTime = DateTime.UtcNow;
            user.FcmToken = null;
            await _userManager.UpdateAsync(user);

            return Success<string>("Token revoked successfully.");
        }

        private static string LockoutErrorCodeFor(ApplicationUser user) => user.Status switch
        {
            UserStatus.Banned => ErrorCodes.AccountBanned,
            UserStatus.Rejected => ErrorCodes.AccountRejected,
            _ => ErrorCodes.AccountLocked
        };

        private static string? ResolveRegistrationIdentityErrorCode(IEnumerable<IdentityError> errors)
        {
            var errorList = errors.ToList();
            if (errorList.Count == 0)
                return null;

            if (errorList.Any(e =>
                    string.Equals(e.Code, nameof(IdentityErrorDescriber.DuplicateEmail), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Code, nameof(IdentityErrorDescriber.DuplicateUserName), StringComparison.OrdinalIgnoreCase)))
                return ErrorCodes.EmailAlreadyRegistered;

            if (AllErrorsArePasswordRules(errorList))
                return ErrorCodes.PasswordRejected;

            return null;
        }

        private static bool AllErrorsArePasswordRules(IEnumerable<IdentityError> errors)
        {
            var errorList = errors as ICollection<IdentityError> ?? errors.ToList();
            return errorList.Count > 0 && errorList.All(e =>
                !string.IsNullOrEmpty(e.Code)
                && e.Code.StartsWith("Password", StringComparison.OrdinalIgnoreCase));
        }
    }
}