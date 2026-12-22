using System.Net;

namespace AICOS.BuildingBlocks.Exceptions;

/// <summary>
/// Expected, business-level failures. Thrown from handlers/services and translated to
/// RFC 7807 ProblemDetails by <c>GlobalExceptionHandler</c>. Anything else becomes a 500.
/// </summary>
public abstract class AppException(string message, HttpStatusCode statusCode, string title, string? errorCode = null)
    : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string Title { get; } = title;

    /// <summary>Stable machine-readable code, e.g. "BR-06" or "order.not_found". Clients may switch on it.</summary>
    public string? ErrorCode { get; } = errorCode;

    /// <summary>Extra machine-readable fields returned beside <c>errorCode</c> in the problem response (for example <c>retryAfterSeconds</c>).</summary>
    public IReadOnlyDictionary<string, object?>? Extensions { get; init; }
}

public sealed class NotFoundException(string resource, object key)
    : AppException($"Không tìm thấy {NotFoundLabels.Vi(resource)} '{key}'.", HttpStatusCode.NotFound, "Resource not found", "not_found");

public sealed class ConflictException(string message, string? errorCode = "conflict")
    : AppException(message, HttpStatusCode.Conflict, "Conflict", errorCode);

/// <summary>The caller could not be authenticated (wrong credentials, invalid or expired refresh token).</summary>
public sealed class UnauthorizedException(string message, string errorCode = "unauthorized")
    : AppException(message, HttpStatusCode.Unauthorized, "Unauthorized", errorCode);

/// <summary>Another microservice needed for this request did not answer (503). The client may retry.</summary>
public sealed class DependencyUnavailableException(string service)
    : AppException($"Dịch vụ {service} tạm thời chưa phản hồi. Hãy thử lại sau.", HttpStatusCode.ServiceUnavailable, "Service unavailable", "dependency_unavailable");

public sealed class ForbiddenException(string message = "Bạn không có quyền thực hiện thao tác này.", string errorCode = "forbidden")
    : AppException(message, HttpStatusCode.Forbidden, "Forbidden", errorCode);

/// <summary>A business rule (BR-xx in the BA documents) was violated although the request itself was well-formed.</summary>
public sealed class BusinessRuleException(string errorCode, string message)
    : AppException(message, HttpStatusCode.UnprocessableEntity, "Business rule violated", errorCode);

public sealed class ValidationFailedException : AppException
{
    public ValidationFailedException(IDictionary<string, string[]> errors)
        : base("Thông tin chưa hợp lệ. Hãy kiểm tra lại các ô báo lỗi.", HttpStatusCode.BadRequest, "Validation failed", "validation_failed")
    {
        Errors = errors;
    }

    public ValidationFailedException(string field, string error)
        : this(new Dictionary<string, string[]> { [field] = [error] })
    {
    }

    public IDictionary<string, string[]> Errors { get; }
}

public static class NotFoundLabels
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Branch"] = "chi nhánh", ["Brand"] = "thương hiệu", ["Tenant"] = "thương hiệu", ["User"] = "tài khoản", ["Session"] = "phiên đăng nhập",
        ["Registration"] = "đăng ký", ["Audit log entry"] = "nhật ký", ["Contact message"] = "tin nhắn liên hệ",
        ["Subscription plan"] = "gói dịch vụ", ["Subscription of tenant"] = "gói của thương hiệu", ["Subscription of your brand"] = "gói của thương hiệu bạn",
        ["Order"] = "đơn hàng", ["Product"] = "sản phẩm", ["Table"] = "bàn", ["Employee"] = "nhân viên", ["Shift"] = "ca làm", ["Payment"] = "thanh toán",
    };

    public static string Vi(string resource) => Map.TryGetValue(resource, out var vi) ? vi : resource;
}
