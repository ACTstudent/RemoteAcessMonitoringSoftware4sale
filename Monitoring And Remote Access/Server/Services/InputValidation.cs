using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Shared.Contracts;

namespace Server.Services;

/// <summary>
/// Centralized common-sense input validation for CRUD forms, account
/// credentials, and policy targets across Admin, Teacher, and Class services.
/// </summary>
public static partial class InputValidation
{
    public const int AdminPasswordMinLength = 12;
    public const int AccountPasswordMinLength = 8;
    public const int PasswordMaxLength = 256;

    public const int UsernameMinLength = 2;
    public const int UsernameMaxLength = 50;
    public const int StudentNumberMaxLength = 20;
    public const int NameMaxLength = 100;
    public const int EmailMaxLength = 100;
    public const int ContactMaxLength = 50;
    public const int StationMaxLength = 50;
    public const int SectionMaxLength = 50;
    public const int RoleNameMaxLength = 50;
    public const int RoleDescriptionMaxLength = 200;
    public const int SessionRuleNameMaxLength = 100;
    public const int SessionDurationMinMinutes = 1;
    public const int SessionDurationMaxMinutes = 1440;
    public const int RuleTargetMaxLength = 200;
    public const int BlacklistValueMaxLength = 300;
    public const int CategoryNameMaxLength = 100;
    public const int CategoryPatternMaxLength = 300;
    public const int DescriptionMaxLength = 500;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._@-]*$")]
    private static partial Regex UsernameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex StudentNumberRegex();

    [GeneratedRegex(@"^[0-9+\-\s().]+$")]
    private static partial Regex ContactNumberRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]*$")]
    private static partial Regex StationNameRegex();

    public static bool ContainsControlChars(string value) => value.Any(char.IsControl);

    public static bool TryValidateRequiredText(
        string? raw,
        string fieldLabel,
        int maxLength,
        out string normalized,
        out string error,
        int minLength = 1)
    {
        normalized = raw?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            error = $"{fieldLabel} is required.";
            return false;
        }
        if (normalized.Length < minLength)
        {
            error = $"{fieldLabel} must be at least {minLength} characters.";
            return false;
        }
        if (normalized.Length > maxLength)
        {
            error = $"{fieldLabel} cannot exceed {maxLength} characters.";
            return false;
        }
        if (ContainsControlChars(normalized))
        {
            error = $"{fieldLabel} contains invalid control characters.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateOptionalText(
        string? raw,
        string fieldLabel,
        int maxLength,
        out string normalized,
        out string error)
    {
        normalized = raw?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            error = string.Empty;
            return true;
        }
        if (normalized.Length > maxLength)
        {
            error = $"{fieldLabel} cannot exceed {maxLength} characters.";
            return false;
        }
        if (ContainsControlChars(normalized))
        {
            error = $"{fieldLabel} contains invalid control characters.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateUsername(string? raw, out string normalized, out string error)
    {
        if (!TryValidateRequiredText(raw, "Username", UsernameMaxLength, out normalized, out error, UsernameMinLength))
            return false;
        if (!UsernameRegex().IsMatch(normalized))
        {
            error = "Username must start with a letter or number and contain only letters, numbers, ., _, -, or @ with no spaces.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateStudentNumber(string? raw, out string normalized, out string error)
    {
        if (!TryValidateRequiredText(raw, "Student ID / LRN", StudentNumberMaxLength, out normalized, out error, 1))
            return false;
        if (!StudentNumberRegex().IsMatch(normalized))
        {
            error = "Student ID / LRN must start with a letter or number and use only letters, numbers, ., _, or - with no spaces.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidatePassword(
        string? raw,
        int minLength,
        string accountLabel,
        out string normalized,
        out string error)
    {
        normalized = raw?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            error = $"A password is required for {accountLabel}.";
            return false;
        }
        if (normalized.Length < minLength)
        {
            error = $"Password for {accountLabel} must be at least {minLength} characters.";
            return false;
        }
        if (normalized.Length > PasswordMaxLength)
        {
            error = $"Password cannot exceed {PasswordMaxLength} characters.";
            return false;
        }
        if (ContainsControlChars(normalized))
        {
            error = "Password contains invalid control characters.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateEmail(string? raw, out string normalized, out string error)
    {
        if (!TryValidateOptionalText(raw, "Email address", EmailMaxLength, out normalized, out error))
            return false;
        if (normalized.Length == 0) return true;
        if (normalized.Any(char.IsWhiteSpace) || !new EmailAddressAttribute().IsValid(normalized))
        {
            error = "Enter a valid email address, or leave it empty.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateContactNumber(string? raw, out string normalized, out string error)
    {
        if (!TryValidateOptionalText(raw, "Contact number", ContactMaxLength, out normalized, out error))
            return false;
        if (normalized.Length == 0) return true;
        if (!ContactNumberRegex().IsMatch(normalized) || !normalized.Any(char.IsDigit))
        {
            error = "Contact number can contain only digits, spaces, +, -, parentheses, and dots.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidateStationName(string? raw, out string normalized, out string error)
    {
        if (!TryValidateRequiredText(raw, "Laboratory station name", StationMaxLength, out normalized, out error, 1))
            return false;
        if (!StationNameRegex().IsMatch(normalized))
        {
            error = "Station name must start with a letter or number and use only letters, numbers, spaces, ., _, or -.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryValidatePolicyTarget(
        string targetType,
        string? raw,
        string fieldLabel,
        int maxLength,
        out string normalized,
        out string error)
    {
        if (!TryValidateRequiredText(raw, fieldLabel, maxLength, out normalized, out error, 1))
            return false;

        var isWebsite = string.Equals(targetType, "Website", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(targetType, "Domain", StringComparison.OrdinalIgnoreCase);

        if (isWebsite)
        {
            if (normalized.Any(char.IsWhiteSpace) || PolicyPatternMatcher.NormalizeDomainPattern(normalized) is null)
            {
                error = $"{fieldLabel} must be a valid domain or wildcard pattern (for example, example.com or *.example.com) with no spaces.";
                return false;
            }
        }
        else if (normalized.IndexOfAny(new[] { '<', '>', '|', '"' }) >= 0)
        {
            error = $"{fieldLabel} contains invalid path characters (<, >, |, or \").";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
