using System.IdentityModel.Tokens.Jwt;

namespace Cocorra.Tests;

public partial class LiveKitServiceTests
{
    [Fact]
    public void GenerateToken_UnnamedMember_StillGivesACompleteToken()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.GenerateToken(roomId, userId, string.Empty, true);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Equal(userId.ToString(), jwt.Subject);
        Assert.Contains(roomId.ToString(), jwt.Claims.Single(c => c.Type == "video").Value);
        Assert.True(string.IsNullOrEmpty(jwt.Claims.FirstOrDefault(c => c.Type == "name")?.Value));
    }
}
