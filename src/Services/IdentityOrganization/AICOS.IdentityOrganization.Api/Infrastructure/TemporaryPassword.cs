using System.Security.Cryptography;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>Random first password for an account created by someone else: cryptographically random, one character of each kind, no look-alike characters.</summary>
public static class TemporaryPassword
{
    public const int DefaultLength = 12;

    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnpqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Symbols = "@#$%&*!?";

    public static string Generate(int length = DefaultLength)
    {
        if (length < 8)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "A temporary password needs at least 8 characters.");
        }

        var all = Upper + Lower + Digits + Symbols;
        var chars = new List<char>(length) { Pick(Upper), Pick(Lower), Pick(Digits), Pick(Symbols) };
        while (chars.Count < length)
        {
            chars.Add(Pick(all));
        }

        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars.ToArray());
    }

    private static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
}
