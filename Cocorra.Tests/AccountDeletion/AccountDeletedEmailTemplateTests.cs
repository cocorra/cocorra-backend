using Cocorra.BLL.Services.Email;

namespace Cocorra.Tests.AccountDeletion;

public sealed class AccountDeletedEmailTemplateTests
{
    private const string Logo = "https://cdn.cocorra.test/logo.png";
    private static readonly DateTime DeletedAtUtc = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AccountDeleted_StatesWhoWhenAndWhatToDoIfItWasNotThem()
    {
        var html = EmailTemplates.AccountDeleted("Mona", "mona@cocorra.test", DeletedAtUtc, Logo, "ar");

        Assert.Contains("Mona", html);
        Assert.Contains("mona@cocorra.test", html);
        Assert.Contains("2026-11-28 12:00", html);
        Assert.Contains("permanently deleted", html);
        Assert.Contains("If this wasn't you", html);
        Assert.Contains("dir=\"rtl\"", html);
    }

    [Fact]
    public void AccountDeleted_UnspecifiedKindTimestamp_StillTreatedAsUtc()
    {
        var unspecified = DateTime.SpecifyKind(DeletedAtUtc, DateTimeKind.Unspecified);

        Assert.Contains("2026-11-28 12:00", EmailTemplates.AccountDeleted("Mona", "mona@cocorra.test", unspecified, Logo, "ar"));
    }

    [Fact]
    public void AccountDeleted_HostileNameAndEmail_AreEncoded()
    {
        var html = EmailTemplates.AccountDeleted(
            "<script>alert(1)</script>", "\"><img src=x onerror=alert(1)>@x.test", DeletedAtUtc, Logo, "ar");

        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void AccountDeleted_EmptyName_StillRenders()
    {
        var html = EmailTemplates.AccountDeleted(string.Empty, "mona@cocorra.test", DeletedAtUtc, Logo, "ar");

        Assert.Contains("permanently deleted", html);
    }
}
