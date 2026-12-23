using System.Text.RegularExpressions;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Messaging;
using AICOS.Contracts.Events;
using AICOS.BuildingBlocks.Persistence;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Features.Auth;
using AICOS.IdentityOrganization.Api.Features.Common;
using AICOS.IdentityOrganization.Api.Features.Users;
using AICOS.IdentityOrganization.Api.Infrastructure;
using AICOS.IdentityOrganization.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.IdentityOrganization.Api.Features.Tenants;

/// <summary>
/// POST /auth/register-brand. The owner picks the brand code and the password of the first Brand Admin, and proves the email with the code mailed by
/// /auth/register-brand/code (<c>VerificationCode</c>). <c>PayLater</c> saves the registration before the plan fee is paid;
/// the payment is attached afterwards with /auth/register-brand/payment.
/// </summary>
public sealed record RegisterBrandRequest(
    string? BrandName, string? Code, string? OwnerFullName, string? Email, string? Phone, string? Password, string? ConfirmPassword, string? Description,
    Guid? PlanId = null, string? PaymentReference = null, bool PayLater = false, string? VerificationCode = null);

/// <summary>POST /auth/register-brand/code: mails the 6-digit code that proves the owner reads this address.</summary>
public sealed record BrandRegistrationCodeRequest(string? Email, string? OwnerFullName = null, string? BrandCode = null);

/// <summary>POST /auth/register-brand/payment: the plan fee of a saved registration was paid, so its payment reference is attached to it.</summary>
public sealed record AttachBrandPaymentRequest(Guid? TenantId, string? Email, string? PaymentReference);

public sealed record ReconcilePaymentRequest(string? PaymentReference);

public sealed record PaymentLinkRequest(Guid? TenantId, string? Email, string? PaymentReference);

public sealed record RegisterBrandResponse(Guid TenantId, string Code, TenantStatus Status, string Message);

public sealed record RejectTenantRequest(string? Reason);

/// <summary>PUT /brand/profile: what the public page of the brand shows. <c>LogoUrl</c> is the link of an image the front end already stored.</summary>
/// <summary><c>Name</c>: the brand's display name; left out (null) it stays as it is. The code (subdomain) never changes.</summary>
public sealed record BrandProfileRequest(string? Description, string? LogoUrl, string? PrimaryColor, string? SecondaryColor, string? Name = null);

public sealed record BrandProfileResponse(Guid Id, string Name, string Code, TenantStatus Status, string? Description, string? LogoUrl, string? PrimaryColor, string? SecondaryColor)
{
    public static BrandProfileResponse From(Tenant t) => new(t.Id, t.Name, t.Code, t.Status, t.Description, t.LogoUrl, t.PrimaryColor, t.SecondaryColor);
}

public sealed record PublicBranchResponse(Guid Id, string Name, string? Address, string? Phone, TimeOnly? OpeningTime, TimeOnly? ClosingTime);

public sealed record PublicBrandResponse(
    string Name, string Code, string? Description, string? LogoUrl, string? PrimaryColor, string? SecondaryColor, IReadOnlyList<PublicBranchResponse> Branches);

/// <summary>One row of the brand picker customers see after signing in.</summary>
public sealed record PublicBrandCardResponse(Guid Id, string Code, string Name, string? Description, string? LogoUrl, string? PrimaryColor, int BranchCount);

/// <summary>POST /public/contact. <c>Website</c> is a hidden field of the form: a person leaves it empty, a bot fills it.</summary>
public sealed record ContactRequest(string? FullName, string? Email, string? Phone, string? Subject, string? Message, string? Website = null);

public sealed record ContactMessageResponse(
    Guid Id, string FullName, string Email, string? Phone, string? Subject, string Message, ContactMessageStatus Status, DateTime CreatedAtUtc, DateTime? HandledAtUtc,
    string? Note = null)
{
    public static ContactMessageResponse From(ContactMessage m) => new(m.Id, m.FullName, m.Email, m.Phone, m.Subject, m.Message, m.Status, m.CreatedAtUtc, m.HandledAtUtc, m.Note);
}

/// <summary>POST /contact-messages/{id}/handled: what was agreed with the visitor (optional).</summary>
public sealed record ContactHandledRequest(string? Note);

/// <summary>
/// Self-service brands: a brand owner registers (Pending), the Super Admin approves or rejects, the Brand Admin edits the public profile, and
/// anyone can read the public page of an active brand and send the contact form. Everything is stored in the database.
/// Routes under /api/v1/identity: /auth/register-brand, /tenants/{id}/approve|reject, /brand/profile, /public/brands/{code}, /public/contact, /contact-messages.
/// </summary>
public static partial class BrandSelfServiceEndpoints
{
    public static void MapBrandSelfServiceEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/auth/register-brand", RegisterBrandAsync).WithTags("Brand registration").AllowAnonymous();
        api.MapPost("/auth/register-brand/code", SendRegistrationCodeAsync).WithTags("Brand registration").AllowAnonymous();
        api.MapPost("/auth/register-brand/payment", AttachPaymentAsync).WithTags("Brand registration").AllowAnonymous();
        api.MapPost("/auth/register-brand/payment-link", NotePaymentLinkAsync).WithTags("Brand registration").AllowAnonymous();

        api.MapPost("/tenants/{id:guid}/payment/reconcile", ReconcilePaymentAsync).WithTags("Tenants").RequireAuthorization(AicosPolicies.PlatformAdmin);
        api.MapPost("/tenants/{id:guid}/approve", ApproveAsync).WithTags("Tenants").RequireAuthorization(AicosPolicies.PlatformAdmin);
        api.MapPost("/tenants/{id:guid}/reject", RejectAsync).WithTags("Tenants").RequireAuthorization(AicosPolicies.PlatformAdmin);

        var profile = api.MapGroup("/brand/profile").WithTags("Brand profile").RequireAuthorization(AicosPolicies.AdminOnly);
        profile.MapGet("/", GetProfileAsync);
        profile.MapPut("/", UpdateProfileAsync);

        api.MapGet("/public/brands/{code}", PublicBrandAsync).WithTags("Public").AllowAnonymous();
        api.MapGet("/public/brands", PublicBrandsAsync).WithTags("Public").AllowAnonymous();
        api.MapPost("/public/contact", ContactAsync).WithTags("Public").AllowAnonymous();

        var messages = api.MapGroup("/contact-messages").WithTags("Contact messages").RequireAuthorization(AicosPolicies.PlatformAdmin);
        messages.MapGet("/", ListMessagesAsync);
        messages.MapPost("/{id:guid}/handled", HandledAsync);
    }

    // ------------------------------------------------------------------ registration and review
    private static async Task<IResult> RegisterBrandAsync(
        RegisterBrandRequest r, IdentityOrganizationDbContext db, PasswordService passwords, AuditLogger audit, IEventBus bus, IEmailSender email, ILoggerFactory loggers,
        IOptions<AuthOptions> auth, TimeProvider clock,
        IPlanPaymentDirectory planPayments, IOptions<SubscriptionOptions> subscriptions, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, nameof(r.BrandName), r.BrandName, "Brand name", Tenant.NameMaxLength);
        if (string.IsNullOrWhiteSpace(r.Code) || !CodeRegex().IsMatch(r.Code.Trim().ToLowerInvariant()))
        {
            errors.Add(nameof(r.Code), "Mã thương hiệu gồm 3-50 ký tự: chữ thường, số hoặc dấu gạch ngang, bắt đầu bằng chữ.");
        }

        CommonRules.Required(errors, nameof(r.OwnerFullName), r.OwnerFullName, "Owner name", User.FullNameMaxLength);
        CommonRules.Email(errors, nameof(r.Email), r.Email);
        CommonRules.Phone(errors, nameof(r.Phone), r.Phone);
        CommonRules.MaxLength(errors, nameof(r.Description), r.Description, "Description", Tenant.DescriptionMaxLength);
        InputRules.NewPassword(errors, nameof(r.Password), r.Password, nameof(r.ConfirmPassword), r.ConfirmPassword);
        CommonRules.MaxLength(errors, nameof(r.PaymentReference), r.PaymentReference, "Payment reference", 80);
        if (string.IsNullOrWhiteSpace(r.VerificationCode))
        {
            errors.Add(nameof(r.VerificationCode), "Nhập mã đã gửi tới email của chủ quán.");
        }

        errors.ThrowIfAny();
        var plan = r.PlanId is null ? null : await db.SubscriptionPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == r.PlanId && p.IsActive && p.DeletedAtUtc == null, ct);
        if (r.PlanId is not null && plan is null)
        {
            throw new ValidationFailedException(nameof(r.PlanId), "Gói này hiện không bán.");
        }

        var code = Tenant.NormalizeCode(r.Code!);
        var payLater = r.PayLater && string.IsNullOrWhiteSpace(r.PaymentReference) && plan is { Fee: > 0 };
        var (paymentReference, paymentDetails) = payLater ? (null, null) : await ConfirmPlanPaymentAsync(r, plan, db, planPayments, subscriptions.Value, ct);

        var existing = payLater ? await FindUnpaidRegistrationAsync(db, code, r.Email!, ct) : null;
        if (existing is not null)
        {
            // The owner came back after closing the page before paying: the saved registration is updated, not duplicated.
            var (savedTenant, savedOwner) = existing.Value;
            await SignUpEndpoints.ConsumeCodeAsync(db, auth.Value, clock.GetUtcNow().UtcDateTime, savedOwner.Email, OtpPurposes.BrandRegistration, r.VerificationCode!, ct);
            savedOwner.SetPassword(passwords.Hash(savedOwner, r.Password!), mustChangePassword: false);
            savedTenant.Update(r.BrandName!);
            savedTenant.UpdateDescription(r.Description);
            savedTenant.RequestPlan(r.PlanId, null);
            savedOwner.UpdateProfile(r.OwnerFullName!, savedOwner.Email, null, r.Phone);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/identity/public/brands/{code}", new RegisterBrandResponse(savedTenant.Id, savedTenant.Code, savedTenant.Status, SavedMessage));
        }

        if (await db.Tenants.AnyAsync(t => t.Code == code, ct))
        {
            throw new ConflictException($"Mã thương hiệu '{code}' đã được sử dụng.", "tenant.duplicate_code");
        }

        var orphan = await FindOrphanAsync(db, User.NormalizeLogin(r.Email!), ct);
        await AccountRules.EnsureUniqueAsync(db, r.Email!, username: null, excludeUserId: orphan?.Id, ct);
        await SignUpEndpoints.ConsumeCodeAsync(db, auth.Value, clock.GetUtcNow().UtcDateTime, User.NormalizeLogin(r.Email!), OtpPurposes.BrandRegistration, r.VerificationCode!, ct);

        var tenant = Tenant.Register(r.BrandName!, code, r.Description);
        tenant.RequestPlan(r.PlanId, paymentReference);
        tenant.RecordPaymentDetails(paymentDetails?.PaidAtUtc, paymentDetails?.PaidAmount, paymentDetails?.TransactionReference);
        var owner = new User(r.OwnerFullName!, r.Email!, username: null, r.Phone, AicosRoles.BrandAdmin, branchId: null, tenant.Id);
        owner.SetPassword(passwords.Hash(owner, r.Password!), mustChangePassword: false);
        if (orphan is not null)
        {
            db.Users.Remove(orphan);   // an account that was never verified and has no brand: replaced in the same save, so the email is not stuck
        }

        db.Tenants.Add(tenant);
        db.Users.Add(owner);
        audit.Record(AuditScope.Platform, tenant.Id, "tenant.registered", "Tenant", tenant.Id, after: AuditSnapshots.Of(tenant));
        await db.SaveChangesAsync(ct);

        await bus.PublishAsync(new BrandRegisteredEvent(tenant.Id, tenant.Name, tenant.Code, owner.Email), ct);
        await SafeMailAsync(email, loggers, EmailTemplates.BrandRegistrationReceived(owner.Email, owner.FullName, tenant.Name), ct);
        return Results.Created($"/api/v1/identity/public/brands/{code}", new RegisterBrandResponse(
            tenant.Id, tenant.Code, tenant.Status, payLater ? SavedMessage : "Registration received. You can sign in once the platform team approves it and confirms the payment."));
    }

    /// <summary>An account left behind by an unfinished sign-up: never verified, belongs to no brand. Its email can be used again.</summary>
    private static Task<User?> FindOrphanAsync(IdentityOrganizationDbContext db, string address, CancellationToken ct) =>
        db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Email == address && u.DeletedAtUtc == null && u.TenantId == null && u.Status == UserStatus.PendingVerification, ct);

    private const string SavedMessage = "Registration saved. Pay the plan fee to finish; you can sign in once the platform team approves it.";

    /// <summary>A registration that was saved before payment and still has none: same code, same owner email, still waiting for review.</summary>
    private static async Task<(Tenant Tenant, User Owner)?> FindUnpaidRegistrationAsync(IdentityOrganizationDbContext db, string code, string email, CancellationToken ct)
    {
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Code == code && t.Status == TenantStatus.Pending && t.PaymentClaimReference == null, ct);
        if (tenant is null)
        {
            return null;
        }

        var normalized = email.Trim().ToLowerInvariant();
        var owner = await db.Users.FirstOrDefaultAsync(u => u.TenantId == tenant.Id && u.Role == AicosRoles.BrandAdmin && u.Email.ToLower() == normalized, ct);
        return owner is null ? null : (tenant, owner);
    }

    /// <summary>Mails the verification code for a brand registration. An address that already has an account is refused, except the owner of a registration still waiting for its payment.</summary>
    private static async Task<IResult> SendRegistrationCodeAsync(
        BrandRegistrationCodeRequest r, IdentityOrganizationDbContext db, IEmailSender email, IOptions<AuthOptions> auth, TimeProvider clock, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Email(errors, nameof(r.Email), r.Email);
        errors.ThrowIfAny();
        var address = User.NormalizeLogin(r.Email!);
        var owner = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Email == address, ct);
        if (!string.IsNullOrWhiteSpace(r.BrandCode))
        {
            var brandCode = Tenant.NormalizeCode(r.BrandCode);
            var taken = await db.Tenants.Where(t => t.Code == brandCode).Select(t => new { t.Id }).FirstOrDefaultAsync(ct);
            if (taken is not null && (owner?.TenantId is null || owner.TenantId != taken.Id))
            {
                throw new ConflictException($"Mã thương hiệu '{brandCode}' đã được sử dụng.", "tenant.duplicate_code");
            }
        }
        if (owner is not null)
        {
            var orphaned = owner.DeletedAtUtc is null && owner.TenantId is null && owner.Status == UserStatus.PendingVerification;
            var resumable = orphaned || (owner.DeletedAtUtc is null && owner.TenantId is not null
                && await db.Tenants.AnyAsync(t => t.Id == owner.TenantId && t.Status == TenantStatus.Pending && t.PaymentClaimReference == null && t.RequestedPlanId != null, ct));
            if (!resumable)
            {
                throw new ConflictException($"Email '{address}' đã được đăng ký.", "user.duplicate_email");
            }
        }

        return await SignUpEndpoints.IssueCodeAsync(db, email, auth.Value, clock.GetUtcNow().UtcDateTime, address, r.OwnerFullName, OtpPurposes.BrandRegistration, ct);
    }

    /// <summary>The plan fee of a saved registration arrived: its payOS reference is checked (paid, this plan, not used before) and kept with the brand.</summary>
    private static async Task<IResult> AttachPaymentAsync(
        AttachBrandPaymentRequest r, IdentityOrganizationDbContext db, IPlanPaymentDirectory planPayments, IOptions<SubscriptionOptions> subscriptions, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, nameof(r.PaymentReference), r.PaymentReference, "Payment reference", 80);
        CommonRules.Email(errors, nameof(r.Email), r.Email);
        if (r.TenantId is null)
        {
            errors.Add(nameof(r.TenantId), "Thiếu mã đăng ký.");
        }

        errors.ThrowIfAny();
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == r.TenantId && t.Status == TenantStatus.Pending, ct);
        var email = r.Email!.Trim().ToLowerInvariant();
        var known = tenant is not null && await db.Users.AnyAsync(u => u.TenantId == tenant.Id && u.Role == AicosRoles.BrandAdmin && u.Email.ToLower() == email, ct);
        if (tenant is null || !known)
        {
            throw new NotFoundException("Registration", r.TenantId!);
        }

        if (tenant.PaymentClaimReference is not null)
        {
            throw new ConflictException("Đăng ký này đã có thanh toán.", "tenant.payment_already_attached");
        }

        await AttachVerifiedPaymentAsync(tenant, r.PaymentReference!, db, planPayments, subscriptions.Value, ct);
        return Results.Ok(new RegisterBrandResponse(tenant.Id, tenant.Code, tenant.Status, "Payment recorded. You can sign in once the platform team approves the brand."));
    }

    /// <summary>
    /// The platform owner links a plan payment to a registration that never got it (for example the payer left the registration tab). Nothing is trusted:
    /// the reference is checked with payOS for this tenant's plan, and a payment already used by another registration is refused.
    /// </summary>
    private static async Task<TenantResponse> ReconcilePaymentAsync(
        Guid id, ReconcilePaymentRequest r, IdentityOrganizationDbContext db, IPlanPaymentDirectory planPayments, IOptions<SubscriptionOptions> subscriptions, CancellationToken ct)
    {
        var typed = r.PaymentReference?.Trim() ?? string.Empty;
        if (typed.Length > 0 && !PlanPaymentReference.IsPlanPaymentReference(typed))
        {
            throw new ValidationFailedException(nameof(r.PaymentReference), typed.Any(char.IsAsciiLetter)
                ? "Đây là mã giao dịch ngân hàng, không phải mã đơn payOS. Hãy nhập mã đơn payOS gồm 10-16 chữ số."
                : "Mã đơn payOS gồm 10-16 chữ số.");
        }

        var tenant = await FindAsync(db, id, ct);
        if (tenant.Status != TenantStatus.Pending)
        {
            throw new ConflictException("Chỉ đối soát được đăng ký đang chờ duyệt.", "tenant.reconcile_not_pending");
        }

        if (tenant.PaymentClaimReference is { } claim && claim.StartsWith(PlanPaymentReference.Prefix, StringComparison.Ordinal))
        {
            throw new ConflictException("Đăng ký này đã có thanh toán payOS đã xác minh.", "tenant.payment_already_attached");
        }

        // Nothing typed: use the order code the registration page opened for this registration ("tự tìm").
        typed = typed.Length > 0 ? typed : tenant.PendingPaymentCode ?? string.Empty;
        if (typed.Length == 0)
        {
            throw new ValidationFailedException(nameof(r.PaymentReference), "Đăng ký này chưa có mã đơn payOS để tự tìm. Hãy nhập mã đơn payOS gồm 10-16 chữ số.");
        }

        // A reference that was typed and never checked with payOS does not count as a payment: the verified one replaces it.
        await AttachVerifiedPaymentAsync(tenant, typed, db, planPayments, subscriptions.Value, ct);
        return await TenantResponse.FromAsync(tenant, db, ct);
    }

    /// <summary>The registration page tells which payOS order it opened, so the payment is linked even when the payer never comes back to the tab.</summary>
    private static async Task<IResult> NotePaymentLinkAsync(PaymentLinkRequest r, IdentityOrganizationDbContext db, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Email(errors, nameof(r.Email), r.Email);
        if (r.TenantId is null)
        {
            errors.Add(nameof(r.TenantId), "Thiếu mã đăng ký.");
        }

        if (!PlanPaymentReference.IsPlanPaymentReference(r.PaymentReference?.Trim()))
        {
            errors.Add(nameof(r.PaymentReference), "Mã đơn payOS gồm 10-16 chữ số.");
        }

        errors.ThrowIfAny();
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == r.TenantId && t.Status == TenantStatus.Pending, ct);
        var email = r.Email!.Trim().ToLowerInvariant();
        var known = tenant is not null && await db.Users.AnyAsync(u => u.TenantId == tenant.Id && u.Role == AicosRoles.BrandAdmin && u.Email.ToLower() == email, ct);
        if (tenant is null || !known)
        {
            throw new NotFoundException("Registration", r.TenantId!);
        }

        if (tenant.PaymentClaimReference is { } claim && claim.StartsWith(PlanPaymentReference.Prefix, StringComparison.Ordinal))
        {
            return Results.NoContent();
        }

        tenant.SetPendingPaymentCode(r.PaymentReference);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task AttachVerifiedPaymentAsync(
        Tenant tenant, string paymentReference, IdentityOrganizationDbContext db, IPlanPaymentDirectory planPayments, SubscriptionOptions options, CancellationToken ct)
    {
        var plan = tenant.RequestedPlanId is null ? null : await db.SubscriptionPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == tenant.RequestedPlanId, ct);
        var (reference, details) = await ConfirmPlanPaymentAsync(
            new RegisterBrandRequest(null, null, null, null, null, null, null, null, tenant.RequestedPlanId, paymentReference), plan, db, planPayments, options, ct);
        tenant.RequestPlan(tenant.RequestedPlanId, reference);
        tenant.RecordPaymentDetails(details?.PaidAtUtc, details?.PaidAmount, details?.TransactionReference);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The reference of the payment to keep with the registration. A reference that is a payOS plan payment must be paid in full for exactly
    /// this plan (Payments asks payOS) and may be used by one registration only; with <c>Subscriptions:RequirePlanPayment</c> a paid plan
    /// cannot be registered without one. Any other reference is the older simulated payment and is kept as typed.
    /// </summary>
    private static async Task<(string? Reference, PlanPaymentDetails? Details)> ConfirmPlanPaymentAsync(
        RegisterBrandRequest r, SubscriptionPlan? plan, IdentityOrganizationDbContext db, IPlanPaymentDirectory planPayments, SubscriptionOptions options, CancellationToken ct)
    {
        var reference = string.IsNullOrWhiteSpace(r.PaymentReference) ? null : r.PaymentReference.Trim();
        var needsPayment = plan is { Fee: > 0 };
        if (reference is null || !PlanPaymentReference.IsPlanPaymentReference(reference))
        {
            if (options.RequirePlanPayment && needsPayment)
            {
                throw new ValidationFailedException(nameof(r.PaymentReference), "Hãy chuyển khoản phí gói trước khi đăng ký.");
            }

            return (reference, null);
        }

        if (plan is null || !needsPayment)
        {
            throw new ValidationFailedException(nameof(r.PaymentReference), "Gói này không có phí cần thanh toán.");
        }

        var confirmed = PlanPaymentReference.Confirmed(reference);
        if (await db.Tenants.AnyAsync(t => t.PaymentClaimReference == confirmed, ct))
        {
            throw new ConflictException("Khoản thanh toán này đã được dùng để đăng ký một thương hiệu.", "tenant.payment_already_used");
        }

        var details = await planPayments.GetDetailsAsync(reference, plan.Id, ct);
        var state = details.State;
        if (state != PlanPaymentState.Paid)
        {
            throw new ValidationFailedException(nameof(r.PaymentReference), state switch
            {
                PlanPaymentState.Failed => "Liên kết thanh toán đã bị hủy hoặc hết hạn. Hãy thanh toán lại.",
                PlanPaymentState.Pending => "Phí gói chưa về. Hãy hoàn tất chuyển khoản rồi thử lại.",
                _ => "Không tìm thấy đơn payOS này, hoặc số tiền không đúng gói của đăng ký.",
            });
        }

        return (confirmed, details);
    }

    private static async Task<TenantResponse> ApproveAsync(
        Guid id, IdentityOrganizationDbContext db, ICurrentUser user, AuditLogger audit, TimeProvider clock, IEmailSender email, IOptions<EmailOptions> mail, ILoggerFactory loggers, CancellationToken ct)
    {
        var tenant = await FindAsync(db, id, ct);
        var before = AuditSnapshots.Of(tenant);
        tenant.Approve(user.UserId, clock.GetUtcNow().UtcDateTime);   // waits for its payment
        if (tenant.RequestedPlanId is { } planId && await db.SubscriptionPlans.AnyAsync(p => p.Id == planId && p.IsActive, ct))
        {
            var sub = await Subscriptions.TenantSubscriptionEndpoints.AssignPlanAsync(db, audit, tenant, planId, startDate: null, clock, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            if (tenant.PaymentClaimReference is { } claim && claim.StartsWith(PlanPaymentReference.Prefix, StringComparison.Ordinal)
                && sub.Fee > 0 && sub.PaymentStatus != SubscriptionPaymentStatus.Paid)
            {
                // The plan fee was already collected and checked through payOS while the owner registered: keep it in the payment history.
                sub.AddPayment(sub.Fee, now);
                db.SubscriptionPayments.Add(new SubscriptionPayment(sub.Id, tenant.Id, sub.Fee, now, "payOS", claim, sub.PeriodStartUtc, user.UserId));
                audit.Record(AuditScope.Platform, tenant.Id, "subscription.payment_recorded", "Subscription", sub.Id, null, Subscriptions.TenantSubscriptionEndpoints.Snapshot(sub));
            }

            Subscriptions.SubscriptionRules.OpenWhenPaid(tenant, sub);
        }

        audit.Record(AuditScope.Platform, tenant.Id, "tenant.approved", "Tenant", tenant.Id, before, AuditSnapshots.Of(tenant));
        await db.SaveChangesAsync(ct);
        await NotifyOwnerAsync(db, tenant, email, loggers, owner => EmailTemplates.BrandApproved(owner.Email, owner.FullName, tenant.Name, mail.Value.AppUrl), ct);
        return await TenantResponse.FromAsync(tenant, db, ct);
    }

    private static async Task<TenantResponse> RejectAsync(
        Guid id, RejectTenantRequest r, IdentityOrganizationDbContext db, ICurrentUser user, AuditLogger audit, TimeProvider clock, IEmailSender email, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, nameof(r.Reason), r.Reason, "Reason", Tenant.ReviewNoteMaxLength);
        errors.ThrowIfAny();

        var tenant = await FindAsync(db, id, ct);
        var before = AuditSnapshots.Of(tenant);
        tenant.Reject(user.UserId, r.Reason!, clock.GetUtcNow().UtcDateTime);
        audit.Record(AuditScope.Platform, tenant.Id, "tenant.rejected", "Tenant", tenant.Id, before, AuditSnapshots.Of(tenant));
        await db.SaveChangesAsync(ct);
        await NotifyOwnerAsync(db, tenant, email, loggers, owner => EmailTemplates.BrandRejected(owner.Email, owner.FullName, tenant.Name, tenant.ReviewNote ?? r.Reason!), ct);
        return await TenantResponse.FromAsync(tenant, db, ct);
    }

    private static async Task NotifyOwnerAsync(
        IdentityOrganizationDbContext db, Tenant tenant, IEmailSender email, ILoggerFactory loggers, Func<User, EmailMessage> message, CancellationToken ct)
    {
        var owner = await db.Users.AsNoTracking().Where(u => u.TenantId == tenant.Id && u.Role == AicosRoles.BrandAdmin).OrderBy(u => u.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (owner is not null)
        {
            await SafeMailAsync(email, loggers, message(owner), ct);
        }
    }

    /// <summary>A mail problem never undoes the decision that was already saved.</summary>
    private static async Task SafeMailAsync(IEmailSender email, ILoggerFactory loggers, EmailMessage message, CancellationToken ct)
    {
        try
        {
            await email.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger("AICOS.Identity.BrandRegistration").LogError("The mail '{Subject}' could not be sent ({Reason}).", message.Subject, ex.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ the profile of the brand
    private static async Task<BrandProfileResponse> GetProfileAsync(IdentityOrganizationDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var tenantId = Tenancy.Require(user);
        return BrandProfileResponse.From(await FindAsync(db, tenantId, ct));
    }

    private static async Task<BrandProfileResponse> UpdateProfileAsync(
        BrandProfileRequest r, IdentityOrganizationDbContext db, ICurrentUser user, AuditLogger audit, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.MaxLength(errors, nameof(r.Description), r.Description, "Description", Tenant.DescriptionMaxLength);
        if (!string.IsNullOrWhiteSpace(r.LogoUrl) && !IsWebUrl(r.LogoUrl.Trim()) && !IsLogoPicture(r.LogoUrl.Trim()))
        {
            errors.Add(nameof(r.LogoUrl), $"The logo must be a link starting with http:// or https:// (at most {Tenant.LogoUrlMaxLength} characters, no user name or password in it).");
        }

        ValidateColor(errors, nameof(r.PrimaryColor), r.PrimaryColor);
        ValidateColor(errors, nameof(r.SecondaryColor), r.SecondaryColor);
        if (r.Name is not null && (r.Name.Trim().Length < 2 || r.Name.Trim().Length > Tenant.NameMaxLength))
        {
            errors.Add(nameof(r.Name), $"The brand name has 2 to {Tenant.NameMaxLength} characters.");
        }

        errors.ThrowIfAny();

        var tenant = await FindAsync(db, Tenancy.Require(user), ct);
        var before = BrandProfileResponse.From(tenant);
        tenant.UpdateProfile(r.Description, r.LogoUrl, r.PrimaryColor, r.SecondaryColor);
        if (r.Name is not null)
        {
            tenant.Rename(r.Name);
        }
        audit.Record(AuditScope.Tenant, tenant.Id, "tenant.profile_updated", "Tenant", tenant.Id, before, BrandProfileResponse.From(tenant));
        await db.SaveChangesAsync(ct);
        return BrandProfileResponse.From(tenant);
    }

    private static bool IsLogoPicture(string value) =>
        value.Length <= Tenant.LogoDataMaxLength
        && (value.StartsWith("data:image/png;base64,", StringComparison.Ordinal)
            || value.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
            || value.StartsWith("data:image/webp;base64,", StringComparison.Ordinal)
            || value.StartsWith("data:image/svg+xml;base64,", StringComparison.Ordinal));

    private static bool IsWebUrl(string value) =>
        value.Length <= Tenant.LogoUrlMaxLength
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && string.IsNullOrEmpty(uri.UserInfo)
        && !string.IsNullOrEmpty(uri.Host);

    private static void ValidateColor(ValidationErrors errors, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !ColorRegex().IsMatch(value.Trim()))
        {
            errors.Add(field, "Màu viết dạng #RRGGBB, ví dụ #6F4E37.");
        }
    }

    // ------------------------------------------------------------------ the public page
    /// <summary>Every active brand with at least one active branch: nothing to order from otherwise.</summary>
    private static async Task<IReadOnlyList<PublicBrandCardResponse>> PublicBrandsAsync(IdentityOrganizationDbContext db, CancellationToken ct)
    {
        var branchCounts = await db.Branches.AsNoTracking().Where(b => b.Status == BranchStatus.Active)
            .GroupBy(b => b.TenantId).Select(g => new { TenantId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);
        var tenants = await db.Tenants.AsNoTracking().Where(t => t.Status == TenantStatus.Active).OrderBy(t => t.Name).ToListAsync(ct);
        return tenants.Where(t => branchCounts.ContainsKey(t.Id))
            .Select(t => new PublicBrandCardResponse(t.Id, t.Code, t.Name, t.Description, t.LogoUrl, t.PrimaryColor, branchCounts[t.Id]))
            .ToList();
    }

    private static async Task<PublicBrandResponse> PublicBrandAsync(string code, IdentityOrganizationDbContext db, CancellationToken ct)
    {
        var normalized = Tenant.NormalizeCode(code);
        var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Code == normalized && t.Status == TenantStatus.Active, ct)
            ?? throw new NotFoundException("Brand", code);
        var branches = await db.Branches.AsNoTracking().Where(b => b.TenantId == tenant.Id && b.Status == BranchStatus.Active).OrderBy(b => b.Name).ToListAsync(ct);
        return new PublicBrandResponse(
            tenant.Name, tenant.Code, tenant.Description, tenant.LogoUrl, tenant.PrimaryColor, tenant.SecondaryColor,
            branches.Select(b => new PublicBranchResponse(b.Id, b.Name, b.Address, b.Phone, b.OpeningTime, b.ClosingTime)).ToList());
    }

    // ------------------------------------------------------------------ contact form
    private static async Task<IResult> ContactAsync(ContactRequest r, IdentityOrganizationDbContext db, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, nameof(r.FullName), r.FullName, "Name", ContactMessage.NameMaxLength);
        CommonRules.Email(errors, nameof(r.Email), r.Email);
        CommonRules.Phone(errors, nameof(r.Phone), r.Phone);
        CommonRules.MaxLength(errors, nameof(r.Subject), r.Subject, "Subject", ContactMessage.SubjectMaxLength);
        CommonRules.Required(errors, nameof(r.Message), r.Message, "Message", ContactMessage.MessageMaxLength);
        errors.ThrowIfAny();

        // A bot fills every field of the form, including the hidden one: pretend it worked and keep nothing.
        if (!string.IsNullOrWhiteSpace(r.Website))
        {
            return Results.Accepted(value: new { message = "Thank you, we will get back to you." });
        }

        db.ContactMessages.Add(new ContactMessage(r.FullName!, r.Email!, r.Phone, r.Subject, r.Message!));
        await db.SaveChangesAsync(ct);
        return Results.Accepted(value: new { message = "Thank you, we will get back to you." });
    }

    private static async Task<PagedResponse<ContactMessageResponse>> ListMessagesAsync(
        IdentityOrganizationDbContext db, ContactMessageStatus? status, int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        var query = db.ContactMessages.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(m => m.Status == status);
        }

        return await query.OrderByDescending(m => m.CreatedAtUtc).ToPagedAsync(Math.Max(page, 1), Math.Clamp(pageSize, 1, 100), ContactMessageResponse.From, ct);
    }

    private static async Task<ContactMessageResponse> HandledAsync(
        Guid id, ContactHandledRequest? r, IdentityOrganizationDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (r?.Note is { Length: > ContactMessage.NoteMaxLength })
        {
            throw new ValidationFailedException("Note", $"Ghi chú tối đa {ContactMessage.NoteMaxLength} ký tự.");
        }

        var message = await db.ContactMessages.FirstOrDefaultAsync(m => m.Id == id, ct) ?? throw new NotFoundException("Contact message", id);
        message.MarkHandled(user.UserId, clock.GetUtcNow().UtcDateTime, r?.Note);
        await db.SaveChangesAsync(ct);
        return ContactMessageResponse.From(message);
    }

    private static async Task<Tenant> FindAsync(IdentityOrganizationDbContext db, Guid id, CancellationToken ct) =>
        await db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new NotFoundException("Tenant", id);

    [GeneratedRegex("^[a-z][a-z0-9-]{2,49}$")]
    private static partial Regex CodeRegex();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorRegex();
}
