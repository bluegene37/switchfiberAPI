using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static partial class JobOrdersEndpoints
{
    private static void MapWorkflowRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/{id:int}/contract/pdf", async (
            int id,
            [FromQuery] bool? download,
            HttpContext ctx,
            JobOrderWorkflowService workflowService,
            CancellationToken ct) =>
        {
            var generated = await workflowService.GenerateContractPdfAsync(id, ct);
            if (!generated.Found || generated.PdfBytes is null)
            {
                return Results.NotFound(new { message = $"Job Order {id} not found." });
            }

            var fileName = generated.FileName ?? $"SwitchFiber-Subscription-Agreement-JO-{id}.pdf";
            if (download == true)
            {
                return Results.File(generated.PdfBytes, "application/pdf", fileDownloadName: fileName);
            }

            ctx.Response.Headers["Content-Disposition"] = $"inline; filename=\"{fileName}\"";
            return Results.Bytes(generated.PdfBytes, "application/pdf");
        })
        .RequireRateLimiting("ContractPdf")
        .WithSummary("Generate Job Order Subscription Agreement PDF");

        group.MapPost("/{id:int}/contract/send", async (
            int id,
            [FromQuery] bool? force,
            HttpContext ctx,
            JobOrderWorkflowService workflowService,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor: null, userCache, ct);
            var source = AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var triggerMode = force == true ? "MANUAL" : "AUTO";
            var result = await workflowService.SendContractEmailAsync(
                id,
                force == true,
                actor,
                source,
                ct,
                clientIp: clientIp,
                triggerMode: triggerMode);

            ctx.Response.Headers["X-Email-Notification"] = result.HeaderValue;

            if (!result.Found)
            {
                return Results.NotFound(new { message = result.SkippedReason ?? $"Job Order {id} not found." });
            }

            return Results.Ok(result);
        }).WithSummary("Generate and email Job Order Subscription Agreement PDF");

        group.MapPost("/{id:int}/sync-subscriber", async (
            int id,
            HttpContext ctx,
            JobOrderWorkflowService workflowService,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor: null, userCache, ct);
            var source = AuditRequestContext.ResolveSource(ctx);
            var result = await workflowService.EnsureSubscriberForActivatedJobOrderAsync(id, actor, source, ct);

            if (!result.Found)
            {
                return Results.NotFound(new { message = result.SkippedReason ?? $"Job Order {id} not found." });
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                return Results.Problem(
                    title: "Subscriber sync failed",
                    detail: result.Error,
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(result);
        }).WithSummary("Ensure activated Job Order has BILLING_DETAILS and RadiusUser records");
    }
}
