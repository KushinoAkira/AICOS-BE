using System.Text.RegularExpressions;
using AICOS.BuildingBlocks.Validation;

namespace AICOS.IdentityOrganization.Api.Features.Common;

/// <summary>Identity-specific input rules on top of <see cref="CommonRules"/> (username and password policy).</summary>
internal static partial class InputRules
{
    public const int PasswordMinLength = 8;
    public const int PasswordMaxLength = 100;

    /// <summary>Optional: 3-50 chars of letters, digits, '.', '_' ; must start with a letter; cannot contain '@'.</summary>
    public static void Username(ValidationErrors errors, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !UsernameRegex().IsMatch(value.Trim()))
        {
            errors.Add(field, "Tên đăng nhập gồm 3-50 ký tự, bắt đầu bằng chữ cái và chỉ có chữ cái, chữ số, dấu '.' hoặc '_'.");
        }
    }

    /// <summary>8-100 characters with at least one letter and one digit; confirmation must match.</summary>
    public static void NewPassword(ValidationErrors errors, string field, string? password, string confirmField, string? confirmation)
    {
        if (string.IsNullOrEmpty(password))
        {
            errors.Add(field, "Nhập mật khẩu.");
        }
        else
        {
            if (password.Length is < PasswordMinLength or > PasswordMaxLength)
            {
                errors.Add(field, $"Mật khẩu gồm {PasswordMinLength}-{PasswordMaxLength} ký tự.");
            }

            if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            {
                errors.Add(field, "Mật khẩu cần có cả chữ cái và chữ số.");
            }
        }

        if (password != confirmation)
        {
            errors.Add(confirmField, "Mật khẩu nhập lại chưa khớp.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9._]{2,49}$")]
    private static partial Regex UsernameRegex();
}
