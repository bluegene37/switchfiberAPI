using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace SwitchReadApi.Services;

public static class PasswordPolicyValidator
{
    public const int MinLength = 8;
    public const int MaxLength = 128;

    private static readonly HashSet<string> CommonWeakPasswords = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "password123",
        "12345678",
        "123456789",
        "qwerty123",
        "admin123",
        "welcome123",
        "switchfiber",
        "switchfiber123",
        "letmein123",
        "changeme",
        "p@ssw0rd",
        "passw0rd",
        "iloveyou"
    };

    public static (bool Valid, string Error) Validate(
        string? password,
        string? username = null,
        string? email = null,
        bool matchesCurrentPassword = false)
    {
        var pwd = password ?? string.Empty;
        if (pwd.Length == 0)
        {
            return (false, "Password is required.");
        }

        if (pwd.Length < MinLength)
        {
            return (false, $"Password must be at least {MinLength} characters long.");
        }

        if (pwd.Length > MaxLength)
        {
            return (false, $"Password must be {MaxLength} characters or fewer.");
        }

        if (!string.Equals(pwd, pwd.Trim(), StringComparison.Ordinal))
        {
            return (false, "Password cannot start or end with a space.");
        }

        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hasSpecial = false;

        foreach (var ch in pwd)
        {
            if (char.IsUpper(ch))
            {
                hasUpper = true;
            }
            else if (char.IsLower(ch))
            {
                hasLower = true;
            }
            else if (char.IsDigit(ch))
            {
                hasDigit = true;
            }
            else if (!char.IsWhiteSpace(ch))
            {
                hasSpecial = true;
            }
        }

        if (!hasUpper)
        {
            return (false, "Password must include at least one uppercase letter.");
        }

        if (!hasLower)
        {
            return (false, "Password must include at least one lowercase letter.");
        }

        if (!hasDigit)
        {
            return (false, "Password must include at least one number.");
        }

        if (!hasSpecial)
        {
            return (false, "Password must include at least one special character.");
        }

        if (CommonWeakPasswords.Contains(pwd))
        {
            return (false, "Choose a less common password.");
        }

        var lowerPwd = pwd.ToLowerInvariant();
        var cleanUsername = username?.Trim() ?? string.Empty;
        if (cleanUsername.Length >= 3 &&
            lowerPwd.Contains(cleanUsername.ToLowerInvariant(), StringComparison.Ordinal))
        {
            return (false, "Password cannot contain your username or email name.");
        }

        var cleanEmail = email?.Trim() ?? string.Empty;
        var atIdx = cleanEmail.IndexOf('@');
        if (atIdx > 0)
        {
            var localPart = cleanEmail[..atIdx].Trim();
            if (localPart.Length >= 3 &&
                lowerPwd.Contains(localPart.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return (false, "Password cannot contain your username or email name.");
            }
        }

        if (matchesCurrentPassword)
        {
            return (false, "New password must be different from your current password.");
        }

        return (true, string.Empty);
    }

    public static bool IsAspNetIdentityHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var decoded = Convert.FromBase64String(value);
            return decoded.Length >= 13 && (decoded[0] == 0x00 || decoded[0] == 0x01);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool VerifyPassword(
        IPasswordHasher<object> hasher,
        string? storedPassword,
        string providedPassword,
        out bool needsRehash)
    {
        needsRehash = false;
        if (string.IsNullOrEmpty(storedPassword))
        {
            return false;
        }

        if (IsAspNetIdentityHash(storedPassword))
        {
            try
            {
                var verify = hasher.VerifyHashedPassword(null!, storedPassword, providedPassword);
                needsRehash = verify == PasswordVerificationResult.SuccessRehashNeeded;
                return verify != PasswordVerificationResult.Failed;
            }
            catch (FormatException)
            {
                // Fall through to legacy plaintext comparison
            }
        }

        var storedBytes = Encoding.UTF8.GetBytes(storedPassword);
        var providedBytes = Encoding.UTF8.GetBytes(providedPassword);
        var matchesPlaintext = storedBytes.Length == providedBytes.Length &&
                               CryptographicOperations.FixedTimeEquals(storedBytes, providedBytes);
        needsRehash = matchesPlaintext;
        return matchesPlaintext;
    }

    public static string MaskEmail(string? email)
    {
        var clean = email?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        var atIdx = clean.IndexOf('@');
        if (atIdx <= 0)
        {
            return clean;
        }

        var local = clean[..atIdx];
        var domain = clean[atIdx..];
        if (local.Length <= 1)
        {
            return $"*{domain}";
        }

        if (local.Length == 2)
        {
            return $"{local[0]}*{domain}";
        }

        return $"{local[0]}***{local[^1]}{domain}";
    }

    public static string MaskUsername(string? username)
    {
        var clean = username?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        if (clean.Length <= 2)
        {
            return $"{clean[0]}*";
        }

        return $"{clean[0]}***{clean[^1]}";
    }
}
