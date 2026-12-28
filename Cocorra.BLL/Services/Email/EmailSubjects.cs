using Cocorra.DAL.AppMetaData;

namespace Cocorra.BLL.Services.Email
{
    public static class EmailSubjects
    {
        public static string Otp(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — Your email verification code"
                : "كوكورا — كود تأكيد البريد الإلكتروني";

        public static string PasswordReset(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — Your password reset code"
                : "كوكورا — كود إعادة تعيين كلمة المرور";

        public static string VerificationPending(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — We received your voice sample"
                : "كوكورا — تم استلام العينة الصوتية للتحقق";

        public static string AccountVerified(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — Welcome! Your account is verified ✅"
                : "كوكورا — أهلاً بك! تم توثيق حسابك بنجاح (Verified) ✅";

        public static string ReRecordRequired(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — Please record your voice sample again"
                : "كوكورا — مطلوب إعادة تسجيل العينة الصوتية";

        public static string AccountDeleted(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? "Cocorra — Your account has been deleted"
                : "كوكورا — تم حذف حسابك نهائياً (Account deleted)";
    }
}
