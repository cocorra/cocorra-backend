using System.Text;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.ProfileDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.BLL.Base;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;

namespace Cocorra.BLL.Services.ProfileService
{
    public class ProfileService : ResponseHandler, IProfileService
    {
        private const int MaxAvatarPresetKeyLength = 100;
        private static readonly string[] AllowedPresetExtensions =
        {
            ".png", ".jpg", ".jpeg", ".webp", ".svg"
        };

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IFriendRepository _friendRepo;
        private readonly IUploadImage _uploadImage;

        public ProfileService(UserManager<ApplicationUser> userManager, IFriendRepository friendRepo, IUploadImage uploadImage)
        {
            _userManager = userManager;
            _friendRepo = friendRepo;
            _uploadImage = uploadImage;
        }

        public async Task<Response<MyProfileDto>> GetMyProfileAsync(Guid userId)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return NotFound<MyProfileDto>("User not found.");

            return Success(MapToMyProfileDto(user));
        }

        public async Task<Response<PublicProfileDto>> GetUserProfileAsync(Guid currentUserId, Guid targetUserId)
        {
            if (currentUserId == targetUserId)
                return BadRequest<PublicProfileDto>("Use the 'My Profile' endpoint for your own data.");

            var user = await _userManager.FindByIdAsync(targetUserId.ToString());
            if (user == null) return NotFound<PublicProfileDto>("User not found.");

            var friendship = await _friendRepo.GetFriendshipRelationAsync(currentUserId, targetUserId);

            bool isFriend = friendship?.Status == FriendRequestStatus.Accepted;

            var dto = new PublicProfileDto
            {
                UserId = user.Id,
                FullName = $"{user.FirstName} {user.LastName}",
                ProfilePicturePath = user.ProfilePicturePath ?? "",
                Bio = isFriend ? user.Bio : null,
                MBTI = isFriend ? user.MBTI : null,
                FriendshipStatus = friendship?.Status,
                IsFriend = isFriend
            };

            return Success(dto);
        }

        public async Task<Response<MyProfileDto>> UpdateProfileAsync(Guid userId, UpdateProfileDto dto)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return NotFound<MyProfileDto>("User not found.");

            user.FirstName = dto.FirstName;
            user.LastName = dto.LastName;
            user.Bio = dto.Bio;
            // The app sends back the age it loaded, which may be out of date by now.
            user.Age = user.BirthDate is { } birthDate
                ? AgePolicy.AgeFromBirthDate(birthDate, DateTime.UtcNow)
                : dto.Age;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return BadRequest<MyProfileDto>("Failed to update profile.");

            return Success(MapToMyProfileDto(user));
        }

        private static MyProfileDto MapToMyProfileDto(ApplicationUser user) => new()
        {
            Id = user.Id,
            FirstName = user.FirstName,
            LastName = user.LastName,
            Email = user.Email!,
            ProfilePicturePath = user.ProfilePicturePath ?? "",
            Bio = user.Bio,
            Age = user.Age,
            BirthDate = user.BirthDate,
            MBTI = user.MBTI,
            PreferredLanguage = SupportedLanguages.OrDefault(user.PreferredLanguage)
        };
        public async Task<Response<string>> UploadProfilePictureAsync(Guid userId, IFormFile imageFile)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return NotFound<string>("User not found.");

            var newImagePath = await _uploadImage.SaveImageAsync(imageFile);

            if (newImagePath.StartsWith("Error"))
                return BadRequest<string>(newImagePath).WithErrorCode(UploadErrorCodes.FromUploadResult(newImagePath));

            var oldImagePath = user.ProfilePicturePath;
            user.ProfilePicturePath = newImagePath;
            var result = await _userManager.UpdateAsync(user);

            if (!result.Succeeded)
            {
                _uploadImage.DeleteImage(newImagePath);
                return BadRequest<string>("Failed to update profile picture in database.");
            }

            if (!string.IsNullOrEmpty(oldImagePath))
            {
                _uploadImage.DeleteImage(oldImagePath);
            }

            return Success(newImagePath, "Profile picture updated successfully.");
        }

        public async Task<Response<string>> UpdateAvatarPresetAsync(Guid userId, UpdateAvatarPresetDto dto)
        {
            if (dto == null || !IsValidAvatarPresetKey(dto.AvatarPresetKey))
                return BadRequest<string>("Invalid avatar preset.");

            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return NotFound<string>("User not found.");

            user.ProfilePicturePath = dto.AvatarPresetKey;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return BadRequest<string>("Failed to update avatar preset.");

            return Success(user.ProfilePicturePath, "Avatar preset updated successfully.");
        }

        private static bool IsValidAvatarPresetKey(string? presetKey)
        {
            if (string.IsNullOrEmpty(presetKey) || presetKey.Length > MaxAvatarPresetKeyLength)
                return false;

            var dotIndex = presetKey.IndexOf('.');
            if (dotIndex >= 0 && !IsAllowedPresetExtension(presetKey.AsSpan(dotIndex)))
                return false;

            var stem = dotIndex >= 0 ? presetKey.AsSpan(0, dotIndex) : presetKey.AsSpan();
            if (stem.IsEmpty || !char.IsAsciiLetterOrDigit(stem[0]))
                return false;

            foreach (var ch in stem[1..])
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '_' && ch != '-')
                    return false;
            }

            return true;
        }

        private static bool IsAllowedPresetExtension(ReadOnlySpan<char> extension)
        {
            foreach (var allowed in AllowedPresetExtensions)
            {
                if (Ascii.EqualsIgnoreCase(extension, allowed))
                    return true;
            }

            return false;
        }
    }
}