using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;

namespace AICOS.BuildingBlocks.Tests;

public sealed class TenantBranchValidationUnitTests
{
    [Fact]
    public void TenantScope_returns_claimed_tenant()
    {
        var tenantId = Guid.NewGuid();

        TenantScope.Require(new TestUser(tenantId: tenantId)).Should().Be(tenantId);
    }

    [Fact]
    public void TenantScope_denies_user_without_tenant()
    {
        var error = Assert.Throws<ForbiddenException>(() => TenantScope.Require(new TestUser()));

        error.ErrorCode.Should().Be("tenant.required");
    }

    [Fact]
    public void BranchAccess_resolves_brand_admin_requested_branch_and_all_branch_filter()
    {
        var requested = Guid.NewGuid();
        var admin = new TestUser(role: AicosRoles.BrandAdmin);

        BranchAccess.Resolve(admin, requested).Should().Be(requested);
        BranchAccess.ResolveFilter(admin, null).Should().BeNull();
    }

    [Fact]
    public void BranchAccess_requires_brand_admin_branch_for_single_branch_operation()
    {
        var error = Assert.Throws<ValidationFailedException>(
            () => BranchAccess.Resolve(new TestUser(role: AicosRoles.BrandAdmin), null));

        error.Errors.Should().ContainKey("branchId");
    }

    [Fact]
    public void BranchAccess_locks_staff_to_own_branch()
    {
        var own = Guid.NewGuid();
        var other = Guid.NewGuid();
        var staff = new TestUser(role: AicosRoles.Cashier, branchId: own);

        BranchAccess.Resolve(staff, null).Should().Be(own);
        BranchAccess.ResolveFilter(staff, null).Should().Be(own);
        BranchAccess.EnsureCanAccess(staff, own);

        var error = Assert.Throws<ForbiddenException>(() => BranchAccess.Resolve(staff, other));
        error.ErrorCode.Should().Be("branch.forbidden");
        Assert.Throws<ForbiddenException>(() => BranchAccess.EnsureCanAccess(staff, other));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Required_rejects_null_or_whitespace(string? value)
    {
        var errors = new ValidationErrors();

        CommonRules.Required(errors, "name", value, "Name", 4);

        errors.Has("name").Should().BeTrue();
    }

    [Theory]
    [InlineData("abcd", false)]
    [InlineData("abcde", true)]
    [InlineData(" abc ", false)]
    public void Required_enforces_trimmed_maximum_length(string value, bool invalid)
    {
        var errors = new ValidationErrors();

        CommonRules.Required(errors, "name", value, "Name", 4);

        errors.Has("name").Should().Be(invalid);
    }

    [Theory]
    [InlineData("+12345678", false)]
    [InlineData("123456789012345", false)]
    [InlineData("1234567", true)]
    [InlineData("1234 5678", true)]
    [InlineData("", false)]
    public void Phone_accepts_optional_eight_to_fifteen_digit_values(string value, bool invalid)
    {
        var errors = new ValidationErrors();

        CommonRules.Phone(errors, "phone", value);

        errors.Has("phone").Should().Be(invalid);
    }

    [Theory]
    [InlineData("a@b.co", false)]
    [InlineData("", true)]
    [InlineData("not-an-email", true)]
    public void Email_requires_a_source_valid_address(string value, bool invalid)
    {
        var errors = new ValidationErrors();

        CommonRules.Email(errors, "email", value);

        errors.Has("email").Should().Be(invalid);
    }

    [Fact]
    public void ThrowIfAny_throws_only_when_errors_exist()
    {
        new ValidationErrors().Invoking(errors => errors.ThrowIfAny()).Should().NotThrow();

        var errors = new ValidationErrors();
        errors.Add("field", "invalid");
        var error = Assert.Throws<ValidationFailedException>(() => errors.ThrowIfAny());
        error.Errors["field"].Should().ContainSingle().Which.Should().Be("invalid");
    }

    private sealed class TestUser(
        Guid? tenantId = null,
        Guid? branchId = null,
        string? role = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => null;
        public string? Name => null;
        public string? Role => role;
        public Guid? TenantId => tenantId;
        public Guid? BranchId => branchId;
        public Guid? SessionId => null;
        public bool IsInRole(string expectedRole) => role == expectedRole;
    }
}
