using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class AuthPasswordEndpoints
{
    public static void MapAuthPasswordEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/auth")
            .WithTags("Auth v2")
            .RequireRateLimiting("AuthEndpoints");

        group.MapPost("/forgot-password", async (
            HttpContext ctx,
            [FromBody] ForgotPasswordV2Request request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.ForgotPasswordAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Request a self-service password reset email via SwitchReadApi email gateway (v2)")
        .Produces<ForgotPasswordV2Response>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/admin/send-password-reset", async (
            HttpContext ctx,
            [FromBody] AdminSendPasswordResetRequest request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.AdminSendPasswordResetAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Send an admin password reset or new-account setup email with honest delivery status (v2)")
        .Produces<AdminSendPasswordResetResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/reset-password/validate", async (
            HttpContext ctx,
            [FromBody] ValidateResetTokenRequest request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.ValidateResetTokenAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Validate a password reset or setup token before rendering the reset form (v2)")
        .Produces<ValidateResetTokenResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/reset-password", async (
            HttpContext ctx,
            [FromBody] ResetPasswordV2Request request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.ResetPasswordAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Consume a one-time reset token and update password with policy enforcement (v2)")
        .Produces<ResetPasswordV2Response>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status410Gone)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/change-password", async (
            HttpContext ctx,
            [FromBody] ChangePasswordV2Request request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.ChangePasswordAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Change password after verifying current password and enforcing password policy (v2)")
        .Produces<ChangePasswordV2Response>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/verify-password", async (
            HttpContext ctx,
            [FromBody] VerifyPasswordV2Request request,
            PasswordLifecycleService service,
            CancellationToken ct) =>
        {
            var outcome = await service.VerifyPasswordAsync(ctx, request, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Value)
                : outcome.FailureResult!;
        })
        .WithSummary("Rate-limited password re-verification without writing fake login audit logs (v2)")
        .Produces<VerifyPasswordV2Response>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);
    }
}
