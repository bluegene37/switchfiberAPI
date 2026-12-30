using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Services;

public sealed record ServiceOrderImageSlotSpec(
    string SlotName,
    string DbColumnName,
    string JsonFieldName,
    string[] FileAliases,
    string[] DeleteAliases);

public sealed record ServiceOrderImageSlotPayload(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileContents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileDownloadName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url);

public sealed record ServiceOrderImagesResponse(
    int Id,
    ServiceOrderImageSlotPayload? ClientSignature,
    ServiceOrderImageSlotPayload? Image1,
    ServiceOrderImageSlotPayload? Image2,
    ServiceOrderImageSlotPayload? Image3,
    ServiceOrderImageSlotPayload? Image4,
    ServiceOrderImageSlotPayload? HouseFrontPicture);

public sealed class ServiceOrderImageStorage
{
    public static IReadOnlyList<ServiceOrderImageSlotSpec> Slots { get; } =
    [
        new(
            SlotName: "ClientSignature",
            DbColumnName: "ClientSignature",
            JsonFieldName: "clientSignature",
            FileAliases: ["ClientSignature", "clientSignature", "client_signature", "clientSignatureFile"],
            DeleteAliases: ["deleteClientSignature", "delete_client_signature"]),
        new(
            SlotName: "Image1",
            DbColumnName: "Image1",
            JsonFieldName: "image1",
            FileAliases: ["Image1", "image1", "image_1", "image1File"],
            DeleteAliases: ["deleteImage1", "delete_image1", "delete_image_1"]),
        new(
            SlotName: "Image2",
            DbColumnName: "Image2",
            JsonFieldName: "image2",
            FileAliases: ["Image2", "image2", "image_2", "image2File"],
            DeleteAliases: ["deleteImage2", "delete_image2", "delete_image_2"]),
        new(
            SlotName: "Image3",
            DbColumnName: "Image3",
            JsonFieldName: "image3",
            FileAliases: ["Image3", "image3", "image_3", "image3File"],
            DeleteAliases: ["deleteImage3", "delete_image3", "delete_image_3"]),
        new(
            SlotName: "Image4",
            DbColumnName: "Image4",
            JsonFieldName: "image4",
            FileAliases: ["Image4", "image4", "image_4", "image4File"],
            DeleteAliases: ["deleteImage4", "delete_image4", "delete_image_4"]),
        new(
            SlotName: "HouseFrontPicture",
            DbColumnName: "housefrontpicture",
            JsonFieldName: "houseFrontPicture",
            FileAliases: ["HouseFrontPicture", "houseFrontPicture", "housefrontpicture", "house_front_picture", "houseFrontPictureFile"],
            DeleteAliases: ["deleteHouseFrontPicture", "delete_house_front_picture", "deleteHousefrontpicture"])
    ];

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".pdf"
    };

    private static readonly IReadOnlyDictionary<string, string> ContentTypeToExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/jpeg"] = ".jpg",
            ["image/jpg"] = ".jpg",
            ["image/png"] = ".png",
            ["image/webp"] = ".webp",
            ["image/gif"] = ".gif",
            ["image/heic"] = ".heic",
            ["image/heif"] = ".heif",
            ["application/pdf"] = ".pdf"
        };

    private static readonly IReadOnlyDictionary<string, string> ExtensionToContentType =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".webp"] = "image/webp",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".heic"] = "image/heic",
            [".heif"] = "image/heif",
            [".pdf"] = "application/pdf"
        };

    private readonly ImagesOptions _options;
    private readonly ILogger<ServiceOrderImageStorage> _logger;

    public ServiceOrderImageStorage(IOptions<ImagesOptions> options, ILogger<ServiceOrderImageStorage> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public long MaxFileSizeBytes => _options.MaxFileSizeBytes > 0 ? _options.MaxFileSizeBytes : 15L * 1024L * 1024L;

    public string? ValidateFile(IFormFile file, string slotJsonName, out string normalizedExtension)
    {
        normalizedExtension = ResolveExtension(file);

        if (file.Length <= 0)
        {
            return $"Uploaded file for '{slotJsonName}' cannot be empty.";
        }

        if (file.Length > MaxFileSizeBytes)
        {
            var maxMb = Math.Round(MaxFileSizeBytes / (1024.0 * 1024.0), 1);
            return $"Uploaded file for '{slotJsonName}' exceeds the maximum allowed size of {maxMb} MB.";
        }

        if (string.IsNullOrEmpty(normalizedExtension) || !AllowedExtensions.Contains(normalizedExtension))
        {
            return $"Unsupported file extension '{normalizedExtension}' for '{slotJsonName}'. Allowed: {string.Join(", ", AllowedExtensions)}.";
        }

        var contentType = (file.ContentType ?? string.Empty).Split(';')[0].Trim();
        if (!string.IsNullOrEmpty(contentType) &&
            !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
            !ContentTypeToExtension.ContainsKey(contentType))
        {
            return $"Unsupported MIME content type '{contentType}' for '{slotJsonName}'.";
        }

        Span<byte> header = stackalloc byte[16];
        var bytesRead = 0;
        using (var stream = file.OpenReadStream())
        {
            while (bytesRead < header.Length)
            {
                var read = stream.Read(header[bytesRead..]);
                if (read <= 0)
                {
                    break;
                }

                bytesRead += read;
            }
        }

        if (!HasValidMagicSignature(normalizedExtension, header[..bytesRead]))
        {
            return $"Uploaded file for '{slotJsonName}' does not have a valid {normalizedExtension} file signature.";
        }

        if (string.IsNullOrWhiteSpace(_options.ServiceOrderRootFolder))
        {
            return "Images:ServiceOrderRootFolder is not configured on this server.";
        }

        return null;
    }

    internal static bool HasValidMagicSignature(string extension, ReadOnlySpan<byte> header)
    {
        switch (extension.Trim().ToLowerInvariant())
        {
            case ".jpg":
            case ".jpeg":
                return header.Length >= 3 &&
                       header[0] == 0xFF &&
                       header[1] == 0xD8 &&
                       header[2] == 0xFF;

            case ".png":
                return header.Length >= 8 &&
                       header[0] == 0x89 &&
                       header[1] == 0x50 &&
                       header[2] == 0x4E &&
                       header[3] == 0x47 &&
                       header[4] == 0x0D &&
                       header[5] == 0x0A &&
                       header[6] == 0x1A &&
                       header[7] == 0x0A;

            case ".gif":
                return header.Length >= 6 &&
                       header[0] == 'G' &&
                       header[1] == 'I' &&
                       header[2] == 'F' &&
                       header[3] == '8' &&
                       (header[4] == '7' || header[4] == '9') &&
                       header[5] == 'a';

            case ".webp":
                return header.Length >= 12 &&
                       header[0] == 'R' &&
                       header[1] == 'I' &&
                       header[2] == 'F' &&
                       header[3] == 'F' &&
                       header[8] == 'W' &&
                       header[9] == 'E' &&
                       header[10] == 'B' &&
                       header[11] == 'P';

            case ".pdf":
                return header.Length >= 5 &&
                       header[0] == '%' &&
                       header[1] == 'P' &&
                       header[2] == 'D' &&
                       header[3] == 'F' &&
                       header[4] == '-';

            case ".heic":
            case ".heif":
                if (header.Length < 12 ||
                    header[4] != 'f' || header[5] != 't' || header[6] != 'y' || header[7] != 'p')
                {
                    return false;
                }

                var brand = header.Slice(8, 4);
                return brand.SequenceEqual("heic"u8) ||
                       brand.SequenceEqual("heix"u8) ||
                       brand.SequenceEqual("hevc"u8) ||
                       brand.SequenceEqual("hevx"u8) ||
                       brand.SequenceEqual("heim"u8) ||
                       brand.SequenceEqual("heis"u8) ||
                       brand.SequenceEqual("hevm"u8) ||
                       brand.SequenceEqual("hevs"u8) ||
                       brand.SequenceEqual("mif1"u8) ||
                       brand.SequenceEqual("msf1"u8);

            default:
                return false;
        }
    }

    public async Task<string> SaveAsync(int serviceOrderId, string slotName, IFormFile file, CancellationToken ct)
    {
        if (serviceOrderId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(serviceOrderId));
        }

        var rootFull = GetNormalizedRootFullPath()
            ?? throw new InvalidOperationException("Images:ServiceOrderRootFolder is not configured.");

        var ext = ResolveExtension(file);
        if (string.IsNullOrEmpty(ext) || !AllowedExtensions.Contains(ext))
        {
            throw new InvalidOperationException($"Unsupported file extension '{ext}'.");
        }

        var orderDir = Path.GetFullPath(Path.Combine(rootFull, serviceOrderId.ToString()));
        EnsureInsideRoot(orderDir, rootFull);
        Directory.CreateDirectory(orderDir);

        DeleteSlotPatternFiles(orderDir, serviceOrderId, slotName);

        var fileName = $"{serviceOrderId}-{slotName}{ext}";
        var fullTargetPath = Path.GetFullPath(Path.Combine(orderDir, fileName));
        EnsureInsideRoot(fullTargetPath, rootFull);

        await using (var stream = new FileStream(fullTargetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await file.CopyToAsync(stream, ct);
        }

        return fullTargetPath;
    }

    public async Task<(string TempPath, string FinalPath)> StageUploadAsync(
        int serviceOrderId,
        string slotName,
        IFormFile file,
        CancellationToken ct)
    {
        if (serviceOrderId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(serviceOrderId));
        }

        var rootFull = GetNormalizedRootFullPath()
            ?? throw new InvalidOperationException("Images:ServiceOrderRootFolder is not configured.");

        var ext = ResolveExtension(file);
        if (string.IsNullOrEmpty(ext) || !AllowedExtensions.Contains(ext))
        {
            throw new InvalidOperationException($"Unsupported file extension '{ext}'.");
        }

        var orderDir = Path.GetFullPath(Path.Combine(rootFull, serviceOrderId.ToString()));
        EnsureInsideRoot(orderDir, rootFull);
        Directory.CreateDirectory(orderDir);

        var tempFileName = $".{serviceOrderId}-{slotName}-{Guid.NewGuid():N}.tmp";
        var tempFullPath = Path.GetFullPath(Path.Combine(orderDir, tempFileName));
        EnsureInsideRoot(tempFullPath, rootFull);

        var finalFileName = $"{serviceOrderId}-{slotName}{ext}";
        var finalFullPath = Path.GetFullPath(Path.Combine(orderDir, finalFileName));
        EnsureInsideRoot(finalFullPath, rootFull);

        await using (var stream = new FileStream(tempFullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await file.CopyToAsync(stream, ct);
        }

        return (tempFullPath, finalFullPath);
    }

    public void CommitStagedUpload(int serviceOrderId, string slotName, string tempPath, string finalPath)
    {
        var rootFull = GetNormalizedRootFullPath()
            ?? throw new InvalidOperationException("Images:ServiceOrderRootFolder is not configured.");

        var resolvedTemp = Path.GetFullPath(tempPath);
        var resolvedFinal = Path.GetFullPath(finalPath);
        EnsureInsideRoot(resolvedTemp, rootFull);
        EnsureInsideRoot(resolvedFinal, rootFull);

        var orderDir = Path.GetFullPath(Path.Combine(rootFull, serviceOrderId.ToString()));
        EnsureInsideRoot(orderDir, rootFull);
        DeleteSlotPatternFiles(orderDir, serviceOrderId, slotName);

        File.Move(resolvedTemp, resolvedFinal, overwrite: true);
    }

    public void DeleteSlotFiles(int serviceOrderId, string slotName, string? existingStoredPath)
    {
        var rootFull = GetNormalizedRootFullPath();
        if (rootFull is null)
        {
            return;
        }

        if (serviceOrderId > 0)
        {
            var orderDir = Path.GetFullPath(Path.Combine(rootFull, serviceOrderId.ToString()));
            if (IsInsideRoot(orderDir, rootFull))
            {
                DeleteSlotPatternFiles(orderDir, serviceOrderId, slotName);
            }
        }

        if (!string.IsNullOrWhiteSpace(existingStoredPath))
        {
            TryDeleteSafePath(existingStoredPath, rootFull);
        }
    }

    public void TryDeleteFileSafe(string? fullPath)
    {
        var rootFull = GetNormalizedRootFullPath();
        if (rootFull is null || string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        TryDeleteSafePath(fullPath, rootFull);
    }

    public async Task<ServiceOrderImageSlotPayload?> ReadSlotAsync(string? storedPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(storedPath))
        {
            return null;
        }

        var trimmed = storedPath.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new ServiceOrderImageSlotPayload(
                FileContents: null,
                ContentType: null,
                FileDownloadName: null,
                Url: trimmed);
        }

        var rootFull = GetNormalizedRootFullPath();
        if (rootFull is null)
        {
            return null;
        }

        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return null;
            }

            var resolved = Path.GetFullPath(trimmed);
            if (!IsInsideRoot(resolved, rootFull) || !File.Exists(resolved))
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(resolved, ct);
            var ext = Path.GetExtension(resolved);
            var contentType = ExtensionToContentType.TryGetValue(ext, out var ctVal)
                ? ctVal
                : "application/octet-stream";

            return new ServiceOrderImageSlotPayload(
                FileContents: Convert.ToBase64String(bytes),
                ContentType: contentType,
                FileDownloadName: Path.GetFileName(resolved),
                Url: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read ServiceOrder image slot from path {StoredPath}.", trimmed);
            return null;
        }
    }

    private string? GetNormalizedRootFullPath()
    {
        if (string.IsNullOrWhiteSpace(_options.ServiceOrderRootFolder))
        {
            return null;
        }

        return Path.GetFullPath(_options.ServiceOrderRootFolder.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string ResolveExtension(IFormFile file)
    {
        var ext = Path.GetExtension(file.FileName ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(ext))
        {
            return ext;
        }

        var contentType = (file.ContentType ?? string.Empty).Split(';')[0].Trim();
        return ContentTypeToExtension.TryGetValue(contentType, out var mapped) ? mapped : string.Empty;
    }

    private static bool IsInsideRoot(string candidateFullPath, string rootFull)
    {
        var normalized = candidateFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalized, rootFull, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = rootFull + Path.DirectorySeparatorChar;
        return candidateFullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureInsideRoot(string candidateFullPath, string rootFull)
    {
        if (!IsInsideRoot(candidateFullPath, rootFull))
        {
            throw new InvalidOperationException("Resolved image path escapes configured root directory.");
        }
    }

    private void DeleteSlotPatternFiles(string orderDir, int serviceOrderId, string slotName)
    {
        if (!Directory.Exists(orderDir))
        {
            return;
        }

        var pattern = $"{serviceOrderId}-{slotName}.*";
        foreach (var existing in Directory.GetFiles(orderDir, pattern))
        {
            try
            {
                File.Delete(existing);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed deleting previous image file {FilePath}.", existing);
            }
        }
    }

    private void TryDeleteSafePath(string storedPath, string rootFull)
    {
        try
        {
            if (!Path.IsPathFullyQualified(storedPath))
            {
                return;
            }

            var resolved = Path.GetFullPath(storedPath);
            if (IsInsideRoot(resolved, rootFull) && File.Exists(resolved))
            {
                File.Delete(resolved);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting ServiceOrder image file {StoredPath}.", storedPath);
        }
    }
}
