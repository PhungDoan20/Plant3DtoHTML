using System.IO;
using System.IO.Pipes;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.Windows;
using Plant3DtoHTML.Core.Links;
using AcCoreApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Plant3DtoHTML.Plugin.Links;

/// <summary>
/// Local-only per-process Named Pipe IPC server (PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous)
/// that allows Plant3DViewer.exe to discover and talk to every running AutoCAD Plant 3D session
/// (e.g. 2026 &amp; 2027, multiple windows, or overlapping restarts) and marshal read-only DWG refreshes
/// safely onto AutoCAD's main STA thread and Application Context.
/// </summary>
public sealed class DwgRefreshPipeServer : IDisposable
{
    private const int MaxServerInstances = 8;
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromMinutes(10);

    private readonly object _startLock = new();
    private readonly string _pipeName;
    private Dispatcher? _acadDispatcher;
    private int _modalDepth;
    private bool _modalEventsHooked;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private int _disposed;

    public DwgRefreshPipeServer()
        : this(DwgLinkProtocol.GetCurrentUserPipeName(Environment.ProcessId))
    {
    }

    public DwgRefreshPipeServer(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        CaptureMainThreadDispatcher();
    }

    public string PipeName => _pipeName;

    public bool IsRunning => Volatile.Read(ref _disposed) == 0 && _listenTask is { IsCompleted: false };

    /// <summary>
    /// Captures AutoCAD's main STA thread WPF Dispatcher so background pipe threads always marshal
    /// onto AutoCAD's real main thread before invoking DocumentCollection.ExecuteInApplicationContext
    /// (which executes synchronously on the calling thread if invoked from a background MTA thread).
    /// </summary>
    public void CaptureMainThreadDispatcher()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            return;

        Dispatcher? dispatcher = null;
        try { dispatcher = ComponentManager.Ribbon?.Dispatcher; } catch { /* headless or early startup */ }
        dispatcher ??= Dispatcher.FromThread(Thread.CurrentThread) ?? Dispatcher.CurrentDispatcher;
        Volatile.Write(ref _acadDispatcher, dispatcher);
    }

    public void Start()
    {
        lock (_startLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _listenTask is { IsCompleted: false })
                return;

            CaptureMainThreadDispatcher();
            HookModalEventsLocked();

            try
            {
                NamedPipeServerStream initialPipe = CreatePipeStream();

                try { _cts?.Dispose(); } catch { /* ignore */ }
                _cts = new CancellationTokenSource();
                CancellationToken ct = _cts.Token;
                _listenTask = Task.Run(() => ListenLoopAsync(initialPipe, ct), ct);
            }
            catch
            {
                // Never disrupt AutoCAD startup
            }
        }
    }

    private void HookModalEventsLocked()
    {
        if (_modalEventsHooked)
            return;

        try
        {
            AcCoreApp.EnterModal += OnAcadEnterModal;
            AcCoreApp.LeaveModal += OnAcadLeaveModal;
            _modalEventsHooked = true;
        }
        catch
        {
            // Ignore in headless/non-GUI hosts if modal events are unavailable
        }
    }

    private void UnhookModalEventsLocked()
    {
        if (!_modalEventsHooked)
            return;

        _modalEventsHooked = false;
        try
        {
            AcCoreApp.EnterModal -= OnAcadEnterModal;
            AcCoreApp.LeaveModal -= OnAcadLeaveModal;
        }
        catch
        {
            // Ignore shutdown detach failures
        }
    }

    private void OnAcadEnterModal(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _modalDepth);
    }

    private void OnAcadLeaveModal(object? sender, EventArgs e)
    {
        if (Interlocked.Decrement(ref _modalDepth) < 0)
            Interlocked.Exchange(ref _modalDepth, 0);
    }

    private NamedPipeServerStream CreatePipeStream()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
    }

    private async Task ListenLoopAsync(NamedPipeServerStream? firstPipe, CancellationToken ct)
    {
        NamedPipeServerStream? pendingPipe = firstPipe;

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = pendingPipe;
            pendingPipe = null;

            try
            {
                pipe ??= CreatePipeStream();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // Handle connected client concurrently so ping stays responsive during a long refresh
                NamedPipeServerStream connectedPipe = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch
            {
                pipe?.Dispose();
                if (ct.IsCancellationRequested)
                    break;
                try { await Task.Delay(250, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken serverCt)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(TimeSpan.FromSeconds(15));

                DwgRefreshIpcRequest? req = await DwgLinkProtocol
                    .ReadMessageAsync<DwgRefreshIpcRequest>(pipe, readCts.Token)
                    .ConfigureAwait(false);

                if (req == null)
                    return;

                DwgRefreshIpcResponse response = await DispatchRequestAsync(req, serverCt).ConfigureAwait(false);

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                writeCts.CancelAfter(TimeSpan.FromSeconds(15));
                await DwgLinkProtocol.WriteMessageAsync(pipe, response, writeCts.Token).ConfigureAwait(false);

                try { pipe.WaitForPipeDrain(); } catch { /* ignore */ }
            }
            catch
            {
                // Client disconnected or server shutting down
            }
        }
    }

    private async Task<DwgRefreshIpcResponse> DispatchRequestAsync(
        DwgRefreshIpcRequest req,
        CancellationToken serverCt)
    {
        string action = req.Action ?? string.Empty;

        if (string.Equals(action, DwgLinkProtocol.ActionPing, StringComparison.OrdinalIgnoreCase))
        {
            if (Volatile.Read(ref _modalDepth) > 0)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = true,
                    Message = "AutoCAD Plant 3D is currently busy with an active dialog.",
                    AcadVersion = DwgRefreshService.GetAcadVersionString()
                };
            }

            try
            {
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                pingCts.CancelAfter(PingTimeout);

                return await ExecutePingOnAcadMainThreadAsync(pingCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = true,
                    Message = "AutoCAD Plant 3D is currently busy with an active command or dialog.",
                    AcadVersion = DwgRefreshService.GetAcadVersionString()
                };
            }
            catch (System.Exception ex)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = DwgRefreshService.GetAcadVersionString(),
                    Message = ex.Message
                };
            }
        }

        if (string.Equals(action, DwgLinkProtocol.ActionRefresh, StringComparison.OrdinalIgnoreCase))
        {
            if (Volatile.Read(ref _modalDepth) > 0)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = DwgRefreshService.GetAcadVersionString(),
                    Message = "AutoCAD Plant 3D currently has a modal dialog open. Close the dialog in AutoCAD and click Refresh again."
                };
            }

            if (DwgRefreshService.IsRefreshInProgress)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = DwgRefreshService.GetAcadVersionString(),
                    Message = "Another DWG refresh is already in progress in AutoCAD Plant 3D. Please wait and try again."
                };
            }

            try
            {
                using var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                refreshCts.CancelAfter(RefreshTimeout);

                return await DwgRefreshService.RefreshFromIpcAsync(
                    req,
                    (extractFunc, ct) => ExecuteRefreshExtractionOnAcadMainThreadAsync(req, extractFunc, ct),
                    refreshCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = DwgRefreshService.GetAcadVersionString(),
                    Message = "Timed out waiting for AutoCAD Plant 3D to finish its current command or refresh."
                };
            }
            catch (System.Exception ex)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = DwgRefreshService.GetAcadVersionString(),
                    Message = ex.Message
                };
            }
        }

        return new DwgRefreshIpcResponse
        {
            Ok = false,
            AcadVersion = DwgRefreshService.GetAcadVersionString(),
            Message = $"Unsupported IPC action: '{action}'."
        };
    }

    private bool TryGetGuiBusyMessageOnMainThread(bool forRefresh, out string busyMessage)
    {
        busyMessage = string.Empty;
        if (DwgRefreshService.IsHeadlessConsoleHost())
            return false;

        try
        {
            if (AcCoreApp.IsQuiescent)
            {
                // Self-heal if AutoCAD ever emitted an unmatched EnterModal earlier in the session
                Volatile.Write(ref _modalDepth, 0);
            }

            if (Volatile.Read(ref _modalDepth) > 0)
            {
                busyMessage = forRefresh
                    ? "AutoCAD Plant 3D currently has a modal dialog open. Close the dialog in AutoCAD and click Refresh again."
                    : "AutoCAD Plant 3D is currently busy with an active dialog.";
                return true;
            }

            // AcCoreApp.IsQuiescent can stay false while AutoCAD is minimized or hosting an idle Plant 3D DWG,
            // so check the active document's CommandInProgress and CMDACTIVE sysvar for real command activity.
            string activeCmd = AcCoreApp.DocumentManager?.MdiActiveDocument?.CommandInProgress?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(activeCmd))
            {
                busyMessage = forRefresh
                    ? $"AutoCAD Plant 3D is currently running command '{activeCmd}'. Finish or cancel (Esc) the command in AutoCAD and click Refresh again."
                    : $"AutoCAD Plant 3D is currently busy with command '{activeCmd}'.";
                return true;
            }

            int cmdActive = 0;
            try
            {
                object? raw = AcCoreApp.GetSystemVariable("CMDACTIVE");
                if (raw != null)
                    cmdActive = Convert.ToInt32(raw);
            }
            catch
            {
                // Expected on 0-document Start Tab when no active document exists
            }

            if (cmdActive != 0)
            {
                busyMessage = forRefresh
                    ? "AutoCAD Plant 3D is currently busy with an active command or dialog. Finish or cancel (Esc) it in AutoCAD and click Refresh again."
                    : "AutoCAD Plant 3D is currently busy with an active command or dialog.";
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private void DispatchToMainStaThread(Action action)
    {
        Dispatcher? dispatcher = Volatile.Read(ref _acadDispatcher);
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _ = dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
            }
        }
        else
        {
            action();
        }
    }

    private async Task<DwgRefreshIpcResponse> ExecutePingOnAcadMainThreadAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<DwgRefreshIpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        DispatchToMainStaThread(() =>
        {
            if (tcs.Task.IsCompleted || ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                if (TryGetGuiBusyMessageOnMainThread(forRefresh: false, out string busyMsg))
                {
                    tcs.TrySetResult(new DwgRefreshIpcResponse
                    {
                        Ok = true,
                        Message = busyMsg,
                        AcadVersion = DwgRefreshService.GetAcadVersionString()
                    });
                    return;
                }

                DocumentCollection docMgr = AcCoreApp.DocumentManager
                    ?? throw new InvalidOperationException("AutoCAD DocumentManager is not initialized yet.");

                void CompletePing()
                {
                    if (tcs.Task.IsCompleted || ct.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(ct);
                        return;
                    }

                    try
                    {
                        tcs.TrySetResult(new DwgRefreshIpcResponse
                        {
                            Ok = true,
                            Message = "AutoCAD Plant 3D DWG Live Link is ready.",
                            AcadVersion = DwgRefreshService.GetAcadVersionString(),
                            OpenDwgPaths = DwgRefreshService.GetOpenDwgPaths()
                        });
                    }
                    catch (System.Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }

                // When 0 documents are open (Start Tab), ExecuteInApplicationContext stalls because there is no active
                // document fiber; we are already on AutoCAD's main STA thread in Application Context.
                if (docMgr.Count == 0)
                {
                    CompletePing();
                    return;
                }

                docMgr.ExecuteInApplicationContext(_ => CompletePing(), null);
            }
            catch (System.Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<DwgRefreshService.IpcExtractionStepResult> ExecuteRefreshExtractionOnAcadMainThreadAsync(
        DwgRefreshIpcRequest request,
        Func<bool, DwgRefreshService.IpcExtractionStepResult> extractFunc,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<DwgRefreshService.IpcExtractionStepResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        DispatchToMainStaThread(() =>
        {
            if (tcs.Task.IsCompleted || ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                if (TryGetGuiBusyMessageOnMainThread(forRefresh: true, out string busyMsg))
                {
                    tcs.TrySetResult(new DwgRefreshService.IpcExtractionStepResult
                    {
                        Ok = false,
                        AcadVersion = DwgRefreshService.GetAcadVersionString(),
                        ErrorMessage = busyMsg
                    });
                    return;
                }

                DocumentCollection docMgr = AcCoreApp.DocumentManager
                    ?? throw new InvalidOperationException("AutoCAD DocumentManager is not initialized yet.");

                // In GUI AutoCAD with >= 1 open drawing, opening a closed DWG via DocumentCollectionExtension.Open
                // inside a WPF Dispatcher callback throws COM 0x802000C8 (Invalid execution context) unless invoked
                // inside AutoCAD's ExecuteInCommandContextAsync frame. When 0 docs are open (Start Tab),
                // ExecuteInApplicationContext stalls (no active document fiber), so execute directly on the main STA
                // thread where IsApplicationContext is already true. Otherwise (open DWG or headless accoreconsole),
                // use ExecuteInApplicationContext.
                if (DwgRefreshService.NeedsCommandContextForIpcRefresh(request))
                {
                    RunInCommandContextOnMainThread(docMgr, () => extractFunc(true), tcs, ct);
                    return;
                }

                void CompleteExtraction()
                {
                    if (tcs.Task.IsCompleted || ct.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(ct);
                        return;
                    }

                    try
                    {
                        tcs.TrySetResult(extractFunc(false));
                    }
                    catch (System.Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }

                if (docMgr.Count == 0)
                {
                    CompleteExtraction();
                    return;
                }

                docMgr.ExecuteInApplicationContext(_ => CompleteExtraction(), null);
            }
            catch (System.Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private static async void RunInCommandContextOnMainThread<T>(
        DocumentCollection docMgr,
        Func<T> func,
        TaskCompletionSource<T> tcs,
        CancellationToken ct)
    {
        try
        {
            await docMgr.ExecuteInCommandContextAsync(
                _ =>
                {
                    if (tcs.Task.IsCompleted || ct.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(ct);
                        return Task.CompletedTask;
                    }

                    try
                    {
                        tcs.TrySetResult(func());
                    }
                    catch (System.Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }

                    return Task.CompletedTask;
                },
                null);

            if (!tcs.Task.IsCompleted)
            {
                tcs.TrySetException(new InvalidOperationException(
                    "AutoCAD cancelled the command context before DWG refresh could start."));
            }
        }
        catch (System.Exception ex)
        {
            tcs.TrySetException(ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_startLock)
        {
            UnhookModalEventsLocked();
            try { _cts?.Cancel(); } catch { /* ignore */ }
            try { _cts?.Dispose(); } catch { /* ignore */ }
            _cts = null;
        }
    }
}
