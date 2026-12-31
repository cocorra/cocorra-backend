using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Amazon.S3;
using Amazon.S3.Model;
using Cocorra.BLL.Services.Storage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Cocorra.BLL.Services.Upload
{
    public class UploadImage : IUploadImage
    {
        private readonly IWebHostEnvironment _env;
        private readonly IAmazonS3 _s3Client;
        private readonly Cocorra.BLL.Services.UploadService.MinioSettings _settings;
        private readonly ILogger<UploadImage> _logger;
        private static readonly char[] AuthorityTerminators = { '/', '\\', '?', '#' };
        private static readonly char[] PathTerminators = { '?', '#' };
        private readonly string[] _allowedExtensions = { ".jpg", ".jpeg", ".png" };
        private const long _maxFileSize = 5 * 1024 * 1024;

        public UploadImage(IWebHostEnvironment env, IAmazonS3 s3Client, IOptions<Cocorra.BLL.Services.UploadService.MinioSettings> settings, ILogger<UploadImage> logger)
        {
            _env = env;
            _s3Client = s3Client;
            _settings = settings.Value;
            _logger = logger;
        }

        public async Task<string> SaveImageAsync(IFormFile imageFile, string subFolder = "Profiles")
        {
            var result = await UploadAsync(imageFile, subFolder);
            return result.StartsWith("Error") ? result : $"{_settings.PublicUrl}/{_settings.BucketName}/{result}";
        }

        public Task<string> SavePrivateImageAsync(IFormFile imageFile, string subFolder) =>
            UploadAsync(imageFile, subFolder);

        // Returns the object key, or an "Error:..." marker.
        private async Task<string> UploadAsync(IFormFile imageFile, string subFolder)
        {
            try
            {
                if (imageFile == null || imageFile.Length == 0) return "Error:NoFile";
                if (imageFile.Length > _maxFileSize) return "Error:FileTooLarge";

                string extension = Path.GetExtension(imageFile.FileName).ToLower();
                if (!_allowedExtensions.Contains(extension)) return "Error:InvalidExtension";

                var validTypes = new[] { "image/jpeg", "image/png", "image/gif", "image/jpg", "image/webp" };
                if (!validTypes.Contains(imageFile.ContentType.ToLower()) && !imageFile.ContentType.StartsWith("image/"))
                {
                    return $"Error:InvalidFileType - Received: {imageFile.ContentType}";
                }

                if (!IsValidImageSignature(imageFile)) return "Error:FakeImage";

                string fileName = Guid.NewGuid().ToString() + extension;
                string cleanSubFolder = (subFolder ?? "Profiles").Replace("\\", "/").Trim('/');
                var objectKey = cleanSubFolder.StartsWith("Uploads/", StringComparison.OrdinalIgnoreCase)
                    ? $"{cleanSubFolder}/{fileName}"
                    : $"Uploads/img/{cleanSubFolder}/{fileName}";

                using var newMemoryStream = new MemoryStream();
                await imageFile.CopyToAsync(newMemoryStream);
                newMemoryStream.Position = 0; // Reset position before upload

                var putRequest = new PutObjectRequest
                {
                    BucketName = _settings.BucketName,
                    Key = objectKey,
                    InputStream = newMemoryStream,
                    ContentType = imageFile.ContentType
                };

                await _s3Client.PutObjectAsync(putRequest);

                return objectKey;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[MinIO Image Upload Error] Failed uploading to Endpoint '{Endpoint}', Bucket '{Bucket}'",
                    _settings.Endpoint, _settings.BucketName);
                return "Error:ServerException";
            }
        }

        public void DeleteImage(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return;

            var trimmedPath = imagePath.Trim();
            if (StorageObjectKey.IsAbsoluteUrl(trimmedPath))
            {
                var urlKey = ResolveAbsoluteUrlImageKey(trimmedPath);
                if (urlKey != null) TryDeleteFromBucket(urlKey);
                return;
            }

            var relativeKey = ResolveRelativeImageKey(trimmedPath);
            if (relativeKey == null) return;

            TryDeleteFromBucket(relativeKey);
            TryDeleteFromWebRoot(relativeKey);
        }

        private string? ResolveAbsoluteUrlImageKey(string absoluteUrl)
        {
            if (HasUnsafeUrlPath(absoluteUrl)) return null;
            return NormalizeAllowedImageKey(StorageObjectKey.From(absoluteUrl, _settings.BucketName));
        }

        private string? ResolveRelativeImageKey(string relativePath)
        {
            if (IsRootedOrColonPath(relativePath)) return null;
            return NormalizeAllowedImageKey(StorageObjectKey.From(relativePath, _settings.BucketName));
        }

        private static string? NormalizeAllowedImageKey(string? rawKey)
        {
            if (rawKey == null) return null;

            var normalizedKey = rawKey.Replace('\\', '/');
            return IsAllowedImageObjectKey(normalizedKey) ? normalizedKey : null;
        }

        private static bool IsRootedOrColonPath(string path) =>
            path[0] == '/' || path[0] == '\\' || path.Contains(':');

        private static bool HasUnsafeUrlPath(string absoluteUrl)
        {
            var schemeEnd = absoluteUrl.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return true;

            var pathStart = absoluteUrl.IndexOfAny(AuthorityTerminators, schemeEnd + 3);
            if (pathStart < 0 || absoluteUrl[pathStart] is '?' or '#') return false;

            var pathEnd = absoluteUrl.IndexOfAny(PathTerminators, pathStart);
            var rawPath = pathEnd >= 0 ? absoluteUrl[pathStart..pathEnd] : absoluteUrl[pathStart..];
            var unescapedPath = Uri.UnescapeDataString(rawPath);

            if (unescapedPath.Contains('\\')) return true;

            foreach (var segment in unescapedPath.Split('/'))
            {
                if (segment == "." || segment == "..") return true;
            }

            return false;
        }

        private static bool IsAllowedImageObjectKey(string normalizedKey)
        {
            var segments = normalizedKey.Split('/');
            if (segments.Length < 4) return false;

            if (!segments[0].Equals("Uploads", StringComparison.OrdinalIgnoreCase)) return false;

            if (!segments[1].Equals("img", StringComparison.OrdinalIgnoreCase) &&
                !segments[1].Equals("Images", StringComparison.OrdinalIgnoreCase))
                return false;

            for (var i = 2; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (string.IsNullOrWhiteSpace(segment) || segment == "." || segment == "..")
                    return false;
            }

            return true;
        }

        private void TryDeleteFromBucket(string objectKey)
        {
            try
            {
                var deleteRequest = new DeleteObjectRequest
                {
                    BucketName = _settings.BucketName,
                    Key = objectKey
                };

                _s3Client.DeleteObjectAsync(deleteRequest).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to delete image '{ObjectKey}' from bucket '{Bucket}'.",
                    objectKey,
                    _settings.BucketName);
            }
        }

        private void TryDeleteFromWebRoot(string objectKey)
        {
            try
            {
                var contentPath = string.IsNullOrWhiteSpace(_env.WebRootPath)
                    ? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot")
                    : _env.WebRootPath;

                var fullRoot = Path.GetFullPath(contentPath);
                var rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;

                var candidatePath = Path.GetFullPath(
                    Path.Combine(fullRoot, objectKey.Replace('/', Path.DirectorySeparatorChar)));
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (candidatePath.StartsWith(rootWithSeparator, comparison) && File.Exists(candidatePath))
                    File.Delete(candidatePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete legacy local image '{ObjectKey}'.", objectKey);
            }
        }

        private bool IsValidImageSignature(IFormFile file)
        {
            try
            {
                using (var stream = file.OpenReadStream())
                {
                    var signatures = new List<byte[]>
                    {
                        new byte[] { 0xFF, 0xD8, 0xFF }, // JPEG / JPG
                        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, // PNG
                        new byte[] { 0x47, 0x49, 0x46, 0x38 }, // GIF
                        new byte[] { 0x52, 0x49, 0x46, 0x46 } // WEBP (RIFF header)
                    };

                    byte[] headerBytes = new byte[8];
                    int bytesRead = stream.Read(headerBytes, 0, headerBytes.Length);
                    if (bytesRead < 4) return false;

                    stream.Position = 0;

                    return signatures.Any(signature =>
                        headerBytes.Take(signature.Length).SequenceEqual(signature));
                }
            }
            catch
            {
                return false;
            }
        }
    }
}