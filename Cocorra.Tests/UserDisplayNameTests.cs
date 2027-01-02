using Cocorra.DAL.Models;

namespace Cocorra.Tests;

/// <summary>Which name a viewer may receive: members never get an email, staff can still tell accounts apart.</summary>
public sealed class UserDisplayNameTests
{
    [Theory]
    [InlineData("Mona", "Adel", "Mona Adel")]
    [InlineData("Mona", null, "Mona")]
    [InlineData(null, "Adel", "Adel")]
    [InlineData("  Mona ", "  ", "Mona")]
    [InlineData("منى", "عادل", "منى عادل")]
    [InlineData("@mona", "", "@mona")]
    [InlineData("mona @ home", "", "mona @ home")]
    [InlineData("mona@home", "", "mona@home")]
    [InlineData("", "", "")]
    [InlineData(null, null, "")]
    [InlineData(" ", "\t", "")]
    public void ForMembers_IsTheStoredNameOrEmpty(string? firstName, string? lastName, string expected) =>
        Assert.Equal(expected, UserDisplayName.ForMembers(firstName, lastName));

    [Theory]
    [InlineData("mona@example.com", "")]
    [InlineData("", "MONA+rooms@Mail.Example.COM")]
    [InlineData("Mona", "(mona@example.com)")]
    [InlineData("منى mona@example.com", "عادل")]
    public void ForMembers_NameHoldingAnEmail_IsEmpty(string firstName, string lastName) =>
        Assert.Equal(string.Empty, UserDisplayName.ForMembers(firstName, lastName));

    [Fact]
    public void ForMembers_UnnamedOrMissingUser_IsEmptyEvenWithUserNameAndEmail()
    {
        var unnamed = new ApplicationUser { UserName = "mona@example.com", Email = "mona@example.com" };

        Assert.Equal(string.Empty, UserDisplayName.ForMembers(unnamed));
        Assert.Equal(string.Empty, UserDisplayName.ForMembers((ApplicationUser?)null));
    }

    [Theory]
    [InlineData("Mona", "Adel", "user", "mona@example.com", "Mona Adel")]
    [InlineData(" ", null, " user ", "mona@example.com", "user")]
    [InlineData("", "", " ", " mona@example.com ", "mona@example.com")]
    [InlineData(null, null, null, " ", null)]
    public void ForStaff_FallsBackToUserNameThenEmail(
        string? firstName, string? lastName, string? userName, string? email, string? expected) =>
        Assert.Equal(expected, UserDisplayName.ForStaff(firstName, lastName, userName, email));

    [Fact]
    public void ForStaff_UsesTheFallbackOnlyWhenNothingIdentifiesTheUser()
    {
        Assert.Equal("fallback", UserDisplayName.ForStaff(null, "fallback"));
        Assert.Equal("fallback", UserDisplayName.ForStaff(new ApplicationUser(), "fallback"));
        Assert.Equal(
            "mona@example.com",
            UserDisplayName.ForStaff(new ApplicationUser { Email = "mona@example.com" }, "fallback"));
    }
}
