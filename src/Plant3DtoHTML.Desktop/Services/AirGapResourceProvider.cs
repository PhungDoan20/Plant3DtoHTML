using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Plant3DtoHTML.Core.Packaging;

namespace Plant3DtoHTML.Desktop.Services;

public sealed record AirGapResponse(
    int StatusCode,
    string ReasonPhrase,
    string ContentType,
    byte[] Body,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null);

/// <summary>
/// Pure C# air-gapped virtual resource provider serving ONLY https://p3d.local/
/// strictly from Plant3DtoHTML.Core embedded resources and the active in-memory DesktopSessionHost.
/// Blocks 100% of external URIs with 403 Forbidden.
/// </summary>
public sealed partial class AirGapResourceProvider
{
    public const string VirtualScheme = "https";
    public const string VirtualHost = "p3d.local";
    public const string VirtualOrigin = "https://p3d.local";
    public const string EntryUrl = "https://p3d.local/index.html";

    public const string StrictCspHeader =
        "default-src 'none'; " +
        "script-src https://p3d.local 'unsafe-inline'; " +
        "style-src https://p3d.local 'unsafe-inline'; " +
        "img-src https://p3d.local data: blob:; " +
        "connect-src https://p3d.local; " +
        "font-src https://p3d.local data:; " +
        "worker-src https://p3d.local blob:; " +
        "object-src 'none'; " +
        "frame-src 'none'; " +
        "base-uri https://p3d.local; " +
        "form-action 'none';";

    private static readonly string[] OrderedViewerScripts =
    [
        "binaryDecoder.js",
        "sceneManager.js",
        "pickingEngine.js",
        "cameraControls.js",
        "sectionGizmo.js",
        "uiController.js"
    ];

    private static readonly IReadOnlyDictionary<string, (string LogicalName, string ContentType)> StaticAssetRoutes =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["/styles.css"] = ("Viewer.styles.css", "text/css; charset=utf-8"),
            ["/vendor/three.bundle.js"] = ("Viewer.vendor.three.bundle.js", "application/javascript; charset=utf-8"),
            ["/js/binaryDecoder.js"] = ("Viewer.js.binaryDecoder.js", "application/javascript; charset=utf-8"),
            ["/js/sceneManager.js"] = ("Viewer.js.sceneManager.js", "application/javascript; charset=utf-8"),
            ["/js/pickingEngine.js"] = ("Viewer.js.pickingEngine.js", "application/javascript; charset=utf-8"),
            ["/js/cameraControls.js"] = ("Viewer.js.cameraControls.js", "application/javascript; charset=utf-8"),
            ["/js/sectionGizmo.js"] = ("Viewer.js.sectionGizmo.js", "application/javascript; charset=utf-8"),
            ["/js/uiController.js"] = ("Viewer.js.uiController.js", "application/javascript; charset=utf-8")
        };

    private static readonly IReadOnlyDictionary<string, string> StaticSecurityHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Content-Type-Options"] = "nosniff",
            ["Content-Security-Policy"] = StrictCspHeader,
            ["Cache-Control"] = "no-store"
        };

    private static readonly JsonSerializerOptions BootJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly byte[] ForbiddenBody =
        Encoding.UTF8.GetBytes("403 Forbidden: Air-gapped offline viewer blocks all external requests.");

    private static readonly byte[] NotFoundBody =
        Encoding.UTF8.GetBytes("404 Not Found");

    private readonly Assembly _coreAssembly;
    private readonly DesktopSessionHost? _sessionHost;
    private volatile DesktopModelSnapshot? _overrideSnapshot;

    public AirGapResourceProvider(DesktopSessionHost? sessionHost = null, Assembly? coreAssembly = null)
    {
        _sessionHost = sessionHost;
        _coreAssembly = coreAssembly ?? typeof(HtmlPackager).Assembly;
    }

    /// <summary>
    /// Overrides the active snapshot directly (useful for unit tests without disk I/O).
    /// </summary>
    public void SetSnapshot(DesktopModelSnapshot? snapshot)
    {
        _overrideSnapshot = snapshot;
    }

    /// <summary>
    /// Strict air-gap URI gate: returns true ONLY for exact https://p3d.local/ URIs with no traversal or userinfo.
    /// </summary>
    public static bool IsAllowedUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
            return false;

        if (ContainsUnsafeRawTraversal(rawUri))
            return false;

        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? parsed))
            return false;

        return IsAllowedUri(parsed);
    }

    /// <summary>
    /// Strict air-gap URI gate: returns true ONLY for exact https://p3d.local/ URIs on default port 443.
    /// </summary>
    public static bool IsAllowedUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (!string.Equals(uri.Scheme, VirtualScheme, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!uri.IsDefaultPort)
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (ContainsUnsafeRawTraversal(uri.OriginalString))
            return false;

        string decodedPath;
        try
        {
            decodedPath = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        catch
        {
            return false;
        }

        if (decodedPath.Contains("..", StringComparison.Ordinal) ||
            decodedPath.Contains('\\') ||
            decodedPath.Contains('\0'))
        {
            return false;
        }

        return true;
    }

    public AirGapResponse ResolveRequest(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri) || ContainsUnsafeRawTraversal(rawUri))
            return CreateForbidden();

        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? uri))
            return CreateForbidden();

        return ResolveRequest(uri);
    }

    public AirGapResponse ResolveRequest(Uri? uri)
    {
        if (!IsAllowedUri(uri))
            return CreateForbidden();

        string path = uri!.AbsolutePath;
        if (string.Equals(path, "/", StringComparison.Ordinal) ||
            string.Equals(path, "/index.html", StringComparison.Ordinal))
        {
            return BuildIndexHtmlResponse();
        }

        if (string.Equals(path, "/favicon.ico", StringComparison.Ordinal))
        {
            return new AirGapResponse(204, "No Content", "image/x-icon", Array.Empty<byte>(), StaticSecurityHeaders);
        }

        if (StaticAssetRoutes.TryGetValue(path, out var asset))
        {
            byte[]? bytes = ReadEmbeddedResourceBytes(asset.LogicalName);
            if (bytes is null)
                return CreateNotFound();

            return new AirGapResponse(200, "OK", asset.ContentType, bytes, StaticSecurityHeaders);
        }

        DesktopModelSnapshot snapshot = GetActiveSnapshot();

        if (string.Equals(path, "/model/review.json", StringComparison.Ordinal))
        {
            string reviewJson = string.IsNullOrWhiteSpace(snapshot.ReviewJson) ? "{}" : snapshot.ReviewJson;
            return new AirGapResponse(
                200,
                "OK",
                "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes(reviewJson),
                StaticSecurityHeaders);
        }

        if (TryParseIndexedSegment(path, "/model/chunk/", out int chunkIdx))
        {
            if (chunkIdx < 0 || chunkIdx >= snapshot.Chunks.Count)
                return CreateNotFound();

            return new AirGapResponse(
                200,
                "OK",
                "application/octet-stream",
                snapshot.Chunks[chunkIdx],
                StaticSecurityHeaders);
        }

        if (TryParseIndexedSegment(path, "/model/appended/", out int appendedIdx))
        {
            if (appendedIdx < 0 || appendedIdx >= snapshot.AppendedPackages.Count)
                return CreateNotFound();

            P3dViewAppendedPackage pkg = snapshot.AppendedPackages[appendedIdx];
            var headers = new Dictionary<string, string>(StaticSecurityHeaders, StringComparer.OrdinalIgnoreCase);
            string? asciiHeaderTitle = TrySanitizeAsciiHeaderValue(pkg.Title);
            if (!string.IsNullOrEmpty(asciiHeaderTitle))
            {
                headers["X-P3D-Title"] = asciiHeaderTitle;
            }

            return new AirGapResponse(
                200,
                "OK",
                "application/octet-stream",
                pkg.PayloadBytes,
                headers);
        }

        return CreateNotFound();
    }

    private DesktopModelSnapshot GetActiveSnapshot()
    {
        DesktopModelSnapshot? over = _overrideSnapshot;
        if (over is not null)
            return over;

        return _sessionHost?.GetSnapshot() ?? DesktopModelSnapshot.Empty;
    }

    private AirGapResponse BuildIndexHtmlResponse()
    {
        string? template = ReadEmbeddedResourceText("Viewer.template.html");
        if (template is null)
            return CreateNotFound();

        DesktopModelSnapshot snapshot = GetActiveSnapshot();
        string safeTitle = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(snapshot.ModelTitle) ? "Plant 3D Model" : snapshot.ModelTitle);
        string safeExportId = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(snapshot.ExportId) ? string.Empty : snapshot.ExportId);

        string[] appendedTitles = new string[snapshot.AppendedPackages.Count];
        for (int i = 0; i < snapshot.AppendedPackages.Count; i++)
        {
            appendedTitles[i] = snapshot.AppendedPackages[i].Title ?? $"Appended {i + 1}";
        }

        double[]? finiteOrigin = IsFiniteOrigin(snapshot.WorldOriginCad)
            ? [snapshot.WorldOriginCad![0], snapshot.WorldOriginCad[1], snapshot.WorldOriginCad[2]]
            : null;
        string sourceUnit = string.IsNullOrWhiteSpace(snapshot.Unit) ? "mm" : snapshot.Unit;

        var bootPayload = new
        {
            mode = "desktop",
            totalChunks = snapshot.Chunks.Count,
            appendedCount = snapshot.AppendedPackages.Count,
            appendedTitles,
            exportId = snapshot.ExportId ?? string.Empty,
            modelTitle = string.IsNullOrWhiteSpace(snapshot.ModelTitle) ? "Plant 3D Model" : snapshot.ModelTitle,
            isEncrypted = snapshot.IsEncrypted,
            fileName = snapshot.SourceFileName ?? string.Empty,
            worldOriginCad = finiteOrigin,
            sourceUnit
        };

        // System.Text.Json default encoder escapes <, >, &, ' so payload cannot break out of <script>
        string bootJson = JsonSerializer.Serialize(bootPayload, BootJsonOptions);
        string bootScript = $"<script id=\"p3d-boot-manifest\">\nwindow.__P3D_BOOT__ = {bootJson};\n</script>";

        string html = template
            .Replace("<html lang=\"en\" data-theme=\"classic\">", "<html lang=\"en\" data-theme=\"classic\" class=\"desktop-host\">", StringComparison.Ordinal)
            .Replace("__EXPORT_ID__", safeExportId, StringComparison.Ordinal)
            .Replace("__PAGE_TITLE__", safeTitle, StringComparison.Ordinal)
            .Replace("<!--__BOOT_DATA_SCRIPTS__-->", bootScript, StringComparison.Ordinal);

        // Link CSS, Three.js, and viewer JS modules from https://p3d.local/ (embedded resources)
        if (InlineStylePlaceholderRegex().IsMatch(html))
        {
            html = InlineStylePlaceholderRegex().Replace(
                html,
                "<link rel=\"stylesheet\" href=\"https://p3d.local/styles.css\" />",
                1);
        }
        else
        {
            string css = ReadEmbeddedResourceText("Viewer.styles.css") ?? string.Empty;
            html = html.Replace("/*__VIEWER_CSS__*/", css, StringComparison.Ordinal);
        }

        if (InlineThreePlaceholderRegex().IsMatch(html))
        {
            html = InlineThreePlaceholderRegex().Replace(
                html,
                "<script src=\"https://p3d.local/vendor/three.bundle.js\"></script>",
                1);
        }
        else
        {
            string threeJs = ReadEmbeddedResourceText("Viewer.vendor.three.bundle.js") ?? string.Empty;
            html = html.Replace("/*__THREE_BUNDLE_JS__*/", threeJs, StringComparison.Ordinal);
        }

        if (InlineAppJsPlaceholderRegex().IsMatch(html))
        {
            var scriptTags = new StringBuilder(512);
            foreach (string jsFile in OrderedViewerScripts)
            {
                scriptTags.Append("  <script src=\"https://p3d.local/js/");
                scriptTags.Append(jsFile);
                scriptTags.AppendLine("\"></script>");
            }

            html = InlineAppJsPlaceholderRegex().Replace(html, scriptTags.ToString().TrimEnd(), 1);
        }
        else
        {
            var appJs = new StringBuilder(128 * 1024);
            foreach (string jsFile in OrderedViewerScripts)
            {
                appJs.AppendLine(ReadEmbeddedResourceText($"Viewer.js.{jsFile}") ?? string.Empty);
            }
            html = html.Replace("/*__VIEWER_APP_JS__*/", appJs.ToString(), StringComparison.Ordinal);
        }

        return new AirGapResponse(
            200,
            "OK",
            "text/html; charset=utf-8",
            Encoding.UTF8.GetBytes(html),
            StaticSecurityHeaders);
    }

    private byte[]? ReadEmbeddedResourceBytes(string logicalName)
    {
        using Stream? stream = _coreAssembly.GetManifestResourceStream(logicalName);
        if (stream is null)
            return null;

        using var ms = new MemoryStream((int)Math.Min(int.MaxValue, stream.Length));
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private string? ReadEmbeddedResourceText(string logicalName)
    {
        using Stream? stream = _coreAssembly.GetManifestResourceStream(logicalName);
        if (stream is null)
            return null;

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static bool IsFiniteOrigin(double[]? origin) =>
        origin is { Length: 3 } &&
        double.IsFinite(origin[0]) &&
        double.IsFinite(origin[1]) &&
        double.IsFinite(origin[2]);

    private static string? TrySanitizeAsciiHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string trimmed = value.Trim();
        foreach (char c in trimmed)
        {
            if (c < 0x20 || c > 0x7E)
                return null; // Non-ASCII or control char: let viewer read UTF-8 boot.appendedTitles[i]
        }

        return trimmed;
    }

    private static bool ContainsUnsafeRawTraversal(string raw)
    {
        return raw.Contains("..", StringComparison.Ordinal) ||
               raw.Contains('\\') ||
               raw.Contains('\0') ||
               raw.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
               raw.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
               raw.Contains("%00", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseIndexedSegment(string path, string prefix, out int index)
    {
        index = -1;
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string tail = path[prefix.Length..];
        if (tail.Length == 0 || tail.Length > 9)
            return false;

        foreach (char c in tail)
        {
            if (c < '0' || c > '9')
                return false;
        }

        return int.TryParse(tail, out index) && index >= 0;
    }

    private static AirGapResponse CreateForbidden() =>
        new(403, "Forbidden", "text/plain; charset=utf-8", ForbiddenBody, StaticSecurityHeaders);

    private static AirGapResponse CreateNotFound() =>
        new(404, "Not Found", "text/plain; charset=utf-8", NotFoundBody, StaticSecurityHeaders);

    [GeneratedRegex(@"<style>\s*/\*__VIEWER_CSS__\*/\s*</style>", RegexOptions.Singleline)]
    private static partial Regex InlineStylePlaceholderRegex();

    [GeneratedRegex(@"<script>\s*/\*__THREE_BUNDLE_JS__\*/\s*</script>", RegexOptions.Singleline)]
    private static partial Regex InlineThreePlaceholderRegex();

    [GeneratedRegex(@"<script>\s*/\*__VIEWER_APP_JS__\*/\s*</script>", RegexOptions.Singleline)]
    private static partial Regex InlineAppJsPlaceholderRegex();
}
