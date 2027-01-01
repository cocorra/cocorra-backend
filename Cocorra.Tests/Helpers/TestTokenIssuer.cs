using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Cocorra.API.Authorization;
using Cocorra.DAL.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Cocorra.Tests.Helpers;

/// <summary>Signs and accepts tokens for a test server that runs the real authorization policies.</summary>
internal sealed class TestTokenIssuer
{
    private const string Name = "cocorra-tests";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));

    public void Register(IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            o.TokenValidationParameters = new TokenValidationParameters
            {
                IssuerSigningKey = _key, ValidIssuer = Name, ValidAudience = Name
            });
        services.AddAuthorization(AuthPolicies.Register);
    }

    public string TokenFor(Guid userId, UserStatus accountStatus, params string[] roles)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(AuthPolicies.VerificationStatusClaim, accountStatus.ToString()),
            .. roles.Select(role => new Claim(ClaimTypes.Role, role))
        ];
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            Name, Name, claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)));
    }
}
