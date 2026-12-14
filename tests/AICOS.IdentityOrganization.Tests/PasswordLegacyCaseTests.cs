using AICOS.BuildingBlocks.Security;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AICOS.IdentityOrganization.Tests;

// BE-AUTH-003. Legacy fixture: an ASP.NET Identity V2 hash. Oracle: current source behaviour.
[Trait("TestLevel", "Unit")]
public sealed class PasswordLegacyCaseTests
{
    [Fact(DisplayName = "BE-AUTH-003 [B] a legacy hash verifies and returns a replacement hash")]
    public void Auth003()
    {
        var user = new User("Test User", "user@example.invalid", null, null, AicosRoles.Customer, null);
        var password = $"Unit-{Guid.NewGuid():N}";
        var legacy = new PasswordHasher<User>(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
        user.SetPassword(legacy.HashPassword(user, password), mustChangePassword: false);

        var (verified, rehashed) = new PasswordService().Verify(user, password);

        verified.Should().BeTrue();
        rehashed.Should().NotBeNullOrEmpty().And.NotBe(user.PasswordHash);
    }
}
