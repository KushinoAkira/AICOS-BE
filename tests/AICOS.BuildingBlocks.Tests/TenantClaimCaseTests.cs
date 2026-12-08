using System.Security.Claims;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using Microsoft.AspNetCore.Http;

namespace AICOS.BuildingBlocks.Tests;

// BE-SEC-003. The claim parser is the internal CurrentUser class. Oracle: current source behaviour.
[Trait("TestLevel", "Unit")]
public sealed class TenantClaimCaseTests
{
    private static ICurrentUser UserWith(string claim)
    {
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AicosClaimTypes.TenantId, claim)], "unit")) };
        var type = typeof(TenantScope).Assembly.GetType("AICOS.BuildingBlocks.Security.CurrentUser", throwOnError: true)!;
        return (ICurrentUser)Activator.CreateInstance(type, new HttpContextAccessor { HttpContext = context })!;
    }

    [Theory(DisplayName = "BE-SEC-003 [A] an empty or malformed tenant claim is forbidden")]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public void Sec003(string claim) =>
        Assert.Throws<ForbiddenException>(() => TenantScope.Require(UserWith(claim))).ErrorCode.Should().Be("tenant.required");
}
