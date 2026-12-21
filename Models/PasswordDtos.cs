namespace SwitchReadApi.Models;

public sealed record ForgotPasswordV2Request(
    string? Username,
    string? Email,
    string? Identifier);

public sealed record ForgotPasswordV2Response(
    string Message,
    int CooldownSeconds);

public sealed record AdminSendPasswordResetRequest(
    int? UserId,
    string? Username,
    string? Email,
    string? Purpose);

public sealed record AdminSendPasswordResetResponse(
    bool Sent,
    bool Attempted,
    int UserId,
    string Username,
    string RecipientEmail,
    string? EffectiveRecipient,
    bool IsRedirected,
    string Purpose,
    DateTime ExpiresAtUtc,
    string? Provider,
    long? EmailLogId,
    string? SkippedReason,
    string? Error,
    int CooldownSeconds);

public sealed record ValidateResetTokenRequest(
    string? Token);

public sealed record ValidateResetTokenResponse(
    bool Valid,
    string Status,
    string? Message,
    string? Purpose,
    DateTime? ExpiresAtUtc,
    string? MaskedEmail,
    string? MaskedUsername);

public sealed record ResetPasswordV2Request(
    string? Token,
    string? NewPassword);

public sealed record ResetPasswordV2Response(
    string Message);

public sealed record ChangePasswordV2Request(
    int? UserId,
    string? Identifier,
    string? CurrentPassword,
    string? NewPassword);

public sealed record ChangePasswordV2Response(
    string Message,
    DateTime ChangedAtUtc);

public sealed record VerifyPasswordV2Request(
    string? Identifier,
    string? Password,
    bool RequireAdminRole = true,
    string? Purpose = null);

public sealed record VerifyPasswordV2UserDto(
    int Id,
    string Username,
    string? Email,
    string? FirstName,
    string? LastName,
    string? RoleCode,
    string? RoleName);

public sealed record VerifyPasswordV2Response(
    bool Verified,
    VerifyPasswordV2UserDto User);
