using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.UploadService;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class UploadServiceTests
{
    private readonly Mock<IWebHostEnvironment> _envMock = new();
    private readonly Mock<IAmazonS3> _s3Mock = new();
    private readonly MinioSettings _settings = new()
    {
        BucketName = "cocorra-bucket",
        PublicUrl = "https://s3.cocorra.com"
    };

    private UploadImage CreateImageService()
    {
        return new UploadImage(_envMock.Object, _s3Mock.Object, Options.Create(_settings), NullLogger<UploadImage>.Instance);
    }

    private UploadVoice CreateVoiceService()
    {
        return new UploadVoice(_envMock.Object, _s3Mock.Object, Options.Create(_settings), NullLogger<UploadVoice>.Instance);
    }

    private static IFormFile CreateMockFormFile(string fileName, string contentType, byte[] content)
    {
        var stream = new MemoryStream(content);
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.FileName).Returns(fileName);
        fileMock.Setup(f => f.ContentType).Returns(contentType);
        fileMock.Setup(f => f.Length).Returns(content.Length);
        fileMock.Setup(f => f.OpenReadStream()).Returns(() => new MemoryStream(content));
        fileMock.Setup(f => f.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns((Stream target, CancellationToken ct) => stream.CopyToAsync(target, ct));
        return fileMock.Object;
    }

    // =========================================================================
    // UploadImage Tests
    // =========================================================================

    [Fact]
    public async Task UploadImage_NullOrEmptyFile_ReturnsErrorNoFile()
    {
        var service = CreateImageService();
        var result = await service.SaveImageAsync(null!);
        Assert.Equal("Error:NoFile", result);

        var emptyMock = new Mock<IFormFile>();
        emptyMock.Setup(f => f.Length).Returns(0);
        var result2 = await service.SaveImageAsync(emptyMock.Object);
        Assert.Equal("Error:NoFile", result2);
    }

    [Fact]
    public async Task UploadImage_FileTooLarge_ReturnsErrorFileTooLarge()
    {
        var service = CreateImageService();
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(6 * 1024 * 1024); // 6MB > 5MB

        var result = await service.SaveImageAsync(fileMock.Object);
        Assert.Equal("Error:FileTooLarge", result);
    }

    [Fact]
    public async Task UploadImage_InvalidExtension_ReturnsErrorInvalidExtension()
    {
        var service = CreateImageService();
        var file = CreateMockFormFile("test.exe", "image/png", new byte[] { 1, 2, 3 });

        var result = await service.SaveImageAsync(file);
        Assert.Equal("Error:InvalidExtension", result);
    }

    [Fact]
    public async Task UploadImage_FakeImageSignature_ReturnsErrorFakeImage()
    {
        var service = CreateImageService();
        var fakeBytes = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var file = CreateMockFormFile("avatar.png", "image/png", fakeBytes);

        var result = await service.SaveImageAsync(file);
        Assert.Equal("Error:FakeImage", result);
    }

    [Fact]
    public async Task UploadImage_ValidJpeg_UploadsToS3AndReturnsUrl()
    {
        var service = CreateImageService();
        // Valid JPEG header: FF D8 FF E0
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
        var file = CreateMockFormFile("avatar.jpg", "image/jpeg", jpegBytes);

        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ReturnsAsync(new PutObjectResponse());

        var result = await service.SaveImageAsync(file, "Avatars");

        Assert.StartsWith("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Avatars/", result);
        _s3Mock.Verify(s => s.PutObjectAsync(It.Is<PutObjectRequest>(r =>
            r.BucketName == "cocorra-bucket" &&
            r.ContentType == "image/jpeg" &&
            r.Key.StartsWith("Uploads/img/Avatars/")), default), Times.Once);
    }

    [Fact]
    public void DeleteImage_RemoteHttpUrl_DeletesFromS3()
    {
        var service = CreateImageService();
        var url = "https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/sample.jpg";

        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), default))
            .ReturnsAsync(new DeleteObjectResponse());

        service.DeleteImage(url);

        _s3Mock.Verify(s => s.DeleteObjectAsync(It.Is<DeleteObjectRequest>(r =>
            r.BucketName == "cocorra-bucket" &&
            r.Key == "Uploads/img/Profiles/sample.jpg"), default), Times.Once);
    }

    // =========================================================================
    // UploadVoice Tests
    // =========================================================================

    [Fact]
    public async Task UploadVoice_NullOrEmptyFile_ReturnsErrorNoFile()
    {
        var service = CreateVoiceService();
        var result = await service.SaveVoice(null!);
        Assert.Equal("Error:NoFile", result);

        var emptyMock = new Mock<IFormFile>();
        emptyMock.Setup(f => f.Length).Returns(0);
        var result2 = await service.SaveVoice(emptyMock.Object);
        Assert.Equal("Error:NoFile", result2);
    }

    [Fact]
    public async Task UploadVoice_FileTooLarge_ReturnsErrorFileTooLarge()
    {
        var service = CreateVoiceService();
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(4 * 1024 * 1024); // 4MB > 3MB

        var result = await service.SaveVoice(fileMock.Object);
        Assert.Equal("Error:FileTooLarge", result);
    }

    [Fact]
    public async Task UploadVoice_InvalidExtension_ReturnsErrorInvalidExtension()
    {
        var service = CreateVoiceService();
        var file = CreateMockFormFile("voice.txt", "audio/mp3", new byte[] { 1, 2, 3 });

        var result = await service.SaveVoice(file);
        Assert.Equal("Error:InvalidExtension", result);
    }

    [Fact]
    public async Task UploadVoice_NonAudioContentType_ReturnsErrorInvalidFileType()
    {
        var service = CreateVoiceService();
        var file = CreateMockFormFile("voice.mp3", "application/octet-stream", new byte[] { 1, 2, 3 });

        var result = await service.SaveVoice(file);
        Assert.Equal("Error:InvalidFileType", result);
    }

    [Fact]
    public async Task UploadVoice_FakeSignature_ReturnsErrorFakeVoice()
    {
        var service = CreateVoiceService();
        var fakeBytes = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00 };
        var file = CreateMockFormFile("voice.mp3", "audio/mpeg", fakeBytes);

        var result = await service.SaveVoice(file);
        Assert.Equal("Error:FakeVoice", result);
    }

    [Fact]
    public async Task UploadVoice_ValidMp3_UploadsToS3AndReturnsTheObjectKey()
    {
        var service = CreateVoiceService();
        // ID3 header for MP3: 0x49, 0x44, 0x33
        var mp3Bytes = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var file = CreateMockFormFile("voice.mp3", "audio/mpeg", mp3Bytes);

        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ReturnsAsync(new PutObjectResponse());

        var result = await service.SaveVoice(file);

        // A bare key, not a URL: voices are private and read through presigned URLs.
        Assert.Matches(@"^Uploads/Voices/[0-9a-f-]{36}\.mp3$", result);
        _s3Mock.Verify(s => s.PutObjectAsync(It.Is<PutObjectRequest>(r =>
            r.BucketName == "cocorra-bucket" &&
            r.ContentType == "audio/mpeg" &&
            r.Key.StartsWith("Uploads/Voices/")), default), Times.Once);
    }

    [Fact]
    public async Task SavePrivateImage_ReturnsTheObjectKey_NotAUrl()
    {
        var service = CreateImageService();
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var file = CreateMockFormFile("shot.png", "image/png", pngBytes);
        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ReturnsAsync(new PutObjectResponse());

        var result = await service.SavePrivateImageAsync(file, "Support");

        Assert.Matches(@"^Uploads/img/Support/[0-9a-f-]{36}\.png$", result);
        _s3Mock.Verify(s => s.PutObjectAsync(It.Is<PutObjectRequest>(r => r.Key == result), default), Times.Once);
    }

    [Fact]
    public async Task SavePrivateImage_InvalidFile_ReturnsTheErrorMarker()
    {
        var result = await CreateImageService().SavePrivateImageAsync(null!, "Support");
        Assert.Equal("Error:NoFile", result);
    }

    [Theory]
    [InlineData("Uploads/img/Support/s.png")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Support/s.png")]
    public void DeleteImage_AcceptsKeyOrFullUrl(string stored)
    {
        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), default))
            .ReturnsAsync(new DeleteObjectResponse());

        CreateImageService().DeleteImage(stored);

        _s3Mock.Verify(s => s.DeleteObjectAsync(It.Is<DeleteObjectRequest>(r =>
            r.BucketName == "cocorra-bucket" &&
            r.Key == "Uploads/img/Support/s.png"), default), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("avatar1_key")]
    [InlineData("avatar_1.png")]
    [InlineData("Uploads/img/Profiles/.")]
    [InlineData("Uploads/img/Profiles/..")]
    [InlineData("Uploads/img/./Profiles/x.jpg")]
    [InlineData("Uploads/img/../Voices/v.m4a")]
    [InlineData("Uploads/img/Profiles/../../Html/confirmEmail.html")]
    [InlineData("Uploads\\img\\Profiles\\..\\..\\Html\\confirmEmail.html")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/%2e%2e/Other/x.jpg")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/%2e%2e/%2e%2e/Voices/v.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/%2e%2e%2f%2e%2e%2fVoices%2fv.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/%2e%2e%5c%2e%2e%5cVoices%5cv.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/..%5C..%5CVoices%5Cv.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/a%5Cb.jpg")]
    [InlineData("Uploads/Voices/v.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/Voices/v.m4a")]
    [InlineData("Html/confirmEmail.html")]
    [InlineData("System/388f7e03b835e6ca1f7c156816047a360bf18efe.png")]
    [InlineData("/Uploads/img/Profiles/x.jpg")]
    [InlineData("/Uploads/img/Support/s.png")]
    [InlineData("\\Uploads\\img\\Profiles\\x.jpg")]
    [InlineData("C:\\Uploads\\img\\Profiles\\x.jpg")]
    [InlineData("C:Uploads/img/Profiles/x.jpg")]
    [InlineData("file:///Uploads/img/Profiles/x.jpg")]
    [InlineData("../wwwroot-sibling/secret.png")]
    [InlineData("Uploads/img/../../../wwwroot-sibling/secret.png")]
    [InlineData("Uploads/img/../../../wwwroot-sibling/Uploads/img/Profiles/secret.png")]
    [InlineData("Uploads/img/x.jpg")]
    [InlineData("Uploads/img//Profiles/x.jpg")]
    [InlineData("Uploads/img/Profiles/")]
    [InlineData("https://s3.cocorra.com/other-bucket/Uploads/img/Profiles/x.jpg")]
    [InlineData("Error:ServerException")]
    public void DeleteImage_DisallowedPath_DeletesNothingInBucketOrOnDisk(string? stored)
    {
        using var temp = new TempWebRootScope();
        var protectedFiles = new[]
        {
            temp.CreateWebRootFile("avatar1_key"),
            temp.CreateWebRootFile("avatar_1.png"),
            temp.CreateWebRootFile("Html/confirmEmail.html"),
            temp.CreateWebRootFile("System/388f7e03b835e6ca1f7c156816047a360bf18efe.png"),
            temp.CreateWebRootFile("Uploads/Voices/v.m4a"),
            temp.CreateWebRootFile("Uploads/img/x.jpg"),
            temp.CreateWebRootFile("Uploads/img/Profiles/x.jpg"),
            temp.CreateWebRootFile("Uploads/img/Support/s.png"),
            temp.CreateWebRootFile("Uploads/img/Other/x.jpg"),
            temp.CreateSiblingFile("secret.png"),
            temp.CreateSiblingFile("Uploads/img/Profiles/secret.png")
        };

        _envMock.Setup(e => e.WebRootPath).Returns(temp.WebRoot);

        CreateImageService().DeleteImage(stored);

        _s3Mock.Verify(
            s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        foreach (var file in protectedFiles)
        {
            Assert.True(File.Exists(file), $"Expected protected file to remain untouched: {file}");
        }
    }

    [Fact]
    public void DeleteImage_RootedAbsolutePathOnDisk_DeletesNothingInBucketOrOnDisk()
    {
        using var temp = new TempWebRootScope();
        var outsideFile = temp.CreateSiblingFile("rooted-target.png");
        _envMock.Setup(e => e.WebRootPath).Returns(temp.WebRoot);

        CreateImageService().DeleteImage(outsideFile);

        _s3Mock.Verify(
            s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.True(File.Exists(outsideFile));
    }

    [Theory]
    [InlineData("Uploads/img/Support/s.png", "Uploads/img/Support/s.png")]
    [InlineData("Uploads/img/Profiles/nested/pic.jpg", "Uploads/img/Profiles/nested/pic.jpg")]
    [InlineData("Uploads/Images/Profiles/legacy.jpg", "Uploads/Images/Profiles/legacy.jpg")]
    [InlineData("Uploads\\Images\\Profiles\\legacy.jpg", "Uploads/Images/Profiles/legacy.jpg")]
    [InlineData("uploads/images/Profiles/legacy.jpg", "uploads/images/Profiles/legacy.jpg")]
    public void DeleteImage_ValidRelativeAndLegacyPaths_DeletesFromBucketAndWebRoot(string stored, string expectedKey)
    {
        using var temp = new TempWebRootScope();
        var localFile = temp.CreateWebRootFile(expectedKey);
        _envMock.Setup(e => e.WebRootPath).Returns(temp.WebRoot);
        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        CreateImageService().DeleteImage(stored);

        _s3Mock.Verify(s => s.DeleteObjectAsync(
            It.Is<DeleteObjectRequest>(r =>
                r.BucketName == "cocorra-bucket" &&
                r.Key == expectedKey),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(File.Exists(localFile));
    }

    [Fact]
    public void DeleteImage_ValidFullUrl_DeletesFromBucketWithoutTouchingDisk()
    {
        using var temp = new TempWebRootScope();
        var localFile = temp.CreateWebRootFile("Uploads/img/Profiles/pic.jpg");
        _envMock.Setup(e => e.WebRootPath).Returns(temp.WebRoot);
        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        CreateImageService().DeleteImage("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/pic.jpg");

        _s3Mock.Verify(s => s.DeleteObjectAsync(
            It.Is<DeleteObjectRequest>(r =>
                r.BucketName == "cocorra-bucket" &&
                r.Key == "Uploads/img/Profiles/pic.jpg"),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(File.Exists(localFile));
    }

    [Theory]
    [InlineData("Uploads/Voices/v.m4a")]
    [InlineData("https://s3.cocorra.com/cocorra-bucket/Uploads/Voices/v.m4a")]
    public async Task DeleteVoice_AcceptsKeyOrFullUrl(string stored)
    {
        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        await CreateVoiceService().DeleteVoiceAsync(stored, null, "Test");

        _s3Mock.Verify(s => s.DeleteObjectAsync(It.Is<DeleteObjectRequest>(r =>
            r.Key == "Uploads/Voices/v.m4a"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Error:ServerException")]
    [InlineData("https://s3.cocorra.com/another-bucket/Uploads/Voices/v.m4a")]
    public async Task DeleteVoice_NothingInOurBucket_DeletesNothing(string stored)
    {
        await CreateVoiceService().DeleteVoiceAsync(stored, null, "Test");

        _s3Mock.Verify(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteVoice_RemoteHttpUrl_DeletesFromS3()
    {
        var service = CreateVoiceService();
        var url = "https://s3.cocorra.com/cocorra-bucket/Uploads/Voices/sample.mp3";

        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        await service.DeleteVoiceAsync(url, null, "Test");

        _s3Mock.Verify(s => s.DeleteObjectAsync(It.Is<DeleteObjectRequest>(r =>
            r.BucketName == "cocorra-bucket" &&
            r.Key == "Uploads/Voices/sample.mp3"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UploadImage_S3ThrowsException_ReturnsErrorServerException()
    {
        var service = CreateImageService();
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
        var file = CreateMockFormFile("avatar.jpg", "image/jpeg", jpegBytes);

        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ThrowsAsync(new AmazonS3Exception("Connection refused / MinIO unreachable"));

        var result = await service.SaveImageAsync(file);

        Assert.Equal("Error:ServerException", result);
    }

    [Fact]
    public async Task UploadVoice_S3ThrowsException_ReturnsErrorServerException()
    {
        var service = CreateVoiceService();
        var mp3Bytes = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var file = CreateMockFormFile("voice.mp3", "audio/mpeg", mp3Bytes);

        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ThrowsAsync(new AmazonS3Exception("Invalid credentials / MinIO rejected"));

        var result = await service.SaveVoice(file);

        Assert.Equal("Error:ServerException", result);
    }

    // =========================================================================
    // Payload signing
    // =========================================================================

    // REGRESSION GUARD. DisablePayloadSigning = true was once set on both uploads "for MinIO
    // performance"; over http://minio:9000 the SDK then throws "When DisablePayloadSigning is
    // true, the request must be sent over HTTPS" and every upload fails. Left unset, the SDK
    // sends a signed aws-chunked payload (STREAMING-AWS4-HMAC-SHA256-PAYLOAD), which works
    // over plain HTTP.
    [Fact]
    public async Task Uploads_DoNotDisablePayloadSigning()
    {
        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default))
            .ReturnsAsync(new PutObjectResponse());

        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
        await CreateImageService().SaveImageAsync(CreateMockFormFile("avatar.jpg", "image/jpeg", jpegBytes));

        var mp3Bytes = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        await CreateVoiceService().SaveVoice(CreateMockFormFile("voice.mp3", "audio/mpeg", mp3Bytes));

        _s3Mock.Verify(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), default), Times.Exactly(2));
        _s3Mock.Verify(s => s.PutObjectAsync(It.Is<PutObjectRequest>(r => r.DisablePayloadSigning == true), default), Times.Never);
    }

    private sealed class TempWebRootScope : IDisposable
    {
        private readonly string _root;
        private readonly string _siblingRoot;

        public string WebRoot { get; }

        public TempWebRootScope()
        {
            _root = Path.Combine(Path.GetTempPath(), $"cocorra-upload-tests-{Guid.NewGuid():N}");
            WebRoot = Path.Combine(_root, "wwwroot");
            _siblingRoot = Path.Combine(_root, "wwwroot-sibling");
            Directory.CreateDirectory(WebRoot);
            Directory.CreateDirectory(_siblingRoot);
        }

        public string CreateWebRootFile(string relativePath) => CreateFile(WebRoot, relativePath);

        public string CreateSiblingFile(string relativePath) => CreateFile(_siblingRoot, relativePath);

        private static string CreateFile(string baseDir, string relativePath)
        {
            var fullPath = Path.Combine(baseDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "test-content");
            return fullPath;
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
