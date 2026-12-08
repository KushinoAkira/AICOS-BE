using AICOS.BuildingBlocks.Security;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Infrastructure;

namespace AICOS.IdentityOrganization.Tests;

// Approved Test Case IDs BE-AUTH-001/002 (BE-UT-04 PasswordService.Verify). Oracle: SOURCE CONTRACT.
// BE-AUTH-003 (legacy hash upgrade) is NEEDS_CLARIFICATION and is not asserted.
[Trait("TestLevel", "Unit")]
public sealed class PasswordCaseTests
{
    private static (PasswordService Service, User User, string Password) Arrange()
    {
        var service = new PasswordService();
        var user = new User("Test User", "user@example.invalid", null, null, AicosRoles.Customer, null);
        var password = $"Unit-{Guid.NewGuid():N}";
        user.SetPassword(service.Hash(user, password), mustChangePassword: false);
        return (service, user, password);
    }

    [Fact(DisplayName = "BE-AUTH-001 [N] the matching password verifies without a rehash")]
    public void Auth001()
    {
        var (service, user, password) = Arrange();
        service.Verify(user, password).Should().Be((true, (string?)null));
    }

    [Fact(DisplayName = "BE-AUTH-002 [A] a wrong password does not verify and returns no value")]
    public void Auth002()
    {
        var (service, user, password) = Arrange();
        service.Verify(user, password + "x").Should().Be((false, (string?)null));
    }
}
