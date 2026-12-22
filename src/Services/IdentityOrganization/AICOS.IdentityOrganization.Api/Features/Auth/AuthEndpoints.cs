using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Messaging;
using AICOS.BuildingBlocks.Security;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Features.Users;
using AICOS.IdentityOrganization.Api.Infrastructure;
using AICOS.IdentityOrganization.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.IdentityOrganization.Api.Features.Auth;

/// <summary>
/// UC-01 Login, UC-33 Register (see <see cref="SignUpEndpoints"/>), refresh/logout, change password and forgot/reset password.
/// Routes: /api/v1/identity/auth. Everything is anonymous except /me and /change-password.
/// </summary>
public static class AuthEndpoints
{
    private const string LoggerCategory = "AICOS.Identity.Auth";

    public static void MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Auth");

        auth.MapSignUpEndpoints();
        auth.MapSessionEndpoints();
        auth.MapBranchSelectionEndpoints();
        auth.MapPost("/login", LoginAsync).AllowAnonymous();
        auth.MapPost("/refresh", RefreshAsync).AllowAnonymous();
        auth.MapPost("/logout", LogoutAsync).AllowAnonymous();
        auth.MapGet("/me", MeAsync).RequireAuthorization();
        auth.MapPut("/me", UpdateProfileAsync).RequireAuthorization();
        auth.MapPost("/change-password", ChangePasswordAsync).RequireAuthorization();
        auth.MapPost("/forgot-password", ForgotPasswordAsync).AllowAnonymous();
        auth.MapPost("/reset-password", ResetPasswordAsync).AllowAnonymous();
        auth.MapPost("/reset-password/verify", VerifyResetCodeAsync).AllowAnonymous();
    }

    // ---------------------------------------------------------------- UC-01 Login
    private static async Task<AuthResponse> LoginAsync(
        LoginRequest request,
        HttpContext http,
        IdentityOrganizationDbContext db,
        PasswordService passwords,
        AuthTokenIssuer tokens,
        AuditLogger audit,
        IOptions<AuthOptions> options,
        TimeProvider clock,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var settings = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var login = User.NormalizeLogin(request.Login!);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == login || u.Username == login, ct)
            ?? throw InvalidCredentials();

        EnsureNotLocked(user, now);

        var (verified, rehashed) = passwords.Verify(user, request.Password!);
        if (!verified)
        {
            var lockedNow = user.RecordFailedLogin(now, settings.MaxFailedLoginAttempts, TimeSpan.FromMinutes(settings.LockoutMinutes));
            if (lockedNow)
            {
                audit.RecordUser("user.locked_out", user, after: new { Reason = "Too many failed login attempts", settings.LockoutMinutes });
            }

            await db.SaveChangesAsync(ct);

            if (lockedNow)
            {
                throw TemporarilyLocked(
                    $"Bạn nhập sai quá nhiều lần. Tài khoản bị khóa {settings.LockoutMinutes} phút.", user.LockoutEndUtc!.Value, now);
            }

            var remaining = settings.MaxFailedLoginAttempts - user.FailedLoginCount;
            throw new UnauthorizedException(
                $"Email/tên đăng nhập hoặc mật khẩu chưa đúng. Còn {remaining} lần thử trước khi tài khoản bị khóa.",
                "auth.invalid_credentials");
        }

        if (user.Status == UserStatus.PendingVerification)
        {
            throw new ForbiddenException("Hãy xác thực email bằng mã đã gửi trước khi đăng nhập.", "auth.email_not_verified");
        }

        await EnsureTenantActiveAsync(db, user, ct);
        await EnsureBranchActiveAsync(db, user, ct);

        if (rehashed is not null)
        {
            user.SetPassword(rehashed, user.MustChangePassword);
        }

        user.RecordSuccessfulLogin(now);
        var issued = tokens.StartSession(user, http);
        await db.SaveChangesAsync(ct);

        // Staff/brand accounts already belong to one tenant — return its code so the FE can route without a brand picker.
        var brandCode = user.TenantId is null
            ? null
            : await db.Tenants.AsNoTracking().Where(t => t.Id == user.TenantId).Select(t => t.Code).FirstOrDefaultAsync(ct);
        return AuthResponse.From(issued, UserResponse.From(user), brandCode);
    }

    // ---------------------------------------------------------------- Refresh / Logout
    private static async Task<AuthResponse> RefreshAsync(
        RefreshTokenRequest request,
        IdentityOrganizationDbContext db,
        AuthTokenIssuer tokens,
        TimeProvider clock,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var now = clock.GetUtcNow().UtcDateTime;
        var hash = Secrets.Sha256(request.RefreshToken!.Trim());

        var session = await db.UserSessions.Include(s => s.User).FirstOrDefaultAsync(s => s.RefreshTokenHash == hash, ct);
        if (session?.User is null || !session.IsActive(now))
        {
            throw new UnauthorizedException("Phiên đăng nhập không hợp lệ hoặc đã hết hạn. Hãy đăng nhập lại.", "auth.invalid_refresh_token");
        }

        var user = session.User;
        if (user.Status == UserStatus.Locked)
        {
            session.Revoke(now);
            await db.SaveChangesAsync(ct);
            throw AccountLocked();
        }

        await EnsureTenantActiveAsync(db, user, ct);
        await EnsureBranchActiveAsync(db, user, ct);

        // A customer whose chosen brand was suspended stays signed in and picks another brand.
        var activeBrand = session.ActiveTenantId is null
            ? null
            : await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == session.ActiveTenantId && t.Status == TenantStatus.Active, ct);
        session.SetActiveTenant(activeBrand?.Id);

        var issued = tokens.RotateSession(session, user);
        await db.SaveChangesAsync(ct);

        // Prefer customer-selected brand; otherwise staff home tenant code for FE path routing.
        var brandCode = activeBrand?.Code;
        if (brandCode is null && user.TenantId is not null)
        {
            brandCode = await db.Tenants.AsNoTracking().Where(t => t.Id == user.TenantId).Select(t => t.Code).FirstOrDefaultAsync(ct);
        }

        // The answer keeps the branch of this device (the one the person activated at sign-in).
        var branchId = session.ActiveBranchId ?? user.BranchId;
        return AuthResponse.From(issued, UserResponse.From(user) with { BranchId = branchId }, brandCode);
    }

    private static async Task<IResult> LogoutAsync(
        RefreshTokenRequest request, IdentityOrganizationDbContext db, TimeProvider clock, CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var hash = Secrets.Sha256(request.RefreshToken!.Trim());

        // Idempotent: unknown or already revoked tokens still return 204 (nothing to reveal).
        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.RefreshTokenHash == hash, ct);
        if (session is not null)
        {
            session.Revoke(clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    // ---------------------------------------------------------------- Current user
    private static async Task<UserResponse> MeAsync(ICurrentUser currentUser, IdentityOrganizationDbContext db, CancellationToken ct) =>
        UserResponse.From(await GetCurrentUserAsync(currentUser, db, ct));

    /// <summary>UC-03: any signed-in user edits their own name, phone and username. The email and the role are not editable here.</summary>
    private static async Task<UserResponse> UpdateProfileAsync(
        UpdateProfileRequest request,
        ICurrentUser currentUser,
        IdentityOrganizationDbContext db,
        IEventBus bus,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var user = await GetCurrentUserAsync(currentUser, db, ct);
        await AccountRules.EnsureUniqueAsync(db, user.Email, request.Username, excludeUserId: user.Id, ct);

        user.UpdateProfile(request.FullName!, user.Email, request.Username, request.Phone);
        await db.SaveChangesAsync(ct);

        if (user.Role == AicosRoles.Customer)
        {
            await AccountRules.PublishProfileUpdatedAsync(bus, loggers.CreateLogger(LoggerCategory), user, ct);
        }

        return UserResponse.From(user);
    }

    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        ICurrentUser currentUser,
        IdentityOrganizationDbContext db,
        PasswordService passwords,
        AuthTokenIssuer tokens,
        AuditLogger audit,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var user = await GetCurrentUserAsync(currentUser, db, ct);

        if (!passwords.Verify(user, request.CurrentPassword!).Verified)
        {
            throw new ValidationFailedException(nameof(request.CurrentPassword), "Mật khẩu hiện tại không đúng.");
        }

        user.SetPassword(passwords.Hash(user, request.NewPassword!), mustChangePassword: false);
        audit.RecordUser("user.password_changed", user);
        await tokens.RevokeAllSessionsAsync(user.Id, ct);
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    // ---------------------------------------------------------------- Forgot / reset password
    private static async Task<IResult> ForgotPasswordAsync(
        ForgotPasswordRequest request,
        IdentityOrganizationDbContext db,
        IEmailSender email,
        IOptions<AuthOptions> options,
        ILoggerFactory loggers,
        TimeProvider clock,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var settings = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var target = User.NormalizeLogin(request.Email!);

        // Same answer whether or not the email exists, so this endpoint cannot be used to discover accounts.
        var accepted = Results.Accepted(value: new MessageResponse(
            "Nếu email này có tài khoản, chúng tôi đã gửi mã xác thực gồm 6 chữ số tới hộp thư của bạn."));

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == target, ct);
        if (user is null || user.Status != UserStatus.Active)
        {
            return accepted;
        }

        var previous = await db.OtpCodes
            .Where(o => o.Target == target && o.Purpose == OtpPurposes.PasswordReset && o.ConsumedAtUtc == null)
            .ToListAsync(ct);

        if (previous.Any(o => o.CreatedAtUtc > now.AddSeconds(-settings.PasswordResetResendSeconds)))
        {
            return accepted; // anti-spam: a code was sent moments ago
        }

        previous.ForEach(o => o.Consume(now)); // only the newest code is valid

        var code = Secrets.NewNumericCode();
        db.OtpCodes.Add(new OtpCode(
            target, Secrets.Sha256(code), OtpPurposes.PasswordReset, now, now.AddMinutes(settings.PasswordResetCodeMinutes)));
        await db.SaveChangesAsync(ct);

        try
        {
            await email.SendAsync(EmailTemplates.PasswordReset(target, user.FullName, code, settings.PasswordResetCodeMinutes), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The answer must not depend on the mail server: it would tell an attacker which accounts exist. The sender already logged the failure.
            loggers.CreateLogger("AICOS.Identity.PasswordReset").LogWarning("The reset code could not be mailed ({Reason}).", ex.GetType().Name);
        }

        return accepted;
    }

    /// <summary>
    /// Checks the emailed code before the new password is asked for, so the page only shows the password form once the code is right.
    /// The code is not used up here (the reset itself checks it again); a wrong code counts toward the same attempt limit.
    /// </summary>
    private static async Task<IResult> VerifyResetCodeAsync(
        VerifyResetCodeRequest request,
        IdentityOrganizationDbContext db,
        IOptions<AuthOptions> options,
        TimeProvider clock,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        await CheckResetCodeAsync(db, options.Value, clock.GetUtcNow().UtcDateTime, User.NormalizeLogin(request.Email!), request.Code!, ct);
        return Results.NoContent();
    }

    /// <summary>The usable reset code of the address when <paramref name="code"/> matches it; a wrong code is counted and refused.</summary>
    private static async Task<OtpCode> CheckResetCodeAsync(
        IdentityOrganizationDbContext db, AuthOptions settings, DateTime now, string target, string code, CancellationToken ct)
    {
        var otp = await db.OtpCodes
            .Where(o => o.Target == target && o.Purpose == OtpPurposes.PasswordReset && o.ConsumedAtUtc == null)
            .OrderByDescending(o => o.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

        if (otp is null || !otp.IsUsable(now, settings.PasswordResetMaxAttempts))
        {
            throw InvalidResetCode();
        }

        if (!Secrets.HashEquals(otp.CodeHash, Secrets.Sha256(code.Trim())))
        {
            otp.RecordFailedAttempt();
            await db.SaveChangesAsync(ct);
            throw InvalidResetCode();
        }

        return otp;
    }

    private static BusinessRuleException InvalidResetCode() =>
        new("auth.reset_code_invalid", "Mã xác thực chưa đúng hoặc đã hết hạn. Hãy yêu cầu mã mới.");

    private static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest request,
        IdentityOrganizationDbContext db,
        PasswordService passwords,
        AuthTokenIssuer tokens,
        AuditLogger audit,
        IEmailSender email,
        ILoggerFactory loggers,
        IOptions<AuthOptions> options,
        TimeProvider clock,
        CancellationToken ct)
    {
        AuthRequestValidator.EnsureValid(request);
        var settings = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var target = User.NormalizeLogin(request.Email!);

        var otp = await CheckResetCodeAsync(db, settings, now, target, request.Code!, ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == target, ct) ?? throw InvalidResetCode();

        otp.Consume(now);
        user.SetPassword(passwords.Hash(user, request.NewPassword!), mustChangePassword: false);
        audit.RecordUser("user.password_reset", user);
        user.ClearLockout();
        await tokens.RevokeAllSessionsAsync(user.Id, ct);
        await db.SaveChangesAsync(ct);

        await AccountMails.SendAsync(email, loggers, EmailTemplates.PasswordChanged(target, user.FullName), ct);
        return Results.NoContent();
    }

    // ---------------------------------------------------------------- helpers
    private static UnauthorizedException InvalidCredentials() =>
        new("Email/tên đăng nhập hoặc mật khẩu chưa đúng.", "auth.invalid_credentials");

    internal static ForbiddenException AccountLocked() =>
        new("Tài khoản này đã bị quản trị viên khóa.", "account.locked");

    private static void EnsureNotLocked(User user, DateTime now)
    {
        if (user.Status == UserStatus.Locked)
        {
            throw AccountLocked();
        }

        if (user.IsLockedOut(now))
        {
            var minutes = (int)Math.Ceiling((user.LockoutEndUtc!.Value - now).TotalMinutes);
            throw TemporarilyLocked(
                $"Bạn nhập sai quá nhiều lần. Hãy thử lại sau {minutes} phút hoặc đặt lại mật khẩu.", user.LockoutEndUtc!.Value, now);
        }
    }

    /// <summary>403 <c>account.temporarily_locked</c> with <c>lockedUntilUtc</c> and <c>retryAfterSeconds</c> (also the Retry-After header) so the client can show a countdown.</summary>
    private static ForbiddenException TemporarilyLocked(string message, DateTime lockedUntilUtc, DateTime now) =>
        new(message, "account.temporarily_locked")
        {
            Extensions = new Dictionary<string, object?>
            {
                ["lockedUntilUtc"] = DateTime.SpecifyKind(lockedUntilUtc, DateTimeKind.Utc),
                ["retryAfterSeconds"] = Math.Max(1, (int)Math.Ceiling((lockedUntilUtc - now).TotalSeconds)),
            },
        };

    /// <summary>BR-07: every user of a suspended tenant is denied login.</summary>
    internal static async Task EnsureTenantActiveAsync(IdentityOrganizationDbContext db, User user, CancellationToken ct)
    {
        if (user.TenantId is null)
        {
            return; // SuperAdmin
        }

        var status = await db.Tenants.Where(t => t.Id == user.TenantId).Select(t => (TenantStatus?)t.Status).FirstOrDefaultAsync(ct);
        if (status != TenantStatus.Active)
        {
            throw NotActive(status);
        }
    }

    /// <summary>Why a brand cannot be used: waiting for approval, refused, or suspended.</summary>
    internal static ForbiddenException NotActive(TenantStatus? status) => status switch
    {
        TenantStatus.Pending => new ForbiddenException("Đăng ký thương hiệu của bạn đang chờ duyệt. Bạn đăng nhập được sau khi được duyệt.", "tenant.pending_approval"),
        TenantStatus.Rejected => new ForbiddenException("Đăng ký thương hiệu của bạn đã bị từ chối. Hãy liên hệ quản trị AICOS.", "tenant.rejected"),
        TenantStatus.AwaitingPayment => new ForbiddenException("Thương hiệu sẽ mở sau khi phí gói được thanh toán. AICOS xác nhận thanh toán xong là bạn đăng nhập được.", "tenant.awaiting_payment"),
        TenantStatus.Deleted => new ForbiddenException("Thương hiệu này đã bị gỡ khỏi hệ thống. Hãy liên hệ quản trị AICOS.", "tenant.deleted"),
        _ => new ForbiddenException("Thương hiệu của bạn đang bị tạm ngưng. Hãy liên hệ quản trị AICOS.", "tenant.suspended"),
    };

    /// <summary>BR-38: staff of a suspended branch cannot sign in.</summary>
    private static async Task EnsureBranchActiveAsync(IdentityOrganizationDbContext db, User user, CancellationToken ct)
    {
        if (user.BranchId is null)
        {
            return;
        }

        var status = await db.Branches.Where(b => b.Id == user.BranchId).Select(b => (BranchStatus?)b.Status).FirstOrDefaultAsync(ct);
        if (status != BranchStatus.Active)
        {
            throw new ForbiddenException("Chi nhánh của bạn đang tạm ngưng. Hãy liên hệ quản trị hệ thống.", "branch.suspended");
        }
    }

    private static async Task<User> GetCurrentUserAsync(ICurrentUser currentUser, IdentityOrganizationDbContext db, CancellationToken ct)
    {
        var id = currentUser.UserId ?? throw new UnauthorizedException("Bạn chưa đăng nhập.");
        return await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct)
            ?? throw new NotFoundException("User", id); // e.g. a /dev/token token, which has no real account
    }
}
