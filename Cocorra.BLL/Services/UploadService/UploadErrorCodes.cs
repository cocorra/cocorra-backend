using System;
using Cocorra.BLL.Base;

namespace Cocorra.BLL.Services.Upload
{
    public static class UploadErrorCodes
    {
        private const string ErrorPrefix = "Error:";

        public static string FromUploadResult(string? uploadResult)
        {
            if (string.IsNullOrWhiteSpace(uploadResult))
                return ErrorCodes.BadRequest;

            var trimmed = uploadResult.Trim();
            if (!trimmed.StartsWith(ErrorPrefix, StringComparison.OrdinalIgnoreCase))
                return ErrorCodes.BadRequest;

            var rest = trimmed[ErrorPrefix.Length..].TrimStart();
            var separatorIndex = rest.IndexOfAny(new[] { ' ', '-', ':' });
            var code = separatorIndex >= 0 ? rest[..separatorIndex] : rest;

            if (code.Equals("FileTooLarge", StringComparison.OrdinalIgnoreCase))
                return ErrorCodes.FileTooLarge;

            if (code.Equals("InvalidExtension", StringComparison.OrdinalIgnoreCase)
                || code.Equals("InvalidFileType", StringComparison.OrdinalIgnoreCase)
                || code.Equals("FakeVoice", StringComparison.OrdinalIgnoreCase)
                || code.Equals("FakeImage", StringComparison.OrdinalIgnoreCase))
                return ErrorCodes.FileTypeNotSupported;

            if (code.Equals("ServerException", StringComparison.OrdinalIgnoreCase))
                return ErrorCodes.UploadFailed;

            return ErrorCodes.BadRequest;
        }
    }
}
