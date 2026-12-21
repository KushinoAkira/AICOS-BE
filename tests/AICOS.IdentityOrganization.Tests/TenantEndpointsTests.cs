using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Persistence;
using AICOS.BuildingBlocks.Security;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Features.Auth;
using AICOS.IdentityOrganization.Api.Features.Branches;
using AICOS.IdentityOrganization.Api.Features.Subscriptions;
using AICOS.IdentityOrganization.Api.Features.Tenants;
using AICOS.IdentityOrganization.Api.Features.Users;
using AICOS.IdentityOrganization.Api.Infrastructure;

namespace AICOS.IdentityOrganization.Tests;

/// <summary>UC-05 tenants, plus the tenant isolation (BR-04) and role scoping (BR-05, BR-06, BR-07) built on them.</summary>
public sealed class TenantEndpointsTests : IDisposable
{
    private const string Tenants = "/api/v1/identity/tenants";
    private const string Users = "/api/v1/identity/users";
    private const string Branches = "/api/v1/identity/branches";
    private const string Auth = "/api/v1/identity/auth";
    private const string Password = "Temp1234";
    private static readonly JsonSerializerOptions Json = AuthEndpointsTests.Json;

    private readonly IdentityApiFactory _factory = new();
    private readonly HttpClient _superAdmin;

    public TenantEndpointsTests() => _superAdmin = _factory.CreateClientAs(AicosRoles.SuperAdmin);

    public void Dispose() => _factory.Dispose();

    // ------------------------------------------------------------------ UC-05
    [Fact]
    public async Task SuperAdmin_creates_a_tenant_with_its_first_brand_admin_who_can_log_in_once_the_plan_is_paid()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com", open: false);

        tenant.Status.Should().Be(TenantStatus.AwaitingPayment);
        await ExpectLoginRejectedAsync("admin@acme.com", "tenant.awaiting_payment");
        (await _superAdmin.PatchAsJsonAsync($"{Tenants}/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Active), Json))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);                                   // only a payment opens it

        await PayAsync(tenant.Id);

        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Tenants}/{tenant.Id}", Json))!.Status.Should().Be(TenantStatus.Active);
        var login = await LoginAsync("admin@acme.com");
        login.User.Role.Should().Be(AicosRoles.BrandAdmin);
        login.User.TenantId.Should().Be(tenant.Id);
        login.User.MustChangePassword.Should().BeTrue();
    }

    [Fact]
    public async Task Creating_a_tenant_generates_the_brand_admin_password_and_mails_it()
    {
        var response = await _superAdmin.PostAsJsonAsync(Tenants,
            new CreateTenantRequest("Mail", "mailbrand", new FirstAdminRequest("Chủ quán", "owner@mailbrand.com", "0901234567", "Ignored1234")), Json);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var raw = await response.Content.ReadAsStringAsync();
        var generated = GeneratedPasswordFor("owner@mailbrand.com");

        raw.Should().NotContain(generated).And.NotContain("Ignored1234");
        generated.Should().NotBe("Ignored1234");
        TemporaryPassword.Generate().Length.Should().Be(TemporaryPassword.DefaultLength);
        var mail = _factory.Emails.Messages.Last(m => m.To == "owner@mailbrand.com");
        mail.Subject.Should().Contain("Tài khoản quản trị");
        mail.TextBody.Should().Contain("Mail").And.Contain("owner@mailbrand.com").And.Contain("đổi mật khẩu");
        mail.HtmlBody.Should().Contain(System.Net.WebUtility.HtmlEncode(generated));
        (await response.Content.ReadFromJsonAsync<TenantResponse>(Json))!.OwnerCredentialsEmailed.Should().BeTrue();

        _generated["owner@mailbrand.com"] = generated;
        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Tenants}?search=mailbrand", Json))!.Items.Single();
        _factory.Open(tenant.Id);
        (await LoginAsync("owner@mailbrand.com")).User.MustChangePassword.Should().BeTrue();
        (await _factory.CreateClient().PostAsJsonAsync($"{Auth}/login", new LoginRequest("owner@mailbrand.com", "Ignored1234"), Json))
            .StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public void The_brand_admin_mail_links_to_the_staff_login_page_when_the_app_address_is_known()
    {
        var with = EmailTemplates.BrandAdminCreated("a@b.com", "A", "Quán <x>", "https://app.example.com/", "Pw12345678!a");
        with.TextBody.Should().Contain("https://app.example.com/staff-login").And.Contain("Pw12345678!a");
        with.HtmlBody.Should().Contain("Quán &lt;x&gt;").And.NotContain("Quán <x>");
        EmailTemplates.BrandAdminCreated("a@b.com", "A", "Q", null, "Pw12345678!a").TextBody.Should().NotContain("staff-login");
    }

    [Fact]
    public async Task A_mail_failure_does_not_undo_the_tenant_and_is_reported()
    {
        _factory.Emails.Fail = new InvalidOperationException("smtp down");
        try
        {
            var response = await _superAdmin.PostAsJsonAsync(Tenants, NewTenant("nomail", "owner@nomail.com"), Json);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            (await response.Content.ReadFromJsonAsync<TenantResponse>(Json))!.OwnerCredentialsEmailed.Should().BeFalse();
        }
        finally
        {
            _factory.Emails.Fail = null;
        }

        (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Tenants}?search=nomail", Json))!.Items.Should().ContainSingle();
    }

    [Fact]
    public void Generated_passwords_are_strong_unambiguous_and_different_each_time()
    {
        var batch = Enumerable.Range(0, 200).Select(_ => TemporaryPassword.Generate()).ToList();
        batch.Distinct().Count().Should().Be(200);
        foreach (var p in batch)
        {
            p.Should().HaveLength(12);
            p.Any(char.IsUpper).Should().BeTrue();
            p.Any(char.IsLower).Should().BeTrue();
            p.Any(char.IsDigit).Should().BeTrue();
            p.Any(c => "@#$%&*!?".Contains(c)).Should().BeTrue();
            p.IndexOfAny(['0', 'O', 'o', '1', 'l', 'I']).Should().Be(-1);
        }
    }

    [Fact]
    public async Task Tenant_code_must_be_unique_and_well_formed()
    {
        await CreateTenantAsync("acme", "admin@acme.com");

        (await _superAdmin.PostAsJsonAsync(Tenants, NewTenant("ACME", "other@acme.com"), Json))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _superAdmin.PostAsJsonAsync(Tenants, NewTenant("1 bad code", "x@acme.com"), Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _superAdmin.PostAsJsonAsync(Tenants, new CreateTenantRequest("No admin", "noadmin", null), Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(AicosRoles.BrandAdmin)]
    [InlineData(AicosRoles.BranchManager)]
    [InlineData(AicosRoles.Customer)]
    public async Task Only_the_super_admin_manages_tenants(string role)
    {
        using var client = _factory.CreateClientAs(role);

        (await client.GetAsync(Tenants)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(Tenants, NewTenant("hack", "h@h.com"), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Tenant_answers_carry_the_current_plan_and_the_branch_count()
    {
        var plan = await _superAdmin.PostAsJsonAsync("/api/v1/identity/subscription-plans", new PlanRequest("Plan tenant-stats", "Basic", 100_000, BillingPeriod.Monthly, 3, 10, null), Json);
        plan.EnsureSuccessStatusCode();
        var planId = (await plan.Content.ReadFromJsonAsync<PlanResponse>(Json))!.Id;
        var created = await _superAdmin.PostAsJsonAsync(Tenants,
            new CreateTenantRequest("Stats", "stats", new FirstAdminRequest("Owner", "owner@stats.com", null, Password), planId), Json);
        created.EnsureSuccessStatusCode();
        var tenant = (await created.Content.ReadFromJsonAsync<TenantResponse>(Json))!;
        tenant.PlanId.Should().Be(planId);
        tenant.PlanName.Should().Be("Plan tenant-stats");
        tenant.BranchCount.Should().Be(0);

        var admin = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: tenant.Id);
        await CreateBranchAsync(admin, "Quan 1");
        await CreateBranchAsync(admin, "Quan 2");
        var other = await CreateTenantAsync("nostats", "owner@nostats.com", plan: false);

        var list = await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Tenants}?search=stats", Json);
        list!.Items.Single(t => t.Id == tenant.Id).BranchCount.Should().Be(2);
        var withoutPlan = list.Items.Single(t => t.Id == other.Id);
        withoutPlan.PlanId.Should().BeNull();
        withoutPlan.BranchCount.Should().Be(0);
        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Tenants}/{tenant.Id}", Json))!.BranchCount.Should().Be(2);
    }

    [Fact]
    public async Task Super_admin_lists_gets_and_renames_tenants()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com");

        var list = await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Tenants}?search=acme", Json);
        list!.Items.Should().ContainSingle(t => t.Id == tenant.Id);

        var renamed = await _superAdmin.PutAsJsonAsync($"{Tenants}/{tenant.Id}", new UpdateTenantRequest("Acme Coffee"), Json);
        (await renamed.Content.ReadFromJsonAsync<TenantResponse>(Json))!.Name.Should().Be("Acme Coffee");
    }

    // ------------------------------------------------------------------ BR-07
    [Fact]
    public async Task Suspending_a_tenant_blocks_login_and_refresh_for_its_users()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com");
        var session = await LoginAsync("admin@acme.com");

        var suspend = await _superAdmin.PatchAsJsonAsync($"{Tenants}/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Suspended), Json);
        suspend.StatusCode.Should().Be(HttpStatusCode.OK);

        await ExpectLoginRejectedAsync("admin@acme.com", "tenant.suspended");
        var refresh = await _factory.CreateClient().PostAsJsonAsync($"{Auth}/refresh", new RefreshTokenRequest(session.RefreshToken), Json);
        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized); // sessions were revoked

        await _superAdmin.PatchAsJsonAsync($"{Tenants}/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Active), Json);
        (await LoginAsync("admin@acme.com")).User.Email.Should().Be("admin@acme.com");
    }

    // ------------------------------------------------------------------ BR-72
    [Fact]
    public async Task A_customer_account_belongs_to_no_brand_and_a_suspended_brand_does_not_stop_it_signing_in()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com");
        using var anonymous = _factory.CreateClient();

        var signedUp = await AuthEndpointsTests.SignUpAsync(anonymous, _factory, "a@x.com", Password, "A");
        signedUp.User.TenantId.Should().BeNull();

        await _superAdmin.PatchAsJsonAsync($"{Tenants}/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Suspended), Json);
        (await LoginAsync("a@x.com")).User.Email.Should().Be("a@x.com");
    }

    // ------------------------------------------------------------------ BR-04 tenant isolation
    [Fact]
    public async Task A_brand_admin_cannot_see_or_touch_another_tenants_branches_and_users()
    {
        var a = await CreateTenantAsync("brand-a", "a@a.com");
        var b = await CreateTenantAsync("brand-b", "b@b.com");
        using var adminA = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: a.Id);
        using var adminB = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: b.Id);

        var branchA = await CreateBranchAsync(adminA, "Chi nhánh A");
        var staffA = await CreateUserAsync(adminA, "cashier@a.com", AicosRoles.Cashier, branchA.Id);

        // B has no branch/users of A, and cannot reach them by id.
        (await adminB.GetFromJsonAsync<PagedResponse<BranchResponse>>(Branches, Json))!.Items.Should().BeEmpty();
        (await adminB.GetAsync($"{Branches}/{branchA.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminB.PutAsJsonAsync($"{Branches}/{branchA.Id}", new BranchRequest("Hack", null, null, null, null), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminB.GetAsync($"{Users}/{staffA.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminB.PatchAsJsonAsync($"{Users}/{staffA.Id}/status", new ChangeUserStatusRequest(UserStatus.Locked), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // B cannot assign its staff to A's branch.
        var cross = await adminB.PostAsJsonAsync(Users,
            new CreateUserRequest("X", "x@b.com", null, null, Password, AicosRoles.Cashier, branchA.Id), Json);
        cross.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_same_branch_name_can_exist_in_two_tenants()
    {
        var a = await CreateTenantAsync("brand-a", "a@a.com");
        var b = await CreateTenantAsync("brand-b", "b@b.com");
        using var adminA = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: a.Id);
        using var adminB = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: b.Id);

        await CreateBranchAsync(adminA, "Nguyễn Huệ");
        await CreateBranchAsync(adminB, "Nguyễn Huệ");

        (await adminA.PostAsJsonAsync(Branches, new BranchRequest("nguyễn huệ", null, null, null, null), Json))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Active_branches_are_listed_per_brand_code()
    {
        var a = await CreateTenantAsync("brand-a", "a@a.com");
        var b = await CreateTenantAsync("brand-b", "b@b.com");
        using var adminA = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: a.Id);
        using var adminB = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: b.Id);
        await CreateBranchAsync(adminA, "Only A");
        await CreateBranchAsync(adminB, "Only B");
        using var anonymous = _factory.CreateClient();

        var forA = await anonymous.GetFromJsonAsync<List<BranchResponse>>($"{Branches}/active?tenantCode=brand-a", Json);
        forA!.Select(x => x.Name).Should().Equal("Only A");
        (await anonymous.GetAsync($"{Branches}/active")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_signed_in_user_gets_the_active_branches_of_their_own_brand_without_naming_it()
    {
        var a = await CreateTenantAsync("brand-a", "a@a.com");
        var b = await CreateTenantAsync("brand-b", "b@b.com");
        using var adminA = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: a.Id);
        using var adminB = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: b.Id);
        await CreateBranchAsync(adminA, "Only A");
        var suspended = await CreateBranchAsync(adminA, "Closed A");
        await adminA.PatchAsJsonAsync($"{Branches}/{suspended.Id}/status", new ChangeBranchStatusRequest(BranchStatus.Suspended), Json);
        await CreateBranchAsync(adminB, "Only B");
        using var customerA = _factory.CreateClientAs(AicosRoles.Customer, tenantId: a.Id);

        (await adminA.GetFromJsonAsync<List<BranchResponse>>($"{Branches}/active", Json))!.Select(x => x.Name).Should().Equal("Only A");
        (await adminB.GetFromJsonAsync<List<BranchResponse>>($"{Branches}/active", Json))!.Select(x => x.Name).Should().Equal("Only B");
        (await customerA.GetFromJsonAsync<List<BranchResponse>>($"{Branches}/active", Json))!.Select(x => x.Name).Should().Equal("Only A");
        // Naming another brand still works, as for any visitor: the list is public information.
        (await adminA.GetFromJsonAsync<List<BranchResponse>>($"{Branches}/active?tenantCode=brand-b", Json))!.Select(x => x.Name).Should().Equal("Only B");
        // The Super Admin belongs to no brand: without a brand code there is nothing to list.
        (await _superAdmin.GetAsync($"{Branches}/active")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------------ BR-06
    [Fact]
    public async Task The_super_admin_cannot_read_brand_business_data()
    {
        (await _superAdmin.GetAsync(Users)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _superAdmin.GetAsync(Branches)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ------------------------------------------------------------------ BR-05 branch manager scope
    [Fact]
    public async Task A_branch_manager_manages_only_baristas_and_cashiers_of_their_own_branch()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com");
        using var admin = _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: tenant.Id);
        var own = await CreateBranchAsync(admin, "Own");
        var other = await CreateBranchAsync(admin, "Other");
        var otherStaff = await CreateUserAsync(admin, "other@acme.com", AicosRoles.Cashier, other.Id);
        using var manager = _factory.CreateClientAs(AicosRoles.BranchManager, own.Id, tenantId: tenant.Id);

        // Creates staff of own branch; the branch defaults to their own.
        var created = await manager.PostAsJsonAsync(Users,
            new CreateUserRequest("Bar", "bar@acme.com", null, null, Password, AicosRoles.Barista, null), Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await created.Content.ReadFromJsonAsync<UserResponse>(Json))!.BranchId.Should().Be(own.Id);

        // Cannot hand out management roles, nor staff another branch.
        (await manager.PostAsJsonAsync(Users, new CreateUserRequest("M", "m@acme.com", null, null, Password, AicosRoles.BranchManager, own.Id), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await manager.PostAsJsonAsync(Users, new CreateUserRequest("C", "c@acme.com", null, null, Password, AicosRoles.Cashier, other.Id), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Sees only own-branch staff; the other branch's cashier is invisible and untouchable.
        var visible = await manager.GetFromJsonAsync<PagedResponse<UserResponse>>(Users, Json);
        visible!.Items.Should().OnlyContain(u => u.BranchId == own.Id).And.NotContain(u => u.Id == otherStaff.Id);
        (await manager.GetAsync($"{Users}/{otherStaff.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await manager.DeleteAsync($"{Users}/{otherStaff.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_access_token_carries_the_tenant_claim()
    {
        var tenant = await CreateTenantAsync("acme", "admin@acme.com");
        var login = await LoginAsync("admin@acme.com");

        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(login.AccessToken);
        jwt.Claims.Single(c => c.Type == AicosClaimTypes.TenantId).Value.Should().Be(tenant.Id.ToString());
    }

    // ------------------------------------------------------------------ helpers
    private static CreateTenantRequest NewTenant(string code, string adminEmail) =>
        new($"Brand {code}", code, new FirstAdminRequest("Brand Owner", adminEmail, "0901234567", Password));

    /// <summary>A new brand waits for its payment; <paramref name="open"/> pays its plan (or opens it, without a plan) so its users can work.</summary>
    private async Task<TenantResponse> CreateTenantAsync(string code, string adminEmail, bool plan = true, bool open = true)
    {
        var response = await _superAdmin.PostAsJsonAsync(Tenants, NewTenant(code, adminEmail), Json);
        response.EnsureSuccessStatusCode();
        var tenant = (await response.Content.ReadFromJsonAsync<TenantResponse>(Json))!;
        _generated[adminEmail] = GeneratedPasswordFor(adminEmail);
        if (plan)
        {
            _factory.GivePlan(tenant.Id);
        }

        if (open)
        {
            if (plan)
            {
                await PayAsync(tenant.Id);
            }
            else
            {
                _factory.Open(tenant.Id);
            }
        }

        return tenant;
    }

    /// <summary>The Super Admin records the payment of the plan (the test plan costs 100,000).</summary>
    private async Task PayAsync(Guid tenantId) =>
        (await _superAdmin.PostAsJsonAsync($"{Tenants}/{tenantId}/subscription/payments", new { amount = 100_000, method = "BankTransfer", reference = "FT-TEST" }, Json))
            .EnsureSuccessStatusCode();

    [Fact]
    public async Task The_super_admin_soft_deletes_a_tenant_its_users_cannot_sign_in_and_it_leaves_the_list()
    {
        var tenant = await CreateTenantAsync("gone", "owner@gone.com");
        var session = await LoginAsync("owner@gone.com");

        (await _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: tenant.Id).DeleteAsync($"{Tenants}/{tenant.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _superAdmin.DeleteAsync($"{Tenants}/{tenant.Id}?reason=Test%20data")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await ExpectLoginRejectedAsync("owner@gone.com", "tenant.deleted");
        (await _factory.CreateClient().PostAsJsonAsync($"{Auth}/refresh", new RefreshTokenRequest(session.RefreshToken), Json)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>(Tenants, Json))!.Items.Should().NotContain(t => t.Id == tenant.Id);
        (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Tenants}?status=Deleted", Json))!.Items.Should().ContainSingle(t => t.Id == tenant.Id);
        (await _superAdmin.DeleteAsync($"{Tenants}/{tenant.Id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _superAdmin.PatchAsJsonAsync($"{Tenants}/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Active), Json)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _superAdmin.PostAsJsonAsync(Tenants, NewTenant("gone", "x@gone.com"), Json)).StatusCode.Should().Be(HttpStatusCode.Conflict);   // the code stays taken
    }

    private static async Task<BranchResponse> CreateBranchAsync(HttpClient admin, string name)
    {
        var response = await admin.PostAsJsonAsync(Branches, new BranchRequest(name, null, null, null, null), Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<BranchResponse>(Json))!;
    }

    private static async Task<UserResponse> CreateUserAsync(HttpClient admin, string email, string role, Guid? branchId)
    {
        var response = await admin.PostAsJsonAsync(Users, new CreateUserRequest("Staff", email, null, null, Password, role, branchId), Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UserResponse>(Json))!;
    }

    private readonly Dictionary<string, string> _generated = new();

    private string GeneratedPasswordFor(string email) =>
        System.Text.RegularExpressions.Regex.Match(_factory.Emails.Sent.Last(m => m.To == email).Body, @"Mật khẩu tạm: (\S+)").Groups[1].Value;

    private async Task<AuthResponse> LoginAsync(string login)
    {
        var response = await _factory.CreateClient().PostAsJsonAsync($"{Auth}/login", new LoginRequest(login, _generated.GetValueOrDefault(login, Password)), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
    }

    private async Task ExpectLoginRejectedAsync(string login, string errorCode)
    {
        var response = await _factory.CreateClient().PostAsJsonAsync($"{Auth}/login", new LoginRequest(login, _generated.GetValueOrDefault(login, Password)), Json);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString().Should().Be(errorCode);
    }
}
