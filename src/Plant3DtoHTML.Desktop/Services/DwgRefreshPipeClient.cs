using System.Globalization;
using System.IO;
using System.IO.Pipes;
using Plant3DtoHTML.Core.Links;

namespace Plant3DtoHTML.Desktop.Services;

/// <summary>
/// Local-only Windows Named Pipe IPC client communicating with running AutoCAD Plant 3D
/// session(s) under the current Windows user account (zero TCP/network sockets, strict air-gap preserved).
/// Discovers all per-process AutoCAD pipes and routes refresh requests to the best live instance.
/// </summary>
public sealed class DwgRefreshPipeClient
{
    public const int DefaultConnectTimeoutMs = 800;
    public static readonly TimeSpan DefaultPingTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultRefreshTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DiscoveryPingTimeout = TimeSpan.FromMilliseconds(3500);

    private const string UnavailablePrefix = "[IPC_UNAVAILABLE] ";
    private const int ExactDwgMatchScore = 100;

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly TimeSpan _refreshTimeout;

    private readonly record struct PipeCallOutcome(DwgRefreshIpcResponse Response, bool IsAccessDenied);
    private readonly record struct ProbeOutcome(string PipeName, DwgRefreshIpcResponse Response, bool IsAccessDenied, int Score, int ProcessId);

    public DwgRefreshPipeClient(
        string? pipeName = null,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        TimeSpan? refreshTimeout = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DwgLinkProtocol.GetCurrentUserPipeName() : pipeName;
        _connectTimeoutMs = Math.Max(50, connectTimeoutMs);
        _refreshTimeout = refreshTimeout is { TotalMilliseconds: > 0 } ? refreshTimeout.Value : DefaultRefreshTimeout;
    }

    public string PipeName => _pipeName;

    public static bool IsServerUnavailable(DwgRefreshIpcResponse? response) =>
        response is not null &&
        !response.Ok &&
        !string.IsNullOrEmpty(response.Message) &&
        response.Message.StartsWith(UnavailablePrefix, StringComparison.Ordinal);

    public static string GetDisplayMessage(DwgRefreshIpcResponse? response)
    {
        if (response is null || string.IsNullOrWhiteSpace(response.Message))
            return "No response received from AutoCAD Plant 3D.";

        return response.Message.StartsWith(UnavailablePrefix, StringComparison.Ordinal)
            ? response.Message[UnavailablePrefix.Length..]
            : response.Message;
    }

    public Task<DwgRefreshIpcResponse> PingAsync(CancellationToken cancellationToken = default)
    {
        var req = new DwgRefreshIpcRequest { Action = DwgLinkProtocol.ActionPing };
        return SendCoreAsync(req, DefaultPingTimeout, cancellationToken);
    }

    public Task<DwgRefreshIpcResponse> SendRefreshAsync(
        DwgRefreshIpcRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Action))
            request.Action = DwgLinkProtocol.ActionRefresh;

        return SendCoreAsync(request, _refreshTimeout, cancellationToken);
    }

    private async Task<DwgRefreshIpcResponse> SendCoreAsync(
        DwgRefreshIpcRequest request,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken)
    {
        List<string> candidates = DwgLinkProtocol.EnumeratePipeNames(_pipeName);

        if (candidates.Count == 0)
        {
            return (await SendToPipeAsync(_pipeName, request, operationTimeout, cancellationToken).ConfigureAwait(false)).Response;
        }

        if (candidates.Count == 1)
        {
            return (await SendToPipeAsync(candidates[0], request, operationTimeout, cancellationToken).ConfigureAwait(false)).Response;
        }

        bool isPing = string.Equals(request.Action, DwgLinkProtocol.ActionPing, StringComparison.OrdinalIgnoreCase);
        List<ProbeOutcome> ranked = await ProbeAndRankCandidatesAsync(
            candidates,
            isPing ? null : request.SourceDwgPath,
            cancellationToken).ConfigureAwait(false);

        DwgRefreshIpcResponse? firstAccessDenied = null;

        if (isPing)
        {
            foreach (ProbeOutcome outcome in ranked)
            {
                if (outcome.IsAccessDenied)
                {
                    firstAccessDenied ??= outcome.Response;
                    continue;
                }
                if (!IsServerUnavailable(outcome.Response))
                    return outcome.Response;
            }

            return firstAccessDenied ?? CreateUnavailableResponse();
        }

        foreach (ProbeOutcome outcome in ranked)
        {
            if (outcome.IsAccessDenied)
            {
                firstAccessDenied ??= outcome.Response;
                continue;
            }
            if (IsServerUnavailable(outcome.Response))
                continue;

            PipeCallOutcome call = await SendToPipeAsync(
                outcome.PipeName,
                request,
                operationTimeout,
                cancellationToken).ConfigureAwait(false);

            if (call.IsAccessDenied)
            {
                firstAccessDenied ??= call.Response;
                continue;
            }

            if (!IsServerUnavailable(call.Response))
                return call.Response;
        }

        return firstAccessDenied ?? CreateUnavailableResponse();
    }

    private async Task<List<ProbeOutcome>> ProbeAndRankCandidatesAsync(
        List<string> candidates,
        string? sourceDwgPath,
        CancellationToken cancellationToken)
    {
        string? normalizedSource = NormalizePathOrNull(sourceDwgPath);
        string? sourceDir = string.IsNullOrEmpty(normalizedSource) ? null : NormalizePathOrNull(Path.GetDirectoryName(normalizedSource));
        var pingReq = new DwgRefreshIpcRequest { Action = DwgLinkProtocol.ActionPing };

        var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<ProbeOutcome>>(candidates.Count);
        foreach (string candidate in candidates)
        {
            pending.Add(ProbeSingleAsync(candidate, pingReq, normalizedSource, sourceDir, probeCts.Token, cancellationToken));
        }

        var results = new List<ProbeOutcome>(candidates.Count);

        try
        {
            while (pending.Count > 0)
            {
                Task<ProbeOutcome> finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                ProbeOutcome outcome = await finished.ConfigureAwait(false);
                results.Add(outcome);

                if (normalizedSource is not null && outcome.Score >= ExactDwgMatchScore)
                {
                    probeCts.Cancel();
                    break;
                }
            }
        }
        finally
        {
            if (pending.Count == 0)
            {
                probeCts.Dispose();
            }
            else
            {
                // Keep CTS alive until cancelled background probes unwind, then dispose cleanly.
                _ = Task.WhenAll(pending).ContinueWith(_ => probeCts.Dispose(), TaskScheduler.Default);
            }
        }

        results.Sort(CompareProbeOutcomes);
        return results;
    }

    private async Task<ProbeOutcome> ProbeSingleAsync(
        string pipeName,
        DwgRefreshIpcRequest pingReq,
        string? normalizedSource,
        string? sourceDir,
        CancellationToken probeCt,
        CancellationToken outerCt)
    {
        int pid = ExtractTrailingPid(pipeName);
        try
        {
            PipeCallOutcome call = await SendToPipeAsync(pipeName, pingReq, DiscoveryPingTimeout, probeCt).ConfigureAwait(false);
            int score = ScoreProbeResponse(call, normalizedSource, sourceDir);
            return new ProbeOutcome(pipeName, call.Response, call.IsAccessDenied, score, pid);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return new ProbeOutcome(pipeName, CreateUnavailableResponse(), IsAccessDenied: false, Score: 0, pid);
        }
    }

    private async Task<PipeCallOutcome> SendToPipeAsync(
        string pipeName,
        DwgRefreshIpcRequest request,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            await pipe.ConnectAsync(_connectTimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new PipeCallOutcome(CreateUnavailableResponse(), IsAccessDenied: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PipeCallOutcome(
                new DwgRefreshIpcResponse
                {
                    Ok = false,
                    Message =
                        $"Access denied connecting to AutoCAD Plant 3D IPC pipe ({ex.Message}). " +
                        "If AutoCAD Plant 3D is running as Administrator while Plant3DViewer is not (or vice versa), " +
                        "run both at the same privilege level or use P3D2HTMLREFRESH inside AutoCAD Plant 3D."
                },
                IsAccessDenied: true);
        }
        catch (IOException ex)
        {
            return new PipeCallOutcome(
                new DwgRefreshIpcResponse
                {
                    Ok = false,
                    Message = UnavailablePrefix + $"Could not connect to AutoCAD Plant 3D: {ex.Message}"
                },
                IsAccessDenied: false);
        }

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        opCts.CancelAfter(operationTimeout);

        try
        {
            await DwgLinkProtocol.WriteMessageAsync(pipe, request, opCts.Token).ConfigureAwait(false);
            DwgRefreshIpcResponse? response = await DwgLinkProtocol
                .ReadMessageAsync<DwgRefreshIpcResponse>(pipe, opCts.Token)
                .ConfigureAwait(false);

            return new PipeCallOutcome(
                response ?? new DwgRefreshIpcResponse
                {
                    Ok = false,
                    Message = "AutoCAD Plant 3D closed the IPC connection without sending a response."
                },
                IsAccessDenied: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PipeCallOutcome(
                new DwgRefreshIpcResponse
                {
                    Ok = false,
                    Message = $"Timed out waiting for AutoCAD Plant 3D after {(int)operationTimeout.TotalSeconds}s."
                },
                IsAccessDenied: false);
        }
        catch (Exception ex) when (ex is IOException || ex is EndOfStreamException || ex is InvalidDataException)
        {
            return new PipeCallOutcome(
                new DwgRefreshIpcResponse
                {
                    Ok = false,
                    Message = $"IPC communication error with AutoCAD Plant 3D: {ex.Message}"
                },
                IsAccessDenied: false);
        }
    }

    private static DwgRefreshIpcResponse CreateUnavailableResponse() => new()
    {
        Ok = false,
        Message = UnavailablePrefix + "AutoCAD Plant 3D is not running or Plant3DtoHTML is not loaded."
    };

    private static int ScoreProbeResponse(PipeCallOutcome call, string? normalizedSource, string? sourceDir)
    {
        if (call.IsAccessDenied || IsServerUnavailable(call.Response))
            return 0;

        DwgRefreshIpcResponse resp = call.Response;
        if (!resp.Ok)
            return 1;

        if (resp.OpenDwgPaths is null)
            return 10; // Alive, but currently busy with an active command or modal dialog

        if (!string.IsNullOrEmpty(normalizedSource))
        {
            bool dirProximity = false;
            foreach (string openPath in resp.OpenDwgPaths)
            {
                string? normOpen = NormalizePathOrNull(openPath);
                if (string.IsNullOrEmpty(normOpen))
                    continue;

                if (string.Equals(normOpen, normalizedSource, StringComparison.OrdinalIgnoreCase))
                    return ExactDwgMatchScore;

                if (!dirProximity && !string.IsNullOrEmpty(sourceDir))
                {
                    string? openDir = NormalizePathOrNull(Path.GetDirectoryName(normOpen));
                    if (!string.IsNullOrEmpty(openDir) && IsSameOrNestedDirectory(openDir, sourceDir))
                        dirProximity = true;
                }
            }

            if (dirProximity)
                return 60;
        }

        return 30;
    }

    private static bool IsSameOrNestedDirectory(string dirA, string dirB)
    {
        if (string.Equals(dirA, dirB, StringComparison.OrdinalIgnoreCase))
            return true;

        string sep = Path.DirectorySeparatorChar.ToString();
        return dirA.StartsWith(dirB + sep, StringComparison.OrdinalIgnoreCase) ||
               dirB.StartsWith(dirA + sep, StringComparison.OrdinalIgnoreCase);
    }

    private static int CompareProbeOutcomes(ProbeOutcome a, ProbeOutcome b)
    {
        int cmp = b.Score.CompareTo(a.Score);
        if (cmp != 0) return cmp;

        cmp = StringComparer.OrdinalIgnoreCase.Compare(b.Response.AcadVersion, a.Response.AcadVersion);
        if (cmp != 0) return cmp;

        cmp = b.ProcessId.CompareTo(a.ProcessId);
        if (cmp != 0) return cmp;

        return StringComparer.OrdinalIgnoreCase.Compare(a.PipeName, b.PipeName);
    }

    private static int ExtractTrailingPid(string pipeName)
    {
        int dot = pipeName.LastIndexOf('.');
        if (dot <= 0 || dot >= pipeName.Length - 1)
            return 0;
        return int.TryParse(
            pipeName.AsSpan(dot + 1),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int pid) && pid > 0
            ? pid
            : 0;
    }

    private static string? NormalizePathOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
