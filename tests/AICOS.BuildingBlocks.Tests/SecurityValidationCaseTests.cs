using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;

namespace AICOS.BuildingBlocks.Tests;

// Approved Test Case IDs from 01_UNIT_TEST_CASE_DESIGN.md (BE-UT-01..03). Oracle: SOURCE CONTRACT
// (03_UNIT_TEST_EXPECTED_RESULTS.md). BE-SEC-003 is NEEDS_CLARIFICATION and is not asserted.
[Trait("TestLevel", "Unit")]
public sealed class SecurityValidationCaseTests
{
    private static readonly Guid Own = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static User Staff() => new(branchId: Own, role: AicosRoles.Cashier);
    private static User Admin() => new(role: AicosRoles.BrandAdmin);

    [Fact(DisplayName = "BE-SEC-001 [N] valid tenant claim returns that tenant")]
    public void Sec001()
    {
        var tenant = Guid.NewGuid();
        TenantScope.Require(new User(tenantId: tenant)).Should().Be(tenant);
    }

    [Fact(DisplayName = "BE-SEC-002 [A] missing tenant claim is forbidden with tenant.required")]
    public void Sec002() =>
        Assert.Throws<ForbiddenException>(() => TenantScope.Require(new User())).ErrorCode.Should().Be("tenant.required");

    [Fact(DisplayName = "BE-SEC-004 [N] staff resolves own branch, BrandAdmin the requested one")]
    public void Sec004()
    {
        BranchAccess.Resolve(Staff(), null).Should().Be(Own);
        BranchAccess.Resolve(Admin(), Other).Should().Be(Other);
    }

    [Fact(DisplayName = "BE-SEC-005 [A] staff asking another branch is forbidden, BrandAdmin without branch is invalid")]
    public void Sec005()
    {
        Assert.Throws<ForbiddenException>(() => BranchAccess.Resolve(Staff(), Other));
        Assert.Throws<ValidationFailedException>(() => BranchAccess.Resolve(Admin(), null));
    }

    [Fact(DisplayName = "BE-SEC-006 [B] filter: BrandAdmin null stays null, staff gets own branch")]
    public void Sec006()
    {
        BranchAccess.ResolveFilter(Admin(), null).Should().BeNull();
        BranchAccess.ResolveFilter(Staff(), null).Should().Be(Own);
    }

    [Fact(DisplayName = "BE-SEC-007 [N] filter: BrandAdmin with explicit branch gets it")]
    public void Sec007() => BranchAccess.ResolveFilter(Admin(), Other).Should().Be(Other);

    [Fact(DisplayName = "BE-SEC-008 [A] EnsureCanAccess allows own branch and refuses a foreign one")]
    public void Sec008()
    {
        BranchAccess.EnsureCanAccess(Staff(), Own);
        Assert.Throws<ForbiddenException>(() => BranchAccess.EnsureCanAccess(Staff(), Other)).ErrorCode.Should().Be("branch.forbidden");
    }

    [Fact(DisplayName = "BE-SEC-009 [A] Resolve refuses a mismatching branch and a BrandAdmin without branch")]
    public void Sec009()
    {
        Assert.Throws<ForbiddenException>(() => BranchAccess.Resolve(Staff(), Other)).ErrorCode.Should().Be("branch.forbidden");
        Assert.Throws<ValidationFailedException>(() => BranchAccess.Resolve(Admin(), null)).Errors.Should().ContainKey("branchId");
    }

    private static ValidationErrors Check(Action<ValidationErrors> rule)
    {
        var errors = new ValidationErrors();
        rule(errors);
        return errors;
    }

    [Fact(DisplayName = "BE-VAL-001 [N] Required accepts a non-blank value within the limit")]
    public void Val001() => Check(e => CommonRules.Required(e, "f", "abc", "F", 10)).HasAny.Should().BeFalse();

    [Theory(DisplayName = "BE-VAL-002 [A] Required rejects null, empty and whitespace")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Val002(string? value) => Check(e => CommonRules.Required(e, "f", value, "F", 10)).Has("f").Should().BeTrue();

    [Fact(DisplayName = "BE-VAL-003 [B] Required accepts max length and rejects max+1")]
    public void Val003()
    {
        Check(e => CommonRules.Required(e, "f", new string('a', 10), "F", 10)).HasAny.Should().BeFalse();
        Check(e => CommonRules.Required(e, "f", new string('a', 11), "F", 10)).Has("f").Should().BeTrue();
    }

    [Theory(DisplayName = "BE-VAL-004 [N] Phone accepts an empty optional value and a valid number")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("+84901234567")]
    public void Val004(string? value) => Check(e => CommonRules.Phone(e, "phone", value)).HasAny.Should().BeFalse();

    [Theory(DisplayName = "BE-VAL-005 [A] Phone rejects a malformed number")]
    [InlineData("1234567")]
    [InlineData("0901-234-567")]
    [InlineData("abcdefgh")]
    public void Val005(string value) => Check(e => CommonRules.Phone(e, "phone", value)).Has("phone").Should().BeTrue();

    [Fact(DisplayName = "BE-VAL-006 [N] Email accepts a well-formed address")]
    public void Val006() => Check(e => CommonRules.Email(e, "email", "a@b.invalid")).HasAny.Should().BeFalse();

    [Theory(DisplayName = "BE-VAL-007 [A] Email rejects blank and malformed values")]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("a@b")]
    [InlineData("a b@c.invalid")]
    public void Val007(string? value) => Check(e => CommonRules.Email(e, "email", value)).Has("email").Should().BeTrue();

    [Fact(DisplayName = "BE-VAL-008 [B] Email accepts 255 characters and rejects 256")]
    public void Val008()
    {
        static string Of(int length) => new string('a', length - "@b.invalid".Length) + "@b.invalid";
        Check(e => CommonRules.Email(e, "email", Of(255))).HasAny.Should().BeFalse();
        Check(e => CommonRules.Email(e, "email", Of(256))).Has("email").Should().BeTrue();
    }

    [Fact(DisplayName = "BE-VAL-009 [A] ThrowIfAny reports field-keyed errors")]
    public void Val009()
    {
        var errors = Check(e => { e.Add("a", "x"); e.Add("a", "y"); e.Add("b", "z"); });
        var thrown = Assert.Throws<ValidationFailedException>(errors.ThrowIfAny);
        thrown.Errors["a"].Should().Equal("x", "y");
        thrown.Errors["b"].Should().Equal("z");
    }

    [Fact(DisplayName = "BE-VAL-010 [N] ThrowIfAny without errors returns")]
    public void Val010() => new ValidationErrors().Invoking(e => e.ThrowIfAny()).Should().NotThrow();

    private sealed class User(Guid? tenantId = null, Guid? branchId = null, string? role = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => null;
        public string? Name => null;
        public string? Role => role;
        public Guid? TenantId => tenantId;
        public Guid? BranchId => branchId;
        public Guid? SessionId => null;
        public bool IsInRole(string expected) => role == expected;
    }
}
