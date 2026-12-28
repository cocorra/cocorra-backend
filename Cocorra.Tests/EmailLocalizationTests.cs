using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.AccountDeletion;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class EmailLocalizationTests
{
    private const string SampleUser = "Mona";
    private const string SampleEmail = "mona@cocorra.test";
    private const string SampleCode = "123456";
    private const string SampleLogo = "https://cdn.cocorra.test/logo.png";
    private const string TestOtpHmacKey = "test-only-otp-hmac-key-at-least-32-chars";
    private static readonly DateTime SampleDeletedAtUtc = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Regex ArabicLettersRegex = new(@"[\u0600-\u06FF\u0750-\u077F\u08A0-\u08FF]", RegexOptions.Compiled);

    // Pre-change Arabic HTML captured from git show HEAD:Cocorra.BLL/Services/Email/EmailTemplates.cs
    // and verified byte-for-byte against HEAD before modifying EmailTemplates.
    private const string PreChangeLayoutPrefix = """
<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
    <meta charset="UTF-8">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <meta name="color-scheme" content="light">
    <title>{0}</title>
</head>
<body style="margin:0; padding:0; background-color:#e0e0e0;">
    <div style="display:none; max-height:0; overflow:hidden; mso-hide:all;">{1}</div>
    <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#e0e0e0" style="background-color:#e0e0e0;">
        <tr>
            <td align="center" style="padding:24px 12px;">
                <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" dir="rtl" style="max-width:480px; width:100%; border-collapse:collapse;">
                    <tr>
                        <td align="center" bgcolor="#4f5b49" style="background-color:#4f5b49; padding:30px 0; border-radius:8px 8px 0 0;">
                            <img src="https://cdn.cocorra.test/logo.png" alt="Cocorra" width="100" height="100" style="display:block; width:100px; height:100px; border:2px solid #ffffff; border-radius:8px; background-color:#c5d1ba; object-fit:cover;">
                        </td>
                    </tr>
                    <tr>
                        <td align="center" bgcolor="#a0b19d" style="background-color:#a0b19d; padding:25px 20px 40px; border-radius:0 0 8px 8px; font-family:'Segoe UI', Tahoma, Geneva, Verdana, Arial, sans-serif; color:#ffffff; direction:rtl; text-align:center;">
""";

    private const string PreChangeLayoutSuffix = """
                        </td>
                    </tr>
                </table>
            </td>
        </tr>
    </table>
</body>
</html>
""";

    private static string PreChangeWrap(string title, string preheader, string body) =>
        string.Format(PreChangeLayoutPrefix, title, preheader) + body + PreChangeLayoutSuffix;

    private const string Font = "'Segoe UI', Tahoma, Geneva, Verdana, Arial, sans-serif";

    private static readonly string ExpectedPreChangeOtp = PreChangeWrap(
        "تأكيد البريد الإلكتروني",
        "كود التحقق الخاص بحسابك في كوكورا",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">مرحباً Mona</h1>" +
        $"<div dir=\"ltr\" style=\"background-color:#ffffff; color:#333333; padding:12px 20px; border-radius:30px; font-family:{Font}; font-weight:bold; font-size:18px; margin:0 auto 25px; max-width:85%; word-break:break-all;\">mona@cocorra.test</div>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">كود التحقق لتأكيد بريدك الإلكتروني<br>وإتمام تسجيل حسابك في كوكورا هو:</p>" +
        $"<div dir=\"ltr\" style=\"background-color:#ffffff; color:#000000; font-family:{Font}; font-size:32px; font-weight:900; letter-spacing:8px; padding:20px; border-radius:15px; margin:5px auto 25px; max-width:85%;\">123456</div>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">هذا الكود صالح لمدة 6 دقائق (valid for 6 minutes).</p>");

    private static readonly string ExpectedPreChangePasswordReset = PreChangeWrap(
        "إعادة تعيين كلمة المرور",
        "كود إعادة تعيين كلمة المرور الخاصة بك",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">مرحباً Mona</h1>" +
        $"<div dir=\"ltr\" style=\"background-color:#ffffff; color:#333333; padding:12px 20px; border-radius:30px; font-family:{Font}; font-weight:bold; font-size:18px; margin:0 auto 25px; max-width:85%; word-break:break-all;\">mona@cocorra.test</div>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">استخدم الكود أدناه لإعادة تعيين كلمة المرور الخاصة بك.<br>إذا لم تطلب هذا الرمز، يمكنك تجاهل هذا البريد بأمان.</p>" +
        $"<div dir=\"ltr\" style=\"background-color:#ffffff; color:#000000; font-family:{Font}; font-size:32px; font-weight:900; letter-spacing:8px; padding:20px; border-radius:15px; margin:5px auto 25px; max-width:85%;\">123456</div>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">هذا الكود صالح لمدة 6 دقائق (valid for 6 minutes).</p>");

    private static readonly string ExpectedPreChangeVerificationPending = PreChangeWrap(
        "تم استلام العينة الصوتية",
        "طلبك قيد المراجعة من قبل فريق كوكورا",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">مرحباً Mona،</h1>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">شكراً لتقديمك عينة التحقق الصوتي. تم استلام طلبك وهو قيد المراجعة حالياً من قبل فريق العمل.</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">سنقوم بإشعارك فور اتخاذ القرار، وعادةً ما يستغرق ذلك من 24 إلى 48 ساعة.</p>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">— فريق كوكورا (The Cocorra Team)</p>");

    private static readonly string ExpectedPreChangeAccountVerified = PreChangeWrap(
        "تم توثيق حسابك",
        "أهلاً بك في كوكورا — تم توثيق حسابك بنجاح",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">أهلاً بك يا Mona!</h1>" +
        $"<div style=\"display:inline-block; background-color:#4f5b49; color:#ffffff; font-family:{Font}; font-size:15px; font-weight:bold; padding:8px 18px; border-radius:20px; margin:0 0 20px 0;\">✅ تم توثيق حسابك (Verified)</div>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">تمت الموافقة على عينة التحقق الصوتي الخاصة بك. أصبح بإمكانك الآن الاستفادة الكاملة من تطبيق كوكورا — استكشاف الغرف، المشاركة في المحادثات، والتواصل مع الجميع.</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">يسعدنا وجودك معنا في كوكورا!</p>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">— فريق كوكورا (The Cocorra Team)</p>");

    private static readonly string ExpectedPreChangeReRecordRequired = PreChangeWrap(
        "مطلوب إعادة تسجيل العينة الصوتية",
        "نحتاج منك إرسال عينة صوتية جديدة لتفعيل حسابك",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">مرحباً Mona،</h1>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">قمنا بمراجعة عينة التحقق الصوتي الخاصة بك، ولكن للأسف لم نتمكن من اعتمادها. قد يرجع ذلك إلى جودة الصوت، أو وجود ضوضاء في الخلفية، أو عدم وضوح التسجيل.</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\"><strong>يرجى فتح التطبيق وإرسال عينة صوتية جديدة</strong> لنتمكن من إتمام عملية التوثيق وتفعيل حسابك.</p>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">— فريق كوكورا (The Cocorra Team)</p>");

    private static readonly string ExpectedPreChangeAccountDeleted = PreChangeWrap(
        "تم حذف حسابك",
        "تم حذف حسابك في كوكورا نهائياً (Your Cocorra account was deleted)",
        $"<h1 style=\"margin:0 0 15px 0; font-family:{Font}; font-size:26px; font-weight:bold; color:#ffffff;\">مرحباً Mona،</h1>" +
        $"<div dir=\"ltr\" style=\"background-color:#ffffff; color:#333333; padding:12px 20px; border-radius:30px; font-family:{Font}; font-weight:bold; font-size:18px; margin:0 auto 25px; max-width:85%; word-break:break-all;\">mona@cocorra.test</div>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">تم حذف حسابك في كوكورا نهائياً، وتمت إزالة بياناتك الشخصية وتسجيل الخروج من جميع أجهزتك.</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\"><span dir=\"ltr\">2026-11-28 12:00</span> (توقيت القاهرة)</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\">Your Cocorra account has been permanently deleted. Your personal data was removed and you were signed out of every device.</p>" +
        $"<p style=\"margin:0 0 20px 0; font-family:{Font}; font-size:16px; line-height:1.6; font-weight:600; color:#ffffff;\"><strong>إذا لم تقم بهذا الإجراء</strong>، يرجى التواصل مع فريق الدعم فوراً بالرد على هذا البريد.<br>If this wasn't you, contact Cocorra support right away by replying to this email.</p>" +
        $"<p style=\"margin:10px 0 0 0; font-family:{Font}; font-size:14px; font-weight:bold; color:#ffffff;\">— فريق كوكورا (The Cocorra Team)</p>");

    // =========================================================================
    // Byte-for-byte Arabic equality & fallback
    // =========================================================================

    [Theory]
    [InlineData("ar")]
    [InlineData("ar-EG")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fr")]
    public void ArabicAndFallbackLanguages_HtmlMatchesPreChangeOutputByteForByte(string? language)
    {
        Assert.Equal(ExpectedPreChangeOtp, EmailTemplates.Otp(SampleUser, SampleEmail, SampleCode, SampleLogo, language!));
        Assert.Equal(ExpectedPreChangePasswordReset, EmailTemplates.PasswordReset(SampleUser, SampleEmail, SampleCode, SampleLogo, language!));
        Assert.Equal(ExpectedPreChangeVerificationPending, EmailTemplates.VerificationPending(SampleUser, SampleLogo, language!));
        Assert.Equal(ExpectedPreChangeAccountVerified, EmailTemplates.AccountVerified(SampleUser, SampleLogo, language!));
        Assert.Equal(ExpectedPreChangeReRecordRequired, EmailTemplates.ReRecordRequired(SampleUser, SampleLogo, language!));
        Assert.Equal(ExpectedPreChangeAccountDeleted, EmailTemplates.AccountDeleted(SampleUser, SampleEmail, SampleDeletedAtUtc, SampleLogo, language!));
    }

    [Theory]
    [InlineData("ar", false)]
    [InlineData(null, false)]
    [InlineData("fr", false)]
    [InlineData("en", true)]
    [InlineData("en-US", true)]
    public void EmailSubjects_ReturnsExactLocalizedSubjects(string? language, bool expectEnglish)
    {
        if (expectEnglish)
        {
            Assert.Equal("Cocorra — Your email verification code", EmailSubjects.Otp(language));
            Assert.Equal("Cocorra — Your password reset code", EmailSubjects.PasswordReset(language));
            Assert.Equal("Cocorra — We received your voice sample", EmailSubjects.VerificationPending(language));
            Assert.Equal("Cocorra — Welcome! Your account is verified ✅", EmailSubjects.AccountVerified(language));
            Assert.Equal("Cocorra — Please record your voice sample again", EmailSubjects.ReRecordRequired(language));
            Assert.Equal("Cocorra — Your account has been deleted", EmailSubjects.AccountDeleted(language));
        }
        else
        {
            Assert.Equal("كوكورا — كود تأكيد البريد الإلكتروني", EmailSubjects.Otp(language));
            Assert.Equal("كوكورا — كود إعادة تعيين كلمة المرور", EmailSubjects.PasswordReset(language));
            Assert.Equal("كوكورا — تم استلام العينة الصوتية للتحقق", EmailSubjects.VerificationPending(language));
            Assert.Equal("كوكورا — أهلاً بك! تم توثيق حسابك بنجاح (Verified) ✅", EmailSubjects.AccountVerified(language));
            Assert.Equal("كوكورا — مطلوب إعادة تسجيل العينة الصوتية", EmailSubjects.ReRecordRequired(language));
            Assert.Equal("كوكورا — تم حذف حسابك نهائياً (Account deleted)", EmailSubjects.AccountDeleted(language));
        }
    }

    // =========================================================================
    // English HTML invariants: LTR everywhere, no Arabic letters, facts, sign-off
    // =========================================================================

    [Theory]
    [InlineData("en")]
    [InlineData("en-US")]
    public void EnglishTemplates_UseLtrInAllThreeLayoutPlacesAndContainNoRtlOrArabicLetters(string language)
    {
        var templates = new Dictionary<string, string>
        {
            ["Otp"] = EmailTemplates.Otp(SampleUser, SampleEmail, SampleCode, SampleLogo, language),
            ["PasswordReset"] = EmailTemplates.PasswordReset(SampleUser, SampleEmail, SampleCode, SampleLogo, language),
            ["VerificationPending"] = EmailTemplates.VerificationPending(SampleUser, SampleLogo, language),
            ["AccountVerified"] = EmailTemplates.AccountVerified(SampleUser, SampleLogo, language),
            ["ReRecordRequired"] = EmailTemplates.ReRecordRequired(SampleUser, SampleLogo, language),
            ["AccountDeleted"] = EmailTemplates.AccountDeleted(SampleUser, SampleEmail, SampleDeletedAtUtc, SampleLogo, language)
        };

        foreach (var (name, html) in templates)
        {
            Assert.Contains("<html lang=\"en\" dir=\"ltr\">", html);
            Assert.Contains("dir=\"ltr\" style=\"max-width:480px;", html);
            Assert.Contains("direction:ltr; text-align:center;", html);

            Assert.DoesNotContain("dir=\"rtl\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("direction:rtl", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lang=\"ar\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(ArabicLettersRegex, html);

            Assert.Contains("#e0e0e0", html);
            Assert.Contains("#4f5b49", html);
            Assert.Contains("#a0b19d", html);
            Assert.Contains(SampleLogo, html);
        }

        Assert.Contains("6 minutes", templates["Otp"]);
        Assert.Contains(SampleCode, templates["Otp"]);
        Assert.Contains("6 minutes", templates["PasswordReset"]);
        Assert.Contains(SampleCode, templates["PasswordReset"]);
        Assert.Contains("24 to 48 hours", templates["VerificationPending"]);
        Assert.Contains("— The Cocorra Team", templates["VerificationPending"]);
        Assert.Contains("— The Cocorra Team", templates["AccountVerified"]);
        Assert.Contains("— The Cocorra Team", templates["ReRecordRequired"]);
        Assert.Contains("2026-11-28 12:00", templates["AccountDeleted"]);
        Assert.Contains("Cairo time", templates["AccountDeleted"]);
        Assert.Contains("— The Cocorra Team", templates["AccountDeleted"]);
    }

    [Fact]
    public void EnglishTemplates_AllowArabicUserDataOnlyAndHtmlEncodeHostileInputInBothLanguages()
    {
        const string arabicName = "منى أحمد";
        var englishWithArabicName = EmailTemplates.AccountVerified(arabicName, SampleLogo, "en");
        Assert.Contains(arabicName, englishWithArabicName);
        Assert.DoesNotMatch(ArabicLettersRegex, englishWithArabicName.Replace(arabicName, string.Empty));

        const string hostile = "<script>alert(\"x\")</script>";
        const string encoded = "&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;";
        foreach (var lang in new[] { "ar", "en" })
        {
            var outputs = new[]
            {
                EmailTemplates.Otp(hostile, hostile, SampleCode, SampleLogo, lang),
                EmailTemplates.PasswordReset(hostile, hostile, SampleCode, SampleLogo, lang),
                EmailTemplates.VerificationPending(hostile, SampleLogo, lang),
                EmailTemplates.AccountVerified(hostile, SampleLogo, lang),
                EmailTemplates.ReRecordRequired(hostile, SampleLogo, lang),
                EmailTemplates.AccountDeleted(hostile, hostile, SampleDeletedAtUtc, SampleLogo, lang)
            };
            Assert.All(outputs, html =>
            {
                Assert.DoesNotContain(hostile, html);
                Assert.Contains(encoded, html);
            });
        }
    }

    [Fact]
    public void PublicEmailSignatures_RequireLanguageParameterWithoutDefaultValue()
    {
        var templateMethods = typeof(EmailTemplates)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.Name != nameof(EmailTemplates.ResolveLogoUrl))
            .ToList();

        Assert.Equal(6, templateMethods.Count);
        foreach (var method in templateMethods)
        {
            var param = method.GetParameters().SingleOrDefault(p => p.Name == "language");
            Assert.NotNull(param);
            Assert.Equal(typeof(string), param!.ParameterType);
            Assert.False(param.HasDefaultValue, $"{method.Name}.language must be required.");
        }

        foreach (var method in new[]
        {
            typeof(IEmailService).GetMethod(nameof(IEmailService.SendOtpEmailAsync))!,
            typeof(IEmailService).GetMethod(nameof(IEmailService.SendPasswordResetEmailAsync))!,
            typeof(OtpEmailQueueExtensions).GetMethod(nameof(OtpEmailQueueExtensions.TryEnqueueOtpEmail))!
        })
        {
            var param = method.GetParameters().SingleOrDefault(p => p.Name == "language");
            Assert.NotNull(param);
            Assert.Equal(typeof(string), param!.ParameterType);
            Assert.False(param.HasDefaultValue, $"{method.DeclaringType!.Name}.{method.Name}.language must be required.");
        }
    }

    // =========================================================================
    // EmailService HTTP payload in English and Arabic
    // =========================================================================

    [Theory]
    [InlineData("ar")]
    [InlineData("en")]
    public async Task EmailService_OtpAndPasswordReset_SendLocalizedSubjectAndHtml(string language)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EmailSettings:ResendApiKey"] = "re_test" })
            .Build();
        var handler = new CapturingHttpHandler();
        var service = new EmailService(new HttpClient(handler), config, NullLogger<EmailService>.Instance);

        await service.SendOtpEmailAsync(SampleEmail, SampleUser, SampleEmail, SampleCode, SampleLogo, language);
        using (var otpDoc = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal(EmailSubjects.Otp(language), otpDoc.RootElement.GetProperty("subject").GetString());
            Assert.Equal(EmailTemplates.Otp(SampleUser, SampleEmail, SampleCode, SampleLogo, language), otpDoc.RootElement.GetProperty("html").GetString());
        }

        await service.SendPasswordResetEmailAsync(SampleEmail, SampleUser, SampleEmail, SampleCode, SampleLogo, language);
        using (var resetDoc = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal(EmailSubjects.PasswordReset(language), resetDoc.RootElement.GetProperty("subject").GetString());
            Assert.Equal(EmailTemplates.PasswordReset(SampleUser, SampleEmail, SampleCode, SampleLogo, language), resetDoc.RootElement.GetProperty("html").GetString());
        }
    }

    // =========================================================================
    // Every caller passes the account's PreferredLanguage
    // =========================================================================

    [Theory]
    [InlineData("ar")]
    [InlineData("en")]
    public async Task AuthAndOtpCallers_RegisterResendAndForgotPassword_PassAccountPreferredLanguage(string language)
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(o =>
        {
            o.User.RequireUniqueEmail = true;
            o.Password.RequireDigit = false;
            o.Password.RequiredLength = 6;
            o.Password.RequireNonAlphanumeric = false;
            o.Password.RequireUppercase = false;
            o.Password.RequireLowercase = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        using var provider = sc.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                ["JWTSetting:ValidAudience"] = "CocorraTestAudience",
                ["AppSettings:BaseUrl"] = "https://api.cocorra.com"
            })
            .Build();

        var emailMock = new Mock<IEmailService>();
        var uploadVoiceMock = new Mock<IUploadVoice>();
        var uploadImageMock = new Mock<IUploadImage>();
        uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/v.m4a");
        uploadImageMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync("https://cdn/p.jpg");

        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
        var inlineQueue = new InlineEmailQueue(emailMock.Object, otpCodes);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();

        var authService = new AuthServices(
            userManager,
            roleManager,
            config,
            uploadVoiceMock.Object,
            inlineQueue,
            uploadImageMock.Object,
            db,
            Mock.Of<IRoomRepository>(),
            Mock.Of<IEventTracker>(),
            Mock.Of<IBlockedDevicesService>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes);

        var email = $"caller-{language}@cocorra.test";

        // 1. Registration passes the normalized PreferredLanguage
        var regResult = await authService.RegisterAsync(new RegisterDto
        {
            FirstName = "Tarek",
            LastName = "Zaki",
            Age = 27,
            Email = email,
            Password = "Password123",
            ConfirmPassword = "Password123",
            VoiceVerification = Mock.Of<IFormFile>(),
            ProfilePicture = Mock.Of<IFormFile>(),
            PreferredLanguage = language
        });
        Assert.True(regResult.Succeeded, regResult.Message);
        emailMock.Verify(e => e.SendOtpEmailAsync(email, "Tarek", email, It.IsAny<string>(), It.IsAny<string>(), language, It.IsAny<CancellationToken>()), Times.Once);

        // 2. Resend OTP passes the stored PreferredLanguage
        emailMock.Invocations.Clear();
        var otpService = new OTPService(
            config,
            userManager,
            inlineQueue,
            otpCodes,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<IEventTracker>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())));

        var resendResult = await otpService.ResendOtpAsync(email);
        Assert.True(resendResult.Succeeded, resendResult.Message);
        emailMock.Verify(e => e.SendOtpEmailAsync(email, "Tarek", email, It.IsAny<string>(), It.IsAny<string>(), language, It.IsAny<CancellationToken>()), Times.Once);

        // 3. Forgot password passes the stored PreferredLanguage
        var forgotResult = await authService.ForgotPasswordAsync(new ForgotPasswordDto { Email = email });
        Assert.True(forgotResult.Succeeded, forgotResult.Message);
        emailMock.Verify(e => e.SendPasswordResetEmailAsync(email, "Tarek", email, It.IsAny<string>(), It.IsAny<string>(), language, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(UserStatus.ReRecord, UserStatus.Pending, "ar")]
    [InlineData(UserStatus.ReRecord, UserStatus.Pending, "en")]
    [InlineData(UserStatus.Pending, UserStatus.Active, "ar")]
    [InlineData(UserStatus.Pending, UserStatus.Active, "en")]
    [InlineData(UserStatus.Pending, UserStatus.ReRecord, "ar")]
    [InlineData(UserStatus.Pending, UserStatus.ReRecord, "en")]
    public async Task AdminService_VerificationEmails_UseRecipientPreferredLanguage(
        UserStatus initialStatus,
        UserStatus targetStatus,
        string language)
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var userId = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = userId,
            Email = "verify@cocorra.test",
            FirstName = "Nour",
            Status = initialStatus,
            PreferredLanguage = language
        };

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        userManagerMock.Setup(m => m.GetRolesAsync(user)).ReturnsAsync(new List<string> { AppRoles.User });
        userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        (string Subject, string Html)? sent = null;
        var emailMock = new Mock<IEmailService>();
        emailMock
            .Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((_, subject, html, _) => sent = (subject, html))
            .Returns(Task.CompletedTask);

        var service = new AdminService(
            userManagerMock.Object,
            Mock.Of<IUploadVoice>(),
            new ConfigurationBuilder().Build(),
            emailMock.Object,
            Mock.Of<IUserRepository>(),
            Mock.Of<IPushNotificationService>(),
            Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(),
            db,
            Mock.Of<INotificationRepository>(),
            new FakePrivateFileUrlIssuer());

        var result = await service.ChangeUserStatusAsync(userId, targetStatus, "Voice review completed", Guid.NewGuid(), callerIsAdmin: true);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(sent);

        var (expectedSubject, expectedHtml) = targetStatus switch
        {
            UserStatus.Pending => (EmailSubjects.VerificationPending(language), EmailTemplates.VerificationPending("Nour", EmailTemplates.DefaultLogoUrl, language)),
            UserStatus.Active => (EmailSubjects.AccountVerified(language), EmailTemplates.AccountVerified("Nour", EmailTemplates.DefaultLogoUrl, language)),
            UserStatus.ReRecord => (EmailSubjects.ReRecordRequired(language), EmailTemplates.ReRecordRequired("Nour", EmailTemplates.DefaultLogoUrl, language)),
            _ => throw new ArgumentOutOfRangeException(nameof(targetStatus))
        };

        Assert.Equal(expectedSubject, sent!.Value.Subject);
        Assert.Equal(expectedHtml, sent.Value.Html);
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("en")]
    public async Task AccountDeletion_CapturesLanguageBeforeScrubAndResetsStoredRowToDefault(string language)
    {
        using var harness = new SqliteIdentityHarness();
        var user = await harness.CreateUserAsync($"del-{language}");

        await using (var updateDb = harness.NewContext())
        {
            Assert.True(await new UserRepository(updateDb).SetPreferredLanguageAsync(user.Id, language));
        }

        (string To, string Subject, string Html)? sent = null;
        harness.EmailService
            .Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((to, subject, html, _) => sent = (to, subject, html))
            .Returns(Task.CompletedTask);

        var result = await harness.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        // Persisted row was scrubbed back to default 'ar'.
        var tombstoned = await harness.ReloadAsync(user.Id);
        Assert.Equal(UserStatus.Deleted, tombstoned.Status);
        Assert.Equal(SupportedLanguages.Default, tombstoned.PreferredLanguage);

        // Email still rendered in the language captured BEFORE tombstoning.
        Assert.NotNull(sent);
        Assert.Equal(user.Email, sent!.Value.To);
        Assert.Equal(EmailSubjects.AccountDeleted(language), sent.Value.Subject);
        Assert.Equal(
            EmailTemplates.AccountDeleted(user.FirstName, user.Email!, SqliteIdentityHarness.Now.UtcDateTime, EmailTemplates.DefaultLogoUrl, language),
            sent.Value.Html);
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"email_1\"}", Encoding.UTF8, "application/json")
            };
        }
    }
}
