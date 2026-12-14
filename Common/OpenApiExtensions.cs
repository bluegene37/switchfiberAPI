using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace SwitchReadApi.Common;

public sealed class ServiceOrderWriteRequest
{
    public string? AccountNumber { get; set; }
    public DateTime? CreatedDate { get; set; }
    public DateTime? DateInstalled { get; set; }
    public string? FullName { get; set; }
    public string? ContactNumber { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Plan { get; set; }
    public string? Provider { get; set; }
    public string? Username { get; set; }
    public string? ConnectionType { get; set; }
    public string? RouterModemSN { get; set; }
    public string? Lcp { get; set; }
    public string? Nap { get; set; }
    public string? Port { get; set; }
    public string? Vlan { get; set; }
    public string? SupportStatus { get; set; }
    public string? Concern { get; set; }
    public string? ConnectionRemarks { get; set; }
    public string? PriorityLevel { get; set; }
    public string? VisitStatus { get; set; }
    public string? VisitBy { get; set; }
    public string? VisitWith { get; set; }
    public string? VisitWithOthers { get; set; }
    public string? VisitRemarks { get; set; }
    public string? ModifiedBy { get; set; }
    public string? UserEmail { get; set; }
    public string? RequestedBy { get; set; }
    public string? AssignedEmail { get; set; }
    public int? AssignedTeamId { get; set; }
    public string? RepairCategory { get; set; }
    public string? SupportRemarks { get; set; }
    public string? PulloutRemarks { get; set; }
    public decimal? ServiceCharge { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public string? AddressCoordinates { get; set; }
    public bool? DeleteClientSignature { get; set; }
    public bool? DeleteImage1 { get; set; }
    public bool? DeleteImage2 { get; set; }
    public bool? DeleteImage3 { get; set; }
    public bool? DeleteImage4 { get; set; }
    public bool? DeleteHouseFrontPicture { get; set; }
}

public static class OpenApiExtensions
{
    private static readonly HashSet<string> ExcludedNonListSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "health",
        "summary",
        "types",
        "entities",
        "options",
        "workload",
        "images",
        "active",
        "grouped"
    };

    private static readonly HashSet<string> ExcludedTerminalSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "assignments",
        "clocks"
    };

    private static readonly HashSet<string> SingleItemRouteEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "{id}",
        "{key}",
        "{idOrCode}",
        "{sessionUid}"
    };

    private static readonly string[] MultipartTextFields =
    [
        "accountNumber",
        "fullName",
        "contactNumber",
        "emailAddress",
        "address",
        "plan",
        "supportStatus",
        "visitStatus",
        "concern",
        "priorityLevel",
        "visitBy",
        "visitWith",
        "visitWithOthers",
        "visitRemarks",
        "supportRemarks",
        "repairCategory",
        "assignedEmail",
        "assignedTeamId",
        "modifiedBy",
        "userEmail",
        "requestedBy",
        "barangay",
        "city",
        "addressCoordinates"
    ];

    private static readonly string[] MultipartDeleteFlags =
    [
        "deleteClientSignature",
        "deleteImage1",
        "deleteImage2",
        "deleteImage3",
        "deleteImage4",
        "deleteHouseFrontPicture"
    ];

    private static readonly string[] MultipartFileFields =
    [
        "ClientSignature",
        "Image1",
        "Image2",
        "Image3",
        "Image4",
        "HouseFrontPicture"
    ];

    public static RouteHandlerBuilder WithJsonRequestBody<TRequest>(
        this RouteHandlerBuilder builder,
        bool required,
        string description)
    {
        return builder.AddOpenApiOperationTransformer(async (operation, context, ct) =>
        {
            var schema = await context.GetOrCreateSchemaAsync(typeof(TRequest), cancellationToken: ct);
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = required,
                Description = description,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType { Schema = schema }
                }
            };
        });
    }

    public static RouteHandlerBuilder WithServiceOrderWriteRequestBody(
        this RouteHandlerBuilder builder,
        string description)
    {
        return builder.AddOpenApiOperationTransformer(async (operation, context, ct) =>
        {
            var jsonSchema = await context.GetOrCreateSchemaAsync(typeof(ServiceOrderWriteRequest), cancellationToken: ct);

            var formProperties = new Dictionary<string, IOpenApiSchema>
            {
                ["data"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Description = "Optional JSON object string containing ServiceOrder fields"
                }
            };

            foreach (var field in MultipartTextFields)
            {
                formProperties[field] = new OpenApiSchema { Type = JsonSchemaType.String };
            }

            foreach (var flag in MultipartDeleteFlags)
            {
                formProperties[flag] = new OpenApiSchema { Type = JsonSchemaType.Boolean };
            }

            foreach (var fileField in MultipartFileFields)
            {
                formProperties[fileField] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Format = "binary"
                };
            }

            var multipartSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = formProperties
            };

            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Description = description,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType { Schema = jsonSchema },
                    ["multipart/form-data"] = new OpenApiMediaType { Schema = multipartSchema }
                }
            };
        });
    }

    public static void AddCommonQueryParameters(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context)
    {
        if (!string.Equals(context.Description.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var relativePath = (context.Description.RelativePath ?? string.Empty).Trim('/');
        if (string.IsNullOrEmpty(relativePath))
        {
            return;
        }

        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return;
        }

        foreach (var segment in segments)
        {
            if (ExcludedNonListSegments.Contains(segment))
            {
                return;
            }
        }

        var lastSegment = segments[^1];
        if (ExcludedTerminalSegments.Contains(lastSegment) ||
            SingleItemRouteEndings.Contains(lastSegment) ||
            (lastSegment.StartsWith('{') && lastSegment.EndsWith('}') && lastSegment.Contains("id", StringComparison.OrdinalIgnoreCase) &&
             !relativePath.Contains("applicationid", StringComparison.OrdinalIgnoreCase) &&
             !relativePath.Contains("AuditLogs", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        operation.Parameters ??= [];
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var param in operation.Parameters)
        {
            if (!string.IsNullOrWhiteSpace(param.Name))
            {
                existing.Add(param.Name);
            }
        }

        AddQueryParamIfMissing(operation.Parameters, existing, "pageNumber", JsonSchemaType.Integer, "1-based page number (default 1)");
        AddQueryParamIfMissing(operation.Parameters, existing, "pageSize", JsonSchemaType.Integer, "Page size between 1 and 500 (default 50)");
        AddQueryParamIfMissing(operation.Parameters, existing, "sortBy", JsonSchemaType.String, "Allowlisted camelCase field name to sort by");
        AddQueryParamIfMissing(operation.Parameters, existing, "sortDir", JsonSchemaType.String, "Sort direction (asc or desc)");
        AddQueryParamIfMissing(operation.Parameters, existing, "search", JsonSchemaType.String, "Case-insensitive substring search across key fields");
        AddQueryParamIfMissing(operation.Parameters, existing, "fresh", JsonSchemaType.Boolean, "Bypass OutputCache for an immediate database read");
    }

    private static void AddQueryParamIfMissing(
        IList<IOpenApiParameter> parameters,
        HashSet<string> existing,
        string name,
        JsonSchemaType type,
        string description)
    {
        if (!existing.Add(name))
        {
            return;
        }

        parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Query,
            Required = false,
            Description = description,
            Schema = new OpenApiSchema { Type = type }
        });
    }
}
