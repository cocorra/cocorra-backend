namespace Cocorra.BLL.Base
{
    public static class ErrorCodes
    {
        // Generic HTTP / envelope error codes
        public const string BadRequest = "BAD_REQUEST";
        public const string Unauthorized = "UNAUTHORIZED";
        public const string Forbidden = "FORBIDDEN";
        public const string NotFound = "NOT_FOUND";
        public const string Conflict = "CONFLICT";
        public const string Gone = "GONE";
        public const string TooManyRequests = "TOO_MANY_REQUESTS";
        public const string ValidationFailed = "VALIDATION_FAILED";
        public const string InternalError = "INTERNAL_ERROR";

        // Auth, account and security error codes
        public const string AgeNotAllowed = "AGE_NOT_ALLOWED";
        public const string EmailAlreadyRegistered = "EMAIL_ALREADY_REGISTERED";
        public const string PasswordRejected = "PASSWORD_REJECTED";
        public const string InvalidCredentials = "INVALID_CREDENTIALS";
        public const string AccountLocked = "ACCOUNT_LOCKED";
        public const string AccountBanned = "ACCOUNT_BANNED";
        public const string AccountRejected = "ACCOUNT_REJECTED";
        public const string AccountNotActive = "ACCOUNT_NOT_ACTIVE";
        public const string EmailNotConfirmed = "EMAIL_NOT_CONFIRMED";
        public const string InvalidRefreshToken = "INVALID_REFRESH_TOKEN";
        public const string InvalidOtp = "INVALID_OTP";
        public const string TooManyOtpAttempts = "TOO_MANY_OTP_ATTEMPTS";
        public const string ReRecordNotAllowed = "RERECORD_NOT_ALLOWED";
        public const string DeviceBlocked = "DEVICE_BLOCKED";

        // Profile error codes
        public const string UnsupportedLanguage = "UNSUPPORTED_LANGUAGE";
        public const string UserNotFound = "USER_NOT_FOUND";

        // File upload error codes
        public const string FileTooLarge = "FILE_TOO_LARGE";
        public const string FileTypeNotSupported = "FILE_TYPE_NOT_SUPPORTED";
        public const string UploadFailed = "UPLOAD_FAILED";

        // Room error codes
        public const string RoomNotFound = "ROOM_NOT_FOUND";
        public const string RoomNotStarted = "ROOM_NOT_STARTED";
        public const string RoomEnded = "ROOM_ENDED";
        public const string RoomNotLive = "ROOM_NOT_LIVE";
        public const string RoomAlreadyLive = "ROOM_ALREADY_LIVE";
        public const string RoomFull = "ROOM_FULL";
        public const string RoomBanned = "ROOM_BANNED";
        public const string RoomJoinDeclined = "ROOM_JOIN_DECLINED";
        public const string RoomInviteRequired = "ROOM_INVITE_REQUIRED";
        public const string RoomHostOnly = "ROOM_HOST_ONLY";
        public const string RoomNotMember = "ROOM_NOT_MEMBER";
        public const string JoinRequestNotFound = "JOIN_REQUEST_NOT_FOUND";

        // Room invite error codes
        public const string InviteNotFound = "INVITE_NOT_FOUND";
        public const string InviteExpired = "INVITE_EXPIRED";
        public const string InviteUsed = "INVITE_USED";
        public const string InviteRevoked = "INVITE_REVOKED";
        public const string InviteOwn = "INVITE_OWN";
        public const string InviteLimitReached = "INVITE_LIMIT_REACHED";
        public const string InviteNotAvailable = "INVITE_NOT_AVAILABLE";

        // Room category error codes
        public const string CategoryNotFound = "CATEGORY_NOT_FOUND";
        public const string CategoryNameExists = "CATEGORY_NAME_EXISTS";
        public const string CategoryBuiltIn = "CATEGORY_BUILT_IN";
        public const string CategoryInUse = "CATEGORY_IN_USE";
        public const string CategoryNotAvailable = "CATEGORY_NOT_AVAILABLE";
    }
}
