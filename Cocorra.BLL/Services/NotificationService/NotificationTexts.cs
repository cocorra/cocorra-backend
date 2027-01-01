using Cocorra.DAL.AppMetaData;

namespace Cocorra.BLL.Services.NotificationService
{
    public sealed record NotificationText(string Title, string Body);

    public static class NotificationTexts
    {
        public static NotificationText AccountActivated(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Account Verified ✅", "Your voice verification has been approved. You now have full access to Cocorra.")
                : new("تم توثيق حسابك ✅", "تمت الموافقة على التحقق الصوتي الخاص بك. أصبح بإمكانك الآن استخدام كل مزايا كوكورا.");

        public static NotificationText AccountActivatedPush(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Account Verified ✅", "Your account is now fully active.")
                : new("تم توثيق حسابك ✅", "حسابك مفعّل الآن بالكامل.");

        public static NotificationText AccountSuspended(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Account Suspended", "Your account has been permanently suspended for violating community guidelines.")
                : new("تم إيقاف حسابك", "تم إيقاف حسابك نهائياً بسبب مخالفة إرشادات المجتمع.");

        public static NotificationText VerificationRejected(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Verification Rejected", "Your voice verification has been rejected. Please contact support for more information.")
                : new("تم رفض التحقق", "تم رفض التحقق الصوتي الخاص بك. يرجى التواصل مع الدعم لمزيد من المعلومات.");

        public static NotificationText ReRecord(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Voice Re-recording Needed 🎙️", "Sorry, we need you to record your voice sample again, a little more clearly.")
                : new("إعادة تسجيل صوتي 🎙️", "نعتذر منك، نحتاج منك إعادة تسجيل المقطع الصوتي الخاص بك بوضوح أكبر.");

        public static NotificationText JoinRequest(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("New Join Request 🚪", "Someone has requested to join your private room.")
                : new("طلب انضمام جديد 🚪", "هناك من يطلب الانضمام إلى غرفتك الخاصة.");

        public static NotificationText JoinApproved(string? language, string roomTitle) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Request Approved ✅", $"Your request to join the room '{roomTitle}' has been approved! You can enter now.")
                : new("تمت الموافقة على طلبك ✅", $"تمت الموافقة على طلبك للانضمام إلى غرفة «{roomTitle}»! يمكنك الدخول الآن.");

        public static NotificationText RoomStarting(string? language, string roomTitle) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Room Starting Now! 🎙️", $"The room '{roomTitle}' has just started. Join now!")
                : new("الغرفة بدأت الآن! 🎙️", $"بدأت غرفة «{roomTitle}» للتو. انضم الآن!");

        public static NotificationText FriendRequest(string? language, string? senderName) =>
            SupportedLanguages.IsEnglish(language)
                ? new("New Friend Request", $"{senderName} sent you a friend request.")
                : new("طلب صداقة جديد", $"وصلك طلب صداقة من {senderName}.");

        public static NotificationText FriendAccepted(string? language, string? accepterName) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Friend Request Accepted", $"{accepterName} accepted your friend request.")
                : new("تم قبول طلب الصداقة", $"تم قبول طلب الصداقة الذي أرسلته إلى {accepterName}.");

        public static NotificationText AdminWarning(
            string? language, string? adminNote = null, WarningStage stage = WarningStage.General)
        {
            var isEnglish = SupportedLanguages.IsEnglish(language);
            var text = stage switch
            {
                WarningStage.Final => isEnglish
                    ? new NotificationText("Final warning", "This has happened again. If it happens once more, we'll pause your participation for a while.")
                    : new NotificationText("تنبيه نهائي", "الموضوع اتكرر. لو حصل تاني هنوقف مشاركتك شوية."),
                WarningStage.FirstInRoom => isEnglish
                    ? new NotificationText("Warning", "What you said in the room broke our community rules. Please read them again so we can all stay comfortable.")
                    : new NotificationText("تنبيه", "كلامك في الأوضة خالف قواعد المكان. راجعيها عشان نفضل كلنا مرتاحين."),
                _ => isEnglish
                    ? new NotificationText("Admin Warning", "You have received a warning from the admin team for violating community guidelines.")
                    : new NotificationText("تحذير من الإدارة", "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع.")
            };
            return string.IsNullOrWhiteSpace(adminNote) ? text : text with { Body = adminNote };
        }

        public static NotificationText TemporarySuspension(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Account Locked", "Your account has been temporarily suspended for 24 hours.")
                : new("تم قفل حسابك مؤقتاً", "تم إيقاف حسابك مؤقتاً لمدة 24 ساعة.");

        public static NotificationText PermanentBan(string? language) =>
            SupportedLanguages.IsEnglish(language)
                ? new("Account Locked", "Your account has been permanently banned.")
                : new("تم قفل حسابك", "تم حظر حسابك نهائياً.");

        public static string ChatTitleFallback(string? language) =>
            SupportedLanguages.IsEnglish(language) ? "New Message" : "رسالة جديدة";

        public static string SupportBrandTitle(string? language) =>
            SupportedLanguages.IsEnglish(language) ? "Cocorra Support" : "دعم كوكورا";

        public static string SupportRequestTitleFallback(string? language) =>
            SupportedLanguages.IsEnglish(language) ? "Support request" : "طلب دعم";

        public static string GenericMessagePreview(string? language) =>
            SupportedLanguages.IsEnglish(language) ? "Sent you a message." : "لديك رسالة جديدة.";
    }
}
