using System.Reflection;
using AICOS.BuildingBlocks.Validation;
using AICOS.IdentityOrganization.Api.Infrastructure;

namespace AICOS.IdentityOrganization.Tests;

/// <summary>Test case revised in TASK 10. The password rule is internal, so it is called by reflection.</summary>
public sealed class RevisedIdentityCaseTests
{
    private static bool Accepts(string password)
    {
        var rules = typeof(PasswordService).Assembly.GetType("AICOS.IdentityOrganization.Api.Features.Common.InputRules", throwOnError: true)!;
        var errors = new ValidationErrors();
        rules.GetMethod("NewPassword", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [errors, "Password", password, "Confirm", password]);
        return !errors.HasAny;
    }

    [Theory(DisplayName = "TC-002 password length boundaries 8 and 100")]
    [InlineData(7, false)]
    [InlineData(8, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Tc002(int length, bool accepted) => Accepts("a1" + new string('x', length - 2)).Should().Be(accepted);
}
