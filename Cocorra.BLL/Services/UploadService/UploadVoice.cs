using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Amazon.S3;
using Amazon.S3.Model;
using Cocorra.BLL.Services.Storage;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Cocorra.BLL.Services.Upload
{
    public class UploadVoice : IUploadVoice
    {
        internal static readonly TimeSpan DefaultDeleteAttemptTimeout = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan DefaultDegradedAttemptTimeout = TimeSpan.FromMilliseconds(500);
        internal static readonly TimeSpan[] DefaultRetryDelays =
        {
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(600)
        };

        private readonly IWebHostEnvironment _env;
        private readonly IAmazonS3 _s3Client;
        private readonly Cocorra.BLL.Services.UploadService.MinioSettings _settings;
        private readonly ILogger<UploadVoice> _logger;
        private readonly string[] _allowedExtensions = { ".mp3", ".wav", ".m4a", ".ogg", ".aac" };
        private const long _maxFileSize = 3 * 1024 * 1024;
        private volatile bool _storageDegraded;

        internal TimeSpan DeleteAttemptTimeout { get; init; } = DefaultDeleteAttemptTimeout;
        internal TimeSpan DegradedAttemptTimeout { get; init; } = DefaultDegradedAttemptTimeout;
        internal TimeSpan[] RetryDelays { get; init; } = DefaultRetryDelays;

        public UploadVoice(IWebHostEnvironment env, IAmazonS3 s3Client, IOptions<Cocorra.BLL.Services.UploadService.MinioSettings> settings, ILogger<UploadVoice> logger)
        {
            _env = env;
            _s3Client = s3Client;
            _settings = settings.Value;
            _logger = logger;
        }

        public async Task<string> SaveVoice(IFormFile voiceFile)
        {
            try
            {
                if (voiceFile == null || voiceFile.Length == 0) return "Error:NoFile";
                if (voiceFile.Length > _maxFileSize) return "Error:FileTooLarge"; 

                string extension = Path.GetExtension(voiceFile.FileName).ToLower();
                if (!_allowedExtensions.Contains(extension)) return "Error:InvalidExtension"; 

                if (!voiceFile.ContentType.StartsWith("audio/")) return "Error:InvalidFileType";
                if (!IsValidVoiceSignature(voiceFile)) return "Error:FakeVoice";

                string fileName = Guid.NewGuid().ToString() + extension;
                var objectKey = $"Uploads/Voices/{fileName}";

                using var newMemoryStream = new MemoryStream();
                await voiceFile.CopyToAsync(newMemoryStream);
                newMemoryStream.Position = 0; // Reset position before upload

                var putRequest = new PutObjectRequest
                {
                    BucketName = _settings.BucketName,
                    Key = objectKey,
                    InputStream = newMemoryStream,
                    ContentType = voiceFile.ContentType
                };

                await _s3Client.PutObjectAsync(putRequest);

                // The key, not a URL: voices are private and only read through presigned URLs.
                return objectKey;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[MinIO Voice Upload Error] Failed uploading to Endpoint '{Endpoint}', Bucket '{Bucket}'",
                    _settings.Endpoint, _settings.BucketName);
                return "Error:ServerException";
            }
        }

        public async Task DeleteVoiceAsync(string? voicePath, Guid? userId, string reason)
        {
            if (string.IsNullOrWhiteSpace(voicePath)) return;

            var trimmedPath = voicePath.Trim();
            if (trimmedPath.StartsWith("Error", StringComparison.OrdinalIgnoreCase)) return;

            // Bare key (current) or full URL (legacy rows).
            var objectKey = StorageObjectKey.From(trimmedPath, _settings.BucketName);
            if (objectKey != null)
            {
                await DeleteFromObjectStorageAsync(objectKey, userId, reason);
            }
            else if (StorageObjectKey.IsAbsoluteUrl(trimmedPath))
            {
                _logger.LogError(
                    "Voice recording URL {VoiceUrl} could not be resolved to an object key; this log is the only remaining record of the unresolvable reference. Bucket={Bucket}, UserId={UserId}, Reason={Reason}, Attempts={Attempts}",
                    SanitizeUrlForLogging(trimmedPath),
                    _settings.BucketName,
                    userId,
                    reason,
                    0);
            }

            if (!StorageObjectKey.IsAbsoluteUrl(trimmedPath))
            {
                // Files saved under wwwroot before MinIO: try locally even when object storage failed.
                TryDeleteLegacyLocalFile(trimmedPath, userId, reason);
            }
        }

        private async Task DeleteFromObjectStorageAsync(string objectKey, Guid? userId, string reason)
        {
            var deleteRequest = new DeleteObjectRequest
            {
                BucketName = _settings.BucketName,
                Key = objectKey
            };

            // Degrade to a single short attempt after an exhausted deletion in this scope,
            // so bulk status transitions do not multiply outage timeouts across up to 200 users.
            var maxAttempts = _storageDegraded ? 1 : 1 + RetryDelays.Length;
            var attemptTimeout = _storageDegraded ? DegradedAttemptTimeout : DeleteAttemptTimeout;
            Exception? lastException = null;

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using var attemptCts = new CancellationTokenSource(attemptTimeout);
                    await _s3Client.DeleteObjectAsync(deleteRequest, attemptCts.Token);
                    _storageDegraded = false;
                    return;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    if (attempt < maxAttempts)
                    {
                        var delay = RetryDelays[attempt - 1];
                        _logger.LogWarning(
                            ex,
                            "Voice recording deletion attempt {Attempt} of {MaxAttempts} failed; retrying in {DelayMs} ms. ObjectKey={ObjectKey}, Bucket={Bucket}, UserId={UserId}, Reason={Reason}",
                            attempt,
                            maxAttempts,
                            (int)delay.TotalMilliseconds,
                            objectKey,
                            _settings.BucketName,
                            userId,
                            reason);

                        if (delay > TimeSpan.Zero)
                        {
                            await Task.Delay(delay);
                        }
                    }
                }
            }

            _storageDegraded = true;
            _logger.LogError(
                lastException,
                "Failed to delete voice recording after {Attempts} attempt(s); this log is the only remaining record of the orphaned object key. ObjectKey={ObjectKey}, Bucket={Bucket}, UserId={UserId}, Reason={Reason}",
                maxAttempts,
                objectKey,
                _settings.BucketName,
                userId,
                reason);
        }

        private void TryDeleteLegacyLocalFile(string relativeVoicePath, Guid? userId, string reason)
        {
            try
            {
                var contentPath = string.IsNullOrWhiteSpace(_env.WebRootPath)
                    ? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot")
                    : _env.WebRootPath;

                var normalized = relativeVoicePath
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .TrimStart(Path.DirectorySeparatorChar);

                if (normalized.Length == 0) return;

                var fullRoot = Path.GetFullPath(contentPath);
                var rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;

                var fullCandidate = Path.GetFullPath(Path.Combine(fullRoot, normalized));
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (!fullCandidate.StartsWith(rootWithSeparator, comparison)) return;

                if (File.Exists(fullCandidate))
                {
                    File.Delete(fullCandidate);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to delete legacy local voice recording. VoicePath={VoicePath}, UserId={UserId}, Reason={Reason}",
                    relativeVoicePath,
                    userId,
                    reason);
            }
        }

        private static string SanitizeUrlForLogging(string rawUrl)
        {
            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
            }

            var queryOrFragment = rawUrl.IndexOfAny(new[] { '?', '#' });
            return queryOrFragment >= 0 ? rawUrl[..queryOrFragment] : rawUrl;
        }

        private bool IsValidVoiceSignature(IFormFile file)
        {
            try
            {
                using (var stream = file.OpenReadStream())
                {
                    byte[] headerBytes = new byte[12];
                    int bytesRead = stream.Read(headerBytes, 0, headerBytes.Length);
                    stream.Position = 0;
                    
                    if (bytesRead < 2) return false;

                    var signatures = new List<byte[]>
                    {
                        new byte[] { 0x49, 0x44, 0x33 }, // MP3 (ID3)
                        new byte[] { 0xFF, 0xFB }, // MP3 (MPEG audio frame)
                        new byte[] { 0xFF, 0xF3 }, // MP3 (MPEG audio frame)
                        new byte[] { 0xFF, 0xF2 }, // MP3 (MPEG audio frame)
                        new byte[] { 0x52, 0x49, 0x46, 0x46 }, // WAV (RIFF)
                        new byte[] { 0x4F, 0x67, 0x67, 0x53 }, // OGG
                        new byte[] { 0xFF, 0xF1 }, // AAC (ADTS)
                        new byte[] { 0xFF, 0xF9 }  // AAC (ADTS alt)
                    };

                    if (signatures.Any(sig => headerBytes.Take(sig.Length).SequenceEqual(sig)))
                        return true;

                    if (bytesRead >= 8)
                    {
                        byte[] ftypMarker = { 0x66, 0x74, 0x79, 0x70 }; // "ftyp"
                        if (headerBytes.Skip(4).Take(4).SequenceEqual(ftypMarker))
                            return true;
                    }

                    return false;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}