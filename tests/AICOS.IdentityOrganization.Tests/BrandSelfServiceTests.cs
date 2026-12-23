using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Persistence;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Infrastructure;
using AICOS.IdentityOrganization.Api.Features.Auth;
using AICOS.IdentityOrganization.Api.Features.Branches;
using AICOS.IdentityOrganization.Api.Features.Subscriptions;
using AICOS.IdentityOrganization.Api.Features.Tenants;
using AICOS.IdentityOrganization.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.IdentityOrganization.Tests;

/// <summary>Self-service brands (register, Pending to Approved or Rejected), the public page of a brand, the profile and the contact form. All of it lives in the database.</summary>
public sealed class LogoPictureTests : IDisposable
{
    private readonly IdentityApiFactory _factory = new() { SeedPlan = false };

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_small_picture_is_kept_as_the_logo_but_other_data_urls_are_refused()
    {
        using var admin = _factory.CreateClientAs(AicosRoles.BrandAdmin);
        const string picture = "data:image/png;base64,iVBORw0KGgo=";

        var saved = await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest("Quán", picture, "#C97B4A", null), AuthEndpointsTests.Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadFromJsonAsync<BrandProfileResponse>(AuthEndpointsTests.Json))!.LogoUrl.Should().Be(picture);

        (await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest(null, "data:text/html;base64,AAAA", null, null), AuthEndpointsTests.Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest(null, "data:image/png;base64," + new string('A', 200_001), null, null), AuthEndpointsTests.Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_brand_admin_renames_the_brand_and_the_code_stays()
    {
        using var admin = _factory.CreateClientAs(AicosRoles.BrandAdmin);
        var before = (await admin.GetFromJsonAsync<BrandProfileResponse>("/api/v1/identity/brand/profile", AuthEndpointsTests.Json))!;

        var renamed = await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest(null, null, null, null, "  Cà Phê Phố  "), AuthEndpointsTests.Json);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await renamed.Content.ReadFromJsonAsync<BrandProfileResponse>(AuthEndpointsTests.Json))!;
        (after.Name, after.Code).Should().Be(("Cà Phê Phố", before.Code));

        (await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest(null, null, null, null, "X"), AuthEndpointsTests.Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/v1/identity/brand/profile", new BrandProfileRequest("Mô tả", null, null, null), AuthEndpointsTests.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<BrandProfileResponse>("/api/v1/identity/brand/profile", AuthEndpointsTests.Json))!.Name.Should().Be("Cà Phê Phố"); // left out: kept
    }
}

public sealed class BrandSelfServiceTests : IDisposable
{
    private const string Base = "/api/v1/identity";
    private const string Password = "Brand1234";
    private static readonly JsonSerializerOptions Json = AuthEndpointsTests.Json;

    private readonly IdentityApiFactory _factory = new() { SeedPlan = false };
    private readonly HttpClient _anonymous;
    private readonly HttpClient _superAdmin;

    public BrandSelfServiceTests()
    {
        _anonymous = _factory.CreateClient();
        _superAdmin = _factory.CreateClientAs(AicosRoles.SuperAdmin);
    }

    public void Dispose() => _factory.Dispose();

    private static RegisterBrandRequest Registration(string code = "cafe-sai-gon", string email = "owner@cafesaigon.vn", string password = Password, string? confirm = null) =>
        new("Cafe Sài Gòn", code, "Nguyễn Văn Chủ", email, "0901234567", password, confirm ?? password, "Quán cà phê rang xay");

    private Task<HttpResponseMessage> RegisterAsync(RegisterBrandRequest? request = null) =>
        RegisterWithCodeAsync(_anonymous, _factory, request ?? Registration());

    /// <summary>The owner first asks for the code of the email, then registers with it (the code is read from the captured mail).</summary>
    public static async Task<HttpResponseMessage> RegisterWithCodeAsync(HttpClient anonymous, IdentityApiFactory factory, RegisterBrandRequest request)
    {
        if (request.VerificationCode is null && !string.IsNullOrWhiteSpace(request.Email))
        {
            var sent = await anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest(request.Email, request.OwnerFullName), Json);
            if (sent.StatusCode == HttpStatusCode.Conflict)
            {
                return sent;                                                                       // the address already has an account
            }

            if (sent.IsSuccessStatusCode)
            {
                request = request with { VerificationCode = factory.Emails.LastCodeFor(request.Email.Trim().ToLowerInvariant()) };
            }
        }

        return await anonymous.PostAsJsonAsync($"{Base}/auth/register-brand", request, Json);
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string password = Password) =>
        _anonymous.PostAsJsonAsync($"{Base}/auth/login", new LoginRequest(email, password), Json);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();

    private async Task<TenantResponse> RegisterOkAsync(string code = "cafe-sai-gon", string email = "owner@cafesaigon.vn")
    {
        var response = await RegisterAsync(Registration(code, email));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var tenants = await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?search={code}", Json);
        return tenants!.Items.Single();
    }

    private async Task<TenantStatus> StatusInDatabaseAsync(string code)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Tenants.Where(t => t.Code == code).Select(t => t.Status).SingleAsync();
    }

    // ------------------------------------------------------------------ registration
    [Fact]
    public async Task An_owner_registers_a_brand_that_waits_for_approval_and_cannot_sign_in_yet()
    {
        var response = await RegisterAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("status").GetString(), body.GetProperty("code").GetString()).Should().Be(("Pending", "cafe-sai-gon"));
        body.TryGetProperty("accessToken", out _).Should().BeFalse();                                   // no session before approval
        (await StatusInDatabaseAsync("cafe-sai-gon")).Should().Be(TenantStatus.Pending);

        var login = await LoginAsync("owner@cafesaigon.vn");
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(login)).Should().Be("tenant.pending_approval");
        (await _anonymous.GetAsync($"{Base}/public/brands/cafe-sai-gon")).StatusCode.Should().Be(HttpStatusCode.NotFound);   // a pending brand has no public page
        _factory.Emails.Sent.Last().To.Should().Be("owner@cafesaigon.vn");
        _factory.Emails.Sent.Last().Subject.Should().Contain("Tài khoản đã được tạo");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>();
        var owner = await db.Users.SingleAsync(u => u.Email == "owner@cafesaigon.vn");
        (owner.Role, owner.TenantId).Should().Be((AicosRoles.BrandAdmin, (await db.Tenants.SingleAsync(t => t.Code == "cafe-sai-gon")).Id));
        owner.PasswordHash.Should().NotContain(Password);                                              // only the hash is stored
    }

    [Fact]
    public async Task A_registration_is_checked()
    {
        (await RegisterAsync(Registration(code: "x"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);                                          // code too short
        (await RegisterAsync(Registration(code: "1abc"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);                                      // must start with a letter
        (await RegisterAsync(Registration(email: "not-an-email"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterAsync(Registration(password: "short"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterAsync(Registration(confirm: "Different1234"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterAsync(new RegisterBrandRequest(null, null, null, null, null, null, null, null))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterAsync(Registration() with { Description = new string('x', 501) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Tenants.CountAsync()).Should().Be(1);   // only the seeded test brand
    }

    [Fact]
    public async Task A_brand_code_or_an_owner_email_that_is_taken_is_refused()
    {
        await RegisterOkAsync();

        var sameCode = await RegisterAsync(Registration(email: "other@example.com"));
        var sameEmail = await RegisterAsync(Registration(code: "another-brand"));
        var seededCode = await RegisterAsync(Registration(code: IdentityApiFactory.TenantCode, email: "third@example.com"));

        sameCode.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(sameCode)).Should().Be("tenant.duplicate_code");
        sameEmail.StatusCode.Should().Be(HttpStatusCode.Conflict);
        seededCode.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Tenants.AnyAsync(t => t.Code == "another-brand")).Should().BeFalse();   // nothing half-created
    }

    [Fact]
    public async Task A_taken_brand_code_is_refused_in_Vietnamese_before_a_code_is_mailed()
    {
        await RegisterOkAsync();

        var taken = await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("other@example.com", "Chủ", "cafe-sai-gon"), Json);
        var free = await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("other@example.com", "Chủ", "quan-moi"), Json);

        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(taken)).Should().Be("tenant.duplicate_code");
        (await taken.Content.ReadAsStringAsync()).Should().Contain("Mã thương hiệu 'cafe-sai-gon' đã được sử dụng");
        free.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task An_unverified_account_left_behind_by_an_unfinished_sign_up_does_not_block_the_brand_registration()
    {
        var left = await _anonymous.PostAsJsonAsync($"{Base}/auth/register", new { fullName = "Chủ", email = "owner@cafesaigon.vn", password = Password, confirmPassword = Password }, Json);
        left.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var tenant = await RegisterOkAsync();

        tenant.Code.Should().Be("cafe-sai-gon");
        using var scope = _factory.Services.CreateScope();
        var users = await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Users.IgnoreQueryFilters().Where(u => u.Email == "owner@cafesaigon.vn").ToListAsync();
        users.Should().ContainSingle().Which.TenantId.Should().Be(tenant.Id);
    }

    [Fact]
    public async Task A_refused_registration_leaves_neither_a_brand_nor_an_account_behind()
    {
        await RegisterOkAsync();

        var refused = await RegisterAsync(Registration("cafe-sai-gon", "second@example.com"));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "second@example.com")).Should().BeFalse();
        (await RegisterAsync(Registration("quan-moi", "second@example.com"))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    // ------------------------------------------------------------------ the decision of the super admin
    [Fact]
    public async Task The_super_admin_sees_the_pending_registrations_and_approves_one()
    {
        var tenant = await RegisterOkAsync();
        var pending = await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json);
        pending!.Items.Select(t => t.Code).Should().Equal("cafe-sai-gon");

        var listed = await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/tenants?status=Pending", Json);
        listed.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == tenant.Id).GetProperty("ownerEmail").GetString().Should().Be("owner@cafesaigon.vn");
        _factory.Events.Published.OfType<BrandRegisteredEvent>().Should().ContainSingle(e => e.TenantId == tenant.Id);

        var approved = await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { });

        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await approved.Content.ReadFromJsonAsync<TenantResponse>(Json))!.Status.Should().Be(TenantStatus.AwaitingPayment);
        (await LoginAsync("owner@cafesaigon.vn")).StatusCode.Should().Be(HttpStatusCode.Forbidden);       // waits for its payment
        _factory.Open(tenant.Id);
        (await LoginAsync("owner@cafesaigon.vn")).StatusCode.Should().Be(HttpStatusCode.OK);              // now the owner can sign in
        (await _anonymous.GetAsync($"{Base}/public/brands/cafe-sai-gon")).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Emails.Sent.Last().Subject.Should().Contain("đã được duyệt");

        var audit = await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/audit-logs?pageSize=50");
        audit.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).Should().Contain(["tenant.registered", "tenant.approved"]);
        (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);   // decided once
    }

    [Fact]
    public async Task A_rejected_registration_needs_a_reason_and_stays_closed()
    {
        var tenant = await RegisterOkAsync();

        (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/reject", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var rejected = await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/reject", new { reason = "Thông tin không hợp lệ" });

        rejected.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusInDatabaseAsync("cafe-sai-gon")).Should().Be(TenantStatus.Rejected);
        var login = await LoginAsync("owner@cafesaigon.vn");
        (login.StatusCode, await ErrorCodeAsync(login)).Should().Be((HttpStatusCode.Forbidden, "tenant.rejected"));
        (await _anonymous.GetAsync($"{Base}/public/brands/cafe-sai-gon")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _factory.Emails.Sent.Last().Body.Should().Contain("Thông tin không hợp lệ");
        (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/reject", new { reason = "again" }))).Should().Be("tenant.not_pending");
    }

    [Fact]
    public async Task A_registration_cannot_be_activated_by_the_plain_status_change_and_only_the_super_admin_decides()
    {
        var tenant = await RegisterOkAsync();

        var patch = await _superAdmin.PatchAsJsonAsync($"{Base}/tenants/{tenant.Id}/status", new ChangeTenantStatusRequest(TenantStatus.Active), Json);
        patch.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(patch)).Should().Be("tenant.use_review");
        (await _superAdmin.PatchAsJsonAsync($"{Base}/tenants/{IdentityApiFactory.TenantId}/status", new ChangeTenantStatusRequest(TenantStatus.Pending), Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        foreach (var role in new[] { AicosRoles.BrandAdmin, AicosRoles.BranchManager, AicosRoles.Customer })
        {
            using var other = _factory.CreateClientAs(role);
            (await other.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await other.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/reject", new { reason = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await _anonymous.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StatusInDatabaseAsync("cafe-sai-gon")).Should().Be(TenantStatus.Pending);
    }

    [Fact]
    public async Task A_brand_registered_from_the_pricing_page_gets_its_plan_on_approval_and_opens_when_the_payment_is_recorded()
    {
        var plan = await (await _superAdmin.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Gói Quán", "Basic", 490_000, BillingPeriod.Monthly, 1, 10, null), Json)).Content.ReadFromJsonAsync<PlanResponse>(Json);
        (await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", null, "Brand1234", "Brand1234", null, Guid.NewGuid(), "SIM-1"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // unknown plan
        (await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", null, "Brand1234", "Brand1234", null, plan!.Id, "SIM-ABC123"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");
        (tenant.RequestedPlanId, tenant.PaymentClaimReference).Should().Be((plan.Id, "SIM-ABC123"));

        var approved = (await (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).Content.ReadFromJsonAsync<TenantResponse>(Json))!;
        (approved.Status, approved.PlanName).Should().Be((TenantStatus.AwaitingPayment, "Gói Quán"));
        (await LoginAsync("x@example.com")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/subscription/payments", new { amount = 490_000, method = "BankTransfer", reference = "SIM-ABC123" }, Json)).EnsureSuccessStatusCode();

        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{tenant.Id}", Json))!.Status.Should().Be(TenantStatus.Active);
        (await LoginAsync("x@example.com")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_email_must_be_verified_with_the_mailed_code_before_a_registration_is_saved()
    {
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand", Registration(), Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // no code at all
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("not-an-email"), Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var sent = await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("owner@cafesaigon.vn", "Chủ"), Json);
        sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var mail = _factory.Emails.Messages.Last(m => m.To == "owner@cafesaigon.vn");
        mail.Subject.Should().Contain("Mã xác thực");
        var good = _factory.Emails.LastCodeFor("owner@cafesaigon.vn");
        var wrong = good == "000000" ? "111111" : "000000";

        var refused = await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand", Registration() with { VerificationCode = wrong }, Json);
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodeAsync(refused)).Should().Be("auth.verification_code_invalid");
        using (var scope = _factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().Tenants.AnyAsync(t => t.Code == "cafe-sai-gon")).Should().BeFalse();   // nothing saved
        }

        var again = await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("owner@cafesaigon.vn"), Json);
        again.StatusCode.Should().Be(HttpStatusCode.Accepted);                                              // inside the resend delay: no second mail
        _factory.Emails.Messages.Count(m => m.To == "owner@cafesaigon.vn").Should().Be(1);

        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand", Registration() with { VerificationCode = good }, Json)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand", Registration(code: "other-brand") with { VerificationCode = good }, Json)).StatusCode.Should().NotBe(HttpStatusCode.Created);   // a code is used once
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("owner@cafesaigon.vn"), Json)).StatusCode.Should().Be(HttpStatusCode.Conflict);   // the address is taken now
        (await LoginAsync("owner@cafesaigon.vn")).StatusCode.Should().Be(HttpStatusCode.Forbidden);         // typed password works, brand awaits approval
    }

    [Fact]
    public async Task A_registration_is_saved_before_the_payment_and_the_payment_is_attached_afterwards()
    {
        _factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SubscriptionOptions>>().Value.RequirePlanPayment = true;
        var plan = await NewPlanAsync();
        Task<HttpResponseMessage> Save(string name = "Quán X") => RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest(name, "quan-x", "Chủ", "x@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));

        var saved = await Save();
        saved.StatusCode.Should().Be(HttpStatusCode.Created);
        var registration = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!;
        var again = await Save("Quán X mới");
        again.StatusCode.Should().Be(HttpStatusCode.Created);                                              // the owner came back before paying
        (await again.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId.Should().Be(registration.TenantId);
        var pending = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");
        (pending.Name, pending.PaymentClaimReference).Should().Be(("Quán X mới", null));
        (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?search=quan-x", Json))!.Items.Should().ContainSingle();

        const string reference = "9007199254000009";
        Task<HttpResponseMessage> Attach(string email) => _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/payment", new AttachBrandPaymentRequest(registration.TenantId, email, reference), Json);
        (await Attach("x@example.com")).StatusCode.Should().Be(HttpStatusCode.BadRequest);                  // not paid yet
        _factory.PlanPayments.Set(reference, PlanPaymentState.Paid);
        (await Attach("someone@else.com")).StatusCode.Should().Be(HttpStatusCode.NotFound);                 // not the owner of this registration
        (await Attach("x@example.com")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Attach("x@example.com")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/code", new BrandRegistrationCodeRequest("x@example.com"), Json)).StatusCode.Should().Be(HttpStatusCode.Conflict);   // a paid registration is not rewritten
        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{registration.TenantId}", Json))!.PaymentClaimReference.Should().Be("payos:" + reference);
    }

    [Fact]
    public async Task The_platform_owner_links_a_verified_payment_to_a_registration_that_never_got_it()
    {
        var plan = await NewPlanAsync();
        var saved = await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));
        var tenantId = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId;
        const string reference = "9007199254000021";
        Task<HttpResponseMessage> Reconcile(string value, HttpClient? client = null) => (client ?? _superAdmin).PostAsJsonAsync($"{Base}/tenants/{tenantId}/payment/reconcile", new ReconcilePaymentRequest(value), Json);

        (await Reconcile(reference, _anonymous)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Reconcile(reference)).StatusCode.Should().Be(HttpStatusCode.BadRequest);                     // payOS does not know it: nothing is marked paid
        _factory.PlanPayments.Set(reference, PlanPaymentState.Pending);
        (await Reconcile(reference)).StatusCode.Should().Be(HttpStatusCode.BadRequest);                     // not paid
        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{tenantId}", Json))!.PaymentClaimReference.Should().BeNull();

        var paidAt = new DateTime(2026, 12, 23, 15, 5, 40, DateTimeKind.Utc);
        _factory.PlanPayments.SetPaid(reference, 490_000, paidAt, "FT2612");
        var done = await Reconcile(reference);
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        var tenant = (await done.Content.ReadFromJsonAsync<TenantResponse>(Json))!;
        (tenant.PaymentClaimReference, tenant.PaymentReceivedAmount, tenant.PaymentPaidAtUtc, tenant.PaymentTransactionRef).Should().Be(("payos:" + reference, 490_000m, paidAt, "FT2612"));
        (await Reconcile(reference)).StatusCode.Should().Be(HttpStatusCode.Conflict);                       // linked once
    }

    [Fact]
    public async Task The_server_links_a_payment_by_itself_once_payOS_says_it_was_paid_even_when_nobody_comes_back_to_the_tab()
    {
        var plan = await NewPlanAsync();
        var saved = await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));
        var tenantId = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId;
        const string reference = "9007199254000041";
        Task<HttpResponseMessage> Note(string email, string code) => _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/payment-link", new PaymentLinkRequest(tenantId, email, code), Json);
        async Task<int> RunJobAsync() { await using var scope = _factory.Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<PlanPaymentReconcileJob>().RunAsync(CancellationToken.None); }

        (await Note("someone@else.com", reference)).StatusCode.Should().Be(HttpStatusCode.NotFound);      // not the owner
        (await Note("x@example.com", "FT26357813175406")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Note("x@example.com", reference)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RunJobAsync()).Should().Be(0);                                                              // payOS does not know it yet
        _factory.PlanPayments.Set(reference, PlanPaymentState.Pending);
        (await RunJobAsync()).Should().Be(0);
        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{tenantId}", Json))!.PaymentClaimReference.Should().BeNull();

        _factory.PlanPayments.SetPaid(reference, 490_000, new DateTime(2026, 12, 23, 15, 45, 36, DateTimeKind.Utc), "FT1");
        (await RunJobAsync()).Should().Be(1);
        (await RunJobAsync()).Should().Be(0);                                                              // linked once
        var tenant = (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{tenantId}", Json))!;
        (tenant.PaymentClaimReference, tenant.PaymentReceivedAmount).Should().Be(("payos:" + reference, 490_000m));
    }

    [Fact]
    public async Task Reconcile_without_a_typed_code_uses_the_code_the_registration_page_opened_and_says_why_when_there_is_none()
    {
        var plan = await NewPlanAsync();
        var saved = await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));
        var tenantId = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId;
        Task<HttpResponseMessage> Auto() => _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenantId}/payment/reconcile", new ReconcilePaymentRequest(null), Json);

        var none = await Auto();
        none.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await none.Content.ReadAsStringAsync()).Should().Contain("chưa có mã đơn payOS");

        const string reference = "9007199254000042";
        (await _anonymous.PostAsJsonAsync($"{Base}/auth/register-brand/payment-link", new PaymentLinkRequest(tenantId, "x@example.com", reference), Json)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.PlanPayments.SetPaid(reference, 490_000, new DateTime(2026, 12, 23, 15, 45, 36, DateTimeKind.Utc), "FT2");
        var done = await Auto();
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        (await done.Content.ReadFromJsonAsync<TenantResponse>(Json))!.PaymentClaimReference.Should().Be("payos:" + reference);
    }

    [Fact]
    public async Task A_bank_transaction_code_is_refused_for_reconcile_and_never_stored_as_a_payment()
    {
        var plan = await NewPlanAsync();
        var saved = await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));
        var tenantId = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId;

        var response = await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenantId}/payment/reconcile", new ReconcilePaymentRequest("FT26357813175406"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("mã giao dịch ngân hàng");
        (await _superAdmin.GetFromJsonAsync<TenantResponse>($"{Base}/tenants/{tenantId}", Json))!.PaymentClaimReference.Should().BeNull();
    }

    [Fact]
    public async Task A_typed_reference_that_was_never_verified_is_replaced_by_a_verified_payOS_payment()
    {
        var plan = await NewPlanAsync();
        // The older simulated payment: any text is kept as typed.
        (await RegisterWithCodeAsync(_anonymous, _factory, new RegisterBrandRequest("Quán X", "quan-x", "Chủ", "x@example.com", null, "Brand1234", "Brand1234", null, plan.Id, "FT26357813175406"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");
        tenant.PaymentClaimReference.Should().Be("FT26357813175406");
        const string reference = "9007199254000031";
        _factory.PlanPayments.SetPaid(reference, 490_000, new DateTime(2026, 12, 23, 15, 45, 36, DateTimeKind.Utc), "FT26357813175406");

        var done = await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/payment/reconcile", new ReconcilePaymentRequest(reference), Json);

        done.StatusCode.Should().Be(HttpStatusCode.OK);
        (await done.Content.ReadFromJsonAsync<TenantResponse>(Json))!.PaymentClaimReference.Should().Be("payos:" + reference);
    }

    [Fact]
    public async Task A_payment_already_used_by_another_registration_cannot_be_linked_again()
    {
        var plan = await NewPlanAsync();
        const string reference = "9007199254000022";
        _factory.PlanPayments.Set(reference, PlanPaymentState.Paid);
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.Created);
        var saved = await RegisterWithCodeAsync(_anonymous, _factory,
            new RegisterBrandRequest("Quán Y", "quan-y", "Chủ", "y@example.com", "0901234567", "Brand1234", "Brand1234", null, plan.Id, null, PayLater: true));
        var tenantId = (await saved.Content.ReadFromJsonAsync<RegisterBrandResponse>(Json))!.TenantId;

        var response = await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenantId}/payment/reconcile", new ReconcilePaymentRequest(reference), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("tenant.payment_already_used");
    }

    [Fact]
    public async Task A_registration_that_pays_while_registering_keeps_what_payOS_reported()
    {
        var plan = await NewPlanAsync();
        const string reference = "9007199254000023";
        var paidAt = new DateTime(2026, 12, 23, 15, 5, 40, DateTimeKind.Utc);
        _factory.PlanPayments.SetPaid(reference, 490_000, paidAt, "FT777");
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.Created);

        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");

        (tenant.PaymentReceivedAmount, tenant.PaymentPaidAtUtc, tenant.PaymentTransactionRef).Should().Be((490_000m, paidAt, "FT777"));
    }

    private async Task<PlanResponse> NewPlanAsync(decimal fee = 490_000) =>
        (await (await _superAdmin.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Gói Quán", "Basic", fee, BillingPeriod.Monthly, 1, 10, null), Json)).Content.ReadFromJsonAsync<PlanResponse>(Json))!;

    private Task<HttpResponseMessage> RegisterOnPlanAsync(Guid planId, string? reference, string code = "quan-x", string email = "x@example.com") =>
        RegisterWithCodeAsync(_anonymous, _factory, new RegisterBrandRequest("Quán X", code, "Chủ", email, null, "Brand1234", "Brand1234", null, planId, reference));

    [Fact]
    public async Task A_plan_fee_paid_by_bank_transfer_is_checked_before_the_registration_is_accepted_and_kept_as_confirmed()
    {
        var plan = await NewPlanAsync();
        const string reference = "9007199254000001";

        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // payOS does not know it

        _factory.PlanPayments.Set(reference, PlanPaymentState.Pending);
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // not paid yet

        _factory.PlanPayments.Set(reference, PlanPaymentState.Failed);
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // cancelled or expired

        _factory.PlanPayments.Set(reference, PlanPaymentState.Paid);
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");
        tenant.PaymentClaimReference.Should().Be("payos:" + reference);
    }

    [Fact]
    public async Task Approving_a_brand_whose_fee_was_paid_through_payos_records_the_payment_and_opens_it()
    {
        var plan = await NewPlanAsync();
        const string reference = "9007199254000003";
        _factory.PlanPayments.Set(reference, PlanPaymentState.Paid);
        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = (await _superAdmin.GetFromJsonAsync<PagedResponse<TenantResponse>>($"{Base}/tenants?status=Pending", Json))!.Items.Single(t => t.Code == "quan-x");

        var approved = (await (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).Content.ReadFromJsonAsync<TenantResponse>(Json))!;

        approved.Status.Should().Be(TenantStatus.Active);
        var history = (await _superAdmin.GetFromJsonAsync<PagedResponse<SubscriptionPaymentResponse>>($"{Base}/tenants/{tenant.Id}/subscription/payments", Json))!;
        history.Items.Should().ContainSingle().Which.Should().Match<SubscriptionPaymentResponse>(p => p.Method == "payOS" && p.Amount == 490_000 && p.Reference == "payos:" + reference);
        (await LoginAsync("x@example.com")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_plan_payment_registers_only_one_brand()
    {
        var plan = await NewPlanAsync();
        const string reference = "9007199254000002";
        _factory.PlanPayments.Set(reference, PlanPaymentState.Paid);

        (await RegisterOnPlanAsync(plan.Id, reference)).StatusCode.Should().Be(HttpStatusCode.Created);
        var again = await RegisterOnPlanAsync(plan.Id, reference, "quan-y", "y@example.com");
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(again)).Should().Be("tenant.payment_already_used");
    }

    [Fact]
    public async Task When_the_payment_is_required_a_paid_plan_cannot_be_registered_without_one_but_a_free_plan_can()
    {
        _factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SubscriptionOptions>>().Value.RequirePlanPayment = true;
        var paid = await NewPlanAsync();
        var free = (await (await _superAdmin.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Gói Thử", "Trial", 0, BillingPeriod.Monthly, 1, 3, null), Json)).Content.ReadFromJsonAsync<PlanResponse>(Json))!;

        (await RegisterOnPlanAsync(paid.Id, null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RegisterOnPlanAsync(free.Id, null, "quan-z", "z@example.com")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    // ------------------------------------------------------------------ the profile and the public page
    private async Task<HttpClient> ApprovedBrandAdminAsync()
    {
        var tenant = await RegisterOkAsync();
        (await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{tenant.Id}/approve", new { })).EnsureSuccessStatusCode();
        _factory.Open(tenant.Id);
        return _factory.CreateClientAs(AicosRoles.BrandAdmin, tenantId: tenant.Id);
    }

    [Fact]
    public async Task The_brand_admin_edits_the_profile_and_the_public_page_shows_it_with_the_active_branches()
    {
        var admin = await ApprovedBrandAdminAsync();
        var tenantId = (await admin.GetFromJsonAsync<JsonElement>($"{Base}/brand/profile")).GetProperty("id").GetGuid();
        _factory.GivePlan(tenantId);
        var open = await (await admin.PostAsJsonAsync($"{Base}/branches", new BranchRequest("Quận 1", "1 Lê Lợi", "0901234567", new TimeOnly(7, 0), new TimeOnly(22, 0)), Json)).Content.ReadFromJsonAsync<BranchResponse>(Json);
        var closed = await (await admin.PostAsJsonAsync($"{Base}/branches", new BranchRequest("Quận 3", "3 Nguyễn Du", null, null, null), Json)).Content.ReadFromJsonAsync<BranchResponse>(Json);
        (await admin.PatchAsJsonAsync($"{Base}/branches/{closed!.Id}/status", new ChangeBranchStatusRequest(BranchStatus.Suspended), Json)).EnsureSuccessStatusCode();

        var saved = await admin.PutAsJsonAsync($"{Base}/brand/profile", new BrandProfileRequest("  Cà phê rang xay  ", "https://cdn.example.com/logo.png", "#6f4e37", "#FFF8E7"), Json);

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await _anonymous.GetFromJsonAsync<JsonElement>($"{Base}/public/brands/CAFE-SAI-GON");       // the code is not case sensitive
        page.GetProperty("name").GetString().Should().Be("Cafe Sài Gòn");
        page.GetProperty("description").GetString().Should().Be("Cà phê rang xay");
        page.GetProperty("logoUrl").GetString().Should().Be("https://cdn.example.com/logo.png");
        (page.GetProperty("primaryColor").GetString(), page.GetProperty("secondaryColor").GetString()).Should().Be(("#6F4E37", "#FFF8E7"));
        page.GetProperty("branches").EnumerateArray().Select(b => b.GetProperty("name").GetString()).Should().Equal("Quận 1");
        page.GetProperty("branches")[0].GetProperty("id").GetGuid().Should().Be(open!.Id);
        page.ToString().Should().NotContain(tenantId.ToString());                                            // nothing internal leaks on the public page
        page.TryGetProperty("status", out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_profile_is_checked_and_only_the_own_brand_admin_edits_it()
    {
        var admin = await ApprovedBrandAdminAsync();

        foreach (var bad in new[]
                 {
                     new BrandProfileRequest(null, "javascript:alert(1)", null, null),
                     new BrandProfileRequest(null, "data:text/html;base64,AAAA", null, null),
                     new BrandProfileRequest(null, "ftp://example.com/logo.png", null, null),
                     new BrandProfileRequest(null, "https://user:pass@example.com/logo.png", null, null),
                     new BrandProfileRequest(null, "https://example.com/" + new string('a', 500), null, null),
                     new BrandProfileRequest(null, null, "red", null),
                     new BrandProfileRequest(null, null, null, "#12345"),
                     new BrandProfileRequest(new string('x', 501), null, null, null),
                 })
        {
            (await admin.PutAsJsonAsync($"{Base}/brand/profile", bad, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        foreach (var role in new[] { AicosRoles.BranchManager, AicosRoles.Cashier, AicosRoles.Customer, AicosRoles.SuperAdmin })
        {
            using var other = _factory.CreateClientAs(role);
            (await other.PutAsJsonAsync($"{Base}/brand/profile", new BrandProfileRequest("x", null, null, null), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await _anonymous.GetAsync($"{Base}/brand/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Clearing is allowed: empty values remove the logo and colors.
        (await admin.PutAsJsonAsync($"{Base}/brand/profile", new BrandProfileRequest(null, "", null, ""), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _anonymous.GetFromJsonAsync<JsonElement>($"{Base}/public/brands/cafe-sai-gon")).GetProperty("logoUrl").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_brand_admin_changes_only_their_own_brand_and_a_suspended_brand_disappears_from_the_public()
    {
        var admin = await ApprovedBrandAdminAsync();
        await admin.PutAsJsonAsync($"{Base}/brand/profile", new BrandProfileRequest("Mine", null, null, null), Json);

        var seededProfile = await _factory.CreateClientAs(AicosRoles.BrandAdmin).GetFromJsonAsync<JsonElement>($"{Base}/brand/profile");   // the seeded brand
        seededProfile.GetProperty("code").GetString().Should().Be(IdentityApiFactory.TenantCode);
        seededProfile.GetProperty("description").ValueKind.Should().Be(JsonValueKind.Null);

        var id = (await admin.GetFromJsonAsync<JsonElement>($"{Base}/brand/profile")).GetProperty("id").GetGuid();
        (await _superAdmin.PatchAsJsonAsync($"{Base}/tenants/{id}/status", new ChangeTenantStatusRequest(TenantStatus.Suspended), Json)).EnsureSuccessStatusCode();
        (await _anonymous.GetAsync($"{Base}/public/brands/cafe-sai-gon")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _anonymous.GetAsync($"{Base}/public/brands/does-not-exist")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------------ contact form
    [Fact]
    public async Task The_contact_form_is_stored_in_the_database_and_the_super_admin_reads_and_closes_messages()
    {
        var sent = await _anonymous.PostAsJsonAsync($"{Base}/public/contact",
            new ContactRequest(" Trần Thị Khách ", "khach@example.com", "0912345678", "Hỏi giá", "Cho mình xin báo giá gói Pro."), Json);

        sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using (var scope = _factory.Services.CreateScope())
        {
            var saved = await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().ContactMessages.SingleAsync();
            (saved.FullName, saved.Status, saved.Subject).Should().Be(("Trần Thị Khách", ContactMessageStatus.New, "Hỏi giá"));
        }

        var list = await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/contact-messages?status=New");
        list.GetProperty("totalCount").GetInt32().Should().Be(1);
        var id = list.GetProperty("items")[0].GetProperty("id").GetGuid();
        var handled = await (await _superAdmin.PostAsJsonAsync($"{Base}/contact-messages/{id}/handled", new { note = "Đã gọi, hẹn demo thứ Hai" })).Content.ReadFromJsonAsync<JsonElement>();
        (handled.GetProperty("status").GetString(), handled.GetProperty("note").GetString()).Should().Be(("Handled", "Đã gọi, hẹn demo thứ Hai"));
        (await _superAdmin.PostAsJsonAsync($"{Base}/contact-messages/{id}/handled", new { note = new string('x', 501) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/contact-messages?status=New")).GetProperty("totalCount").GetInt32().Should().Be(0);
        (await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/contact-messages?status=Handled")).GetProperty("totalCount").GetInt32().Should().Be(1);
        (await _superAdmin.PostAsync($"{Base}/contact-messages/{Guid.NewGuid()}/handled", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_contact_form_is_checked_ignores_bots_and_is_read_only_by_the_super_admin()
    {
        var invalid = new[]
        {
            new ContactRequest(null, "a@example.com", null, null, "hi"),
            new ContactRequest("A", "not-an-email", null, null, "hi"),
            new ContactRequest("A", "a@example.com", "abc", null, "hi"),
            new ContactRequest("A", "a@example.com", null, null, ""),
            new ContactRequest("A", "a@example.com", null, null, new string('x', 2001)),
            new ContactRequest("A", "a@example.com", null, new string('x', 151), "hi"),
        };
        foreach (var request in invalid)
        {
            (await _anonymous.PostAsJsonAsync($"{Base}/public/contact", request, Json)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        var bot = await _anonymous.PostAsJsonAsync($"{Base}/public/contact", new ContactRequest("Bot", "bot@example.com", null, null, "buy now", Website: "http://spam.example"), Json);
        bot.StatusCode.Should().Be(HttpStatusCode.Accepted);                                              // the bot is told it worked
        using (var scope = _factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IdentityOrganizationDbContext>().ContactMessages.CountAsync()).Should().Be(0);
        }

        foreach (var role in new[] { AicosRoles.BrandAdmin, AicosRoles.BranchManager, AicosRoles.Customer })
        {
            using var other = _factory.CreateClientAs(role);
            (await other.GetAsync($"{Base}/contact-messages")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await _anonymous.GetAsync($"{Base}/contact-messages")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ------------------------------------------------------------------ the price list on the landing page
    [Fact]
    public async Task The_price_list_at_the_admin_path_is_open_to_everyone_but_shows_only_what_is_on_sale()
    {
        var basic = await (await _superAdmin.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Basic", "Basic", 500_000, BillingPeriod.Monthly, 1, 3, null), Json)).Content.ReadFromJsonAsync<PlanResponse>(Json);
        var retired = await (await _superAdmin.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Old", "Basic", 100_000, BillingPeriod.Monthly, 1, 3, null), Json)).Content.ReadFromJsonAsync<PlanResponse>(Json);
        (await _superAdmin.PatchAsJsonAsync($"{Base}/subscription-plans/{retired!.Id}/status", new PlanStatusRequest(false), Json)).EnsureSuccessStatusCode();
        await _superAdmin.PostAsJsonAsync($"{Base}/tenants/{IdentityApiFactory.TenantId}/subscription", new { planId = basic!.Id }, Json);

        var visitor = await _anonymous.GetAsync($"{Base}/subscription-plans");
        var brand = await _factory.CreateClientAs(AicosRoles.BrandAdmin).GetFromJsonAsync<JsonElement>($"{Base}/subscription-plans?isActive=false");
        var platform = await _superAdmin.GetFromJsonAsync<JsonElement>($"{Base}/subscription-plans");

        visitor.StatusCode.Should().Be(HttpStatusCode.OK);
        var shown = (await visitor.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().ToList();
        shown.Select(p => p.GetProperty("name").GetString()).Should().Equal("Basic");
        shown.Single().GetProperty("subscribers").GetInt32().Should().Be(0);                              // the count of customers is not public
        brand.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("Basic");   // asking for the retired ones changes nothing
        platform.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().BeEquivalentTo("Basic", "Old");
        platform.GetProperty("items").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Basic").GetProperty("subscribers").GetInt32().Should().Be(1);

        (await _anonymous.PostAsJsonAsync($"{Base}/subscription-plans", new PlanRequest("Hack", "Basic", 1, BillingPeriod.Monthly, 1, 1, null), Json)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _anonymous.GetAsync($"{Base}/subscription-plans/{basic.Id}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
