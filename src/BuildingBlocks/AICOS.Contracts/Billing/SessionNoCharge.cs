namespace AICOS.Contracts.Billing;

/// <summary>Ordering asks Payments whether any money record exists for a session before it may be closed without charge.</summary>
public sealed record NoMoneyCheckRequest(Guid TenantId, Guid BranchId, Guid[] OrderIds);

/// <summary>Clear is true only when Payments holds no Bill, attempt or payment for the session or its orders.</summary>
public sealed record NoMoneyCheckResult(Guid SessionId, bool Clear, string[] Reasons);
