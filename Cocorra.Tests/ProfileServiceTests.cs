using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Cocorra.BLL.Services.ProfileService;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.UploadService;
using Cocorra.DAL.DTOS.ProfileDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class ProfileServiceTests
{
    private readonly Mock<UserManager<ApplicationUser>> _userManagerMock = TestIdentityHelper.CreateMockUserManager();
    private readonly Mock<IFriendRepository> _friendRepoMock = new();
    private readonly Mock<IUploadImage> _uploadImageMock = new();
    private readonly ProfileService _service;

    public ProfileServiceTests()
    {
        _service = new ProfileService(
            _userManagerMock.Object,
            _friendRepoMock.Object,
            _uploadImageMock.Object
        );
    }

    [Fact]
    public async Task GetMyProfileAsync_UserNotFound_ReturnsNotFound()
    {
        var userId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.GetMyProfileAsync(userId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal("User not found.", result.Message);
    }

    [Fact]
    public async Task GetMyProfileAsync_UserFound_ReturnsProfileDto()
    {
        var userId = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = userId,
            FirstName = "John",
            LastName = "Doe",
            Email = "john@cocorra.com",
            Bio = "Hello world",
            Age = 25,
            MBTI = "INTJ",
            ProfilePicturePath = "https://cdn.cocorra.com/pic.jpg"
        };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);

        var result = await _service.GetMyProfileAsync(userId);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Data);
        Assert.Equal(userId, result.Data.Id);
        Assert.Equal("John", result.Data.FirstName);
        Assert.Equal("INTJ", result.Data.MBTI);
    }

    [Theory]
    [InlineData("2000-02-29")]
    [InlineData(null)]
    public async Task GetMyProfileAsync_TellsHerTheBirthDateThatIsStored(string? stored)
    {
        var birthDate = stored == null
            ? (DateOnly?)null
            : DateOnly.Parse(stored, CultureInfo.InvariantCulture);
        var user = new ApplicationUser { Id = Guid.NewGuid(), Email = "u@cocorra.com", BirthDate = birthDate };
        _userManagerMock.Setup(m => m.FindByIdAsync(user.Id.ToString())).ReturnsAsync(user);

        var result = await _service.GetMyProfileAsync(user.Id);

        Assert.Equal(birthDate, result.Data!.BirthDate);
    }

    [Theory]
    [InlineData(FriendRequestStatus.Accepted)]
    [InlineData(FriendRequestStatus.Pending)]
    [InlineData(null)]
    public async Task GetUserProfileAsync_NeverTellsTheBirthDateOfAnotherUser(FriendRequestStatus? status)
    {
        var currentUserId = Guid.NewGuid();
        var other = new ApplicationUser { Id = Guid.NewGuid(), BirthDate = new DateOnly(1998, 11, 23) };
        var friendship = status is { } known
            ? new FriendRequest { SenderId = currentUserId, ReceiverId = other.Id, Status = known }
            : null;
        _userManagerMock.Setup(m => m.FindByIdAsync(other.Id.ToString())).ReturnsAsync(other);
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, other.Id)).ReturnsAsync(friendship);

        var result = await _service.GetUserProfileAsync(currentUserId, other.Id);

        Assert.True(result.Succeeded);
        var answer = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("birth", answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1998-11-23", answer);
    }

    [Fact]
    public async Task GetUserProfileAsync_SelfRequested_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var result = await _service.GetUserProfileAsync(userId, userId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains("Use the 'My Profile' endpoint", result.Message);
    }

    [Fact]
    public async Task GetUserProfileAsync_TargetNotFound_ReturnsNotFound()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.GetUserProfileAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task GetUserProfileAsync_TargetFoundAndFriends_ReturnsDtoWithIsFriendTrue()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var targetUser = new ApplicationUser
        {
            Id = targetUserId,
            FirstName = "Sarah",
            LastName = "Connor",
            Bio = "Rebel",
            Age = 30,
            MBTI = "ENTJ"
        };
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);

        var friendship = new FriendRequest
        {
            SenderId = currentUserId,
            ReceiverId = targetUserId,
            Status = FriendRequestStatus.Accepted
        };
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync(friendship);

        var result = await _service.GetUserProfileAsync(currentUserId, targetUserId);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Data);
        Assert.Equal("Sarah Connor", result.Data.FullName);
        Assert.True(result.Data.IsFriend);
    }

    [Fact]
    public async Task UpdateProfileAsync_UserNotFound_ReturnsNotFound()
    {
        var userId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.UpdateProfileAsync(userId, new UpdateProfileDto());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task UpdateProfileAsync_ValidUser_UpdatesFieldsAndReturnsDto()
    {
        var userId = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = userId,
            FirstName = "OldFirst",
            LastName = "OldLast",
            Bio = "OldBio",
            Age = 20,
            MBTI = "INTP",
            Email = "u@cocorra.com"
        };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        var dto = new UpdateProfileDto
        {
            FirstName = "NewFirst",
            LastName = "NewLast",
            Bio = "NewBio",
            Age = 22
        };

        var result = await _service.UpdateProfileAsync(userId, dto);

        Assert.True(result.Succeeded);
        Assert.Equal("NewFirst", user.FirstName);
        Assert.Equal("NewLast", user.LastName);
        Assert.Equal("NewBio", user.Bio);
        Assert.Equal(22, user.Age);
        _userManagerMock.Verify(m => m.UpdateAsync(user), Times.Once);
    }

    [Fact]
    public async Task UpdateProfileAsync_UserWithBirthDate_KeepsTheAgeOfTheBirthDate()
    {
        var userId = Guid.NewGuid();
        var birthDate = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-30).AddMonths(-6);
        var user = new ApplicationUser
        {
            Id = userId,
            Age = 29,
            BirthDate = birthDate,
            Email = "u@cocorra.com"
        };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        var result = await _service.UpdateProfileAsync(
            userId,
            new UpdateProfileDto { FirstName = "Sara", LastName = "Ali", Age = 55 });

        Assert.Equal(30, user.Age);
        Assert.Equal(30, result.Data!.Age);
        Assert.Equal(birthDate, user.BirthDate);
        Assert.Equal(birthDate, result.Data.BirthDate);
    }

    [Fact]
    public async Task UploadProfilePictureAsync_NullOrEmptyFile_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var user = new ApplicationUser { Id = userId };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _uploadImageMock.Setup(u => u.SaveImageAsync(null!, "Profiles")).ReturnsAsync("Error:NoFile");

        var result = await _service.UploadProfilePictureAsync(userId, null!);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task UploadProfilePictureAsync_UploadFails_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(100);

        var user = new ApplicationUser { Id = userId };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _uploadImageMock.Setup(u => u.SaveImageAsync(fileMock.Object, "Profiles"))
            .ReturnsAsync("Error:InvalidExtension");

        var result = await _service.UploadProfilePictureAsync(userId, fileMock.Object);

        Assert.False(result.Succeeded);
        Assert.Equal("Error:InvalidExtension", result.Message);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task UploadProfilePictureAsync_SuccessfulUpload_DeletesOldImageAndUpdatesUser()
    {
        var userId = Guid.NewGuid();
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(100);

        var oldImagePath = "https://cdn.cocorra.com/old.jpg";
        var newImagePath = "https://cdn.cocorra.com/new.jpg";
        var user = new ApplicationUser { Id = userId, ProfilePicturePath = oldImagePath };

        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _uploadImageMock.Setup(u => u.SaveImageAsync(fileMock.Object, "Profiles")).ReturnsAsync(newImagePath);
        _userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        var result = await _service.UploadProfilePictureAsync(userId, fileMock.Object);

        Assert.True(result.Succeeded);
        Assert.Equal(newImagePath, result.Data);
        Assert.Equal(newImagePath, user.ProfilePicturePath);
        _uploadImageMock.Verify(u => u.DeleteImage(oldImagePath), Times.Once);
        _userManagerMock.Verify(m => m.UpdateAsync(user), Times.Once);
    }

    public static IEnumerable<object[]> ValidAvatarPresets()
    {
        yield return new object[] { "avatar1_key" };
        yield return new object[] { "avatar_1.png" };
        yield return new object[] { "avatar-2.jpg" };
        yield return new object[] { "A_9.jpeg" };
        yield return new object[] { "icon-1.webp" };
        yield return new object[] { "badge_0.svg" };
        yield return new object[] { "avatar_1.PNG" };
        yield return new object[] { "a" };
        yield return new object[] { "1" };
        yield return new object[] { new string('a', 100) };
        yield return new object[] { new string('a', 96) + ".png" };
    }

    public static IEnumerable<object?[]> InvalidAvatarPresets()
    {
        yield return new object?[] { null };
        yield return new object?[] { "" };
        yield return new object?[] { "   " };
        yield return new object?[] { " avatar_1.png" };
        yield return new object?[] { "avatar_1.png " };
        yield return new object?[] { "avatar 1.png" };
        yield return new object?[] { new string('a', 101) };
        yield return new object?[] { new string('a', 97) + ".png" };
        yield return new object?[] { "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/victim.jpg" };
        yield return new object?[] { "https://evil.example/avatar.png" };
        yield return new object?[] { "Uploads/img/Profiles/x.jpg" };
        yield return new object?[] { "Uploads\\img\\Profiles\\x.jpg" };
        yield return new object?[] { "a\\b" };
        yield return new object?[] { ".." };
        yield return new object?[] { "../x.png" };
        yield return new object?[] { "/etc/passwd" };
        yield return new object?[] { "/Uploads/img/Profiles/x.jpg" };
        yield return new object?[] { "C:\\Windows\\win.ini" };
        yield return new object?[] { "a%2Fb" };
        yield return new object?[] { "..%2Fx.png" };
        yield return new object?[] { "avatar_1\n" };
        yield return new object?[] { "avatar_1.png\n" };
        yield return new object?[] { "avatar_1.png\r\n" };
        yield return new object?[] { "صورة" };
        yield return new object?[] { "avatar_صورة.png" };
        yield return new object?[] { "١٢٣" };
        yield return new object?[] { "a.png.exe" };
        yield return new object?[] { "a.png.png" };
        yield return new object?[] { ".png" };
        yield return new object?[] { "_avatar" };
        yield return new object?[] { "-avatar" };
        yield return new object?[] { "avatar.gif" };
        yield return new object?[] { "avatar." };
    }

    [Theory]
    [MemberData(nameof(ValidAvatarPresets))]
    public async Task UpdateAvatarPresetAsync_ValidPreset_UpdatesUserWithoutDeletingOldPicture(string preset)
    {
        var userId = Guid.NewGuid();
        var oldPicture = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/old.jpg";
        var user = new ApplicationUser { Id = userId, ProfilePicturePath = oldPicture };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        _userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        var result = await _service.UpdateAvatarPresetAsync(userId, new UpdateAvatarPresetDto { AvatarPresetKey = preset });

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(preset, result.Data);
        Assert.Equal(preset, user.ProfilePicturePath);
        _userManagerMock.Verify(m => m.UpdateAsync(user), Times.Once);
        _uploadImageMock.Verify(u => u.DeleteImage(It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(InvalidAvatarPresets))]
    public async Task UpdateAvatarPresetAsync_InvalidPreset_ReturnsBadRequestAndLeavesOldPictureUntouched(string? preset)
    {
        var userId = Guid.NewGuid();
        var oldPicture = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/own-old.jpg";
        var user = new ApplicationUser { Id = userId, ProfilePicturePath = oldPicture };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);

        var result = await _service.UpdateAvatarPresetAsync(userId, new UpdateAvatarPresetDto { AvatarPresetKey = preset! });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Equal(oldPicture, user.ProfilePicturePath);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
        _uploadImageMock.Verify(u => u.DeleteImage(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAvatarPresetAsync_NullDto_ReturnsBadRequestAndLeavesOldPictureUntouched()
    {
        var userId = Guid.NewGuid();
        var oldPicture = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/own-old.jpg";
        var user = new ApplicationUser { Id = userId, ProfilePicturePath = oldPicture };
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);

        var result = await _service.UpdateAvatarPresetAsync(userId, null!);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(oldPicture, user.ProfilePicturePath);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAvatarPresetAsync_UserNotFound_ReturnsNotFound()
    {
        var userId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.UpdateAvatarPresetAsync(userId, new UpdateAvatarPresetDto { AvatarPresetKey = "avatar_1.png" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAvatarPresetAsync_RefusedVictimUrlThenUpload_DeletesOnlyOwnOldPicture()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"cocorra-profile-attack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var envMock = new Mock<IWebHostEnvironment>();
            envMock.Setup(e => e.WebRootPath).Returns(tempRoot);
            var s3Mock = new Mock<IAmazonS3>();
            s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PutObjectResponse());
            s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeleteObjectResponse());

            var settings = new MinioSettings
            {
                BucketName = "cocorra-bucket",
                PublicUrl = "https://s3.cocorra.com"
            };
            var realUploadImage = new UploadImage(
                envMock.Object,
                s3Mock.Object,
                Options.Create(settings),
                NullLogger<UploadImage>.Instance);
            var profileService = new ProfileService(
                _userManagerMock.Object,
                _friendRepoMock.Object,
                realUploadImage);

            var userId = Guid.NewGuid();
            var ownOldUrl = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/own-old.jpg";
            var victimUrl = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/victim.jpg";
            var user = new ApplicationUser { Id = userId, ProfilePicturePath = ownOldUrl };
            _userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
            _userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

            var presetResult = await profileService.UpdateAvatarPresetAsync(
                userId,
                new UpdateAvatarPresetDto { AvatarPresetKey = victimUrl });

            Assert.False(presetResult.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, presetResult.StatusCode);
            Assert.Equal(ownOldUrl, user.ProfilePicturePath);
            s3Mock.Verify(
                s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);

            var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
            var fileMock = new Mock<IFormFile>();
            fileMock.Setup(f => f.FileName).Returns("replacement.jpg");
            fileMock.Setup(f => f.ContentType).Returns("image/jpeg");
            fileMock.Setup(f => f.Length).Returns(jpegBytes.Length);
            fileMock.Setup(f => f.OpenReadStream()).Returns(() => new MemoryStream(jpegBytes));
            fileMock.Setup(f => f.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Returns((Stream target, CancellationToken ct) => new MemoryStream(jpegBytes).CopyToAsync(target, ct));

            var uploadResult = await profileService.UploadProfilePictureAsync(userId, fileMock.Object);

            Assert.True(uploadResult.Succeeded);
            Assert.Equal(HttpStatusCode.OK, uploadResult.StatusCode);
            Assert.StartsWith("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/", user.ProfilePicturePath);
            Assert.NotEqual(ownOldUrl, user.ProfilePicturePath);

            s3Mock.Verify(s => s.DeleteObjectAsync(
                It.Is<DeleteObjectRequest>(r =>
                    r.BucketName == "cocorra-bucket" &&
                    r.Key == "Uploads/img/Profiles/own-old.jpg"),
                It.IsAny<CancellationToken>()), Times.Once);
            s3Mock.Verify(s => s.DeleteObjectAsync(
                It.IsAny<DeleteObjectRequest>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
