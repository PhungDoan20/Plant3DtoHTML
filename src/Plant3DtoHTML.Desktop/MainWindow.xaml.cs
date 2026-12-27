using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Desktop.Services;

namespace Plant3DtoHTML.Desktop;

public partial class MainWindow : Window
{
    private const string OpenFileFilter =
        "Plant 3D Models (*.p3dview;*.html;*.htm;*.p3dweb)|*.p3dview;*.html;*.htm;*.p3dweb|" +
        "Offline Secure Desktop Model (*.p3dview)|*.p3dview|" +
        "Legacy HTML 3D Viewer (*.html;*.htm)|*.html;*.htm|" +
        "Area Package (*.p3dweb;*.p3dw)|*.p3dweb;*.p3dw|" +
        "All Files (*.*)|*.*";

    private const string AppendFileFilter =
        "Plant 3D Area Package (*.p3dweb;*.p3dw)|*.p3dweb;*.p3dw|All Files (*.*)|*.*";

    private const string AppendDwgFileFilter =
        "AutoCAD Drawings (*.dwg)|*.dwg";

    private const string SaveAsFileFilter =
        "Offline Secure Desktop Model (*.p3dview)|*.p3dview";

    private readonly DesktopSessionHost _sessionHost = new();
    private readonly AirGapResourceProvider _resourceProvider;
    private readonly DwgRefreshPipeClient _pipeClient = new();
    private readonly string? _initialFilePath;

    private DwgChangeMonitor? _changeMonitor;
    private CancellationTokenSource? _refreshCts;
    private bool _webViewReady;
    private bool _reviewDirty;
    private bool _isRefreshing;
    private bool _isRefreshFlowActive;
    private bool _isClosed;
    private bool _forceNextSyncNewModel;
    private int _loadGeneration;

    private bool HasAnyUnsavedChanges => _reviewDirty || _sessionHost.HasUnsavedStructuralChanges;

    private TaskCompletionSource<bool>? _pendingSaveTcs;
    private TaskCompletionSource<bool>? _pendingSyncTcs;

    private (bool IsNewModel, string Summary)? _pendingDiskUpdate;
    private string? _dismissedDiskBannerKey;
    private DwgChangeCheckResult? _lastDwgCheck;
    private string? _dismissedDwgBannerKey;
    private string? _activeProgressBannerText;
    private (string Message, bool IsWarning)? _transientBanner;

    private sealed record DwgSourceRowViewModel(
        string RoleLabel,
        Brush RoleBg,
        Brush RoleBorder,
        Brush RoleFg,
        string Name,
        string Path,
        string StatusText,
        Brush StatusFg,
        FontWeight StatusWeight,
        string? LayerKey = null,
        bool CanRemove = false);

    private static readonly SolidColorBrush RoleMasterBg = FreezeBrush(0xE8, 0xF2, 0xFC);
    private static readonly SolidColorBrush RoleMasterBorder = FreezeBrush(0x5B, 0x94, 0xCC);
    private static readonly SolidColorBrush RoleMasterFg = FreezeBrush(0x16, 0x46, 0x74);
    private static readonly SolidColorBrush RoleDwgBg = FreezeBrush(0xE0, 0xF3, 0xF5);
    private static readonly SolidColorBrush RoleDwgBorder = FreezeBrush(0x2F, 0x8F, 0x9D);
    private static readonly SolidColorBrush RoleDwgFg = FreezeBrush(0x0E, 0x55, 0x62);
    private static readonly SolidColorBrush RoleXrefBg = FreezeBrush(0xF3, 0xEC, 0xFA);
    private static readonly SolidColorBrush RoleXrefBorder = FreezeBrush(0x9A, 0x7B, 0xC2);
    private static readonly SolidColorBrush RoleXrefFg = FreezeBrush(0x4E, 0x2F, 0x78);
    private static readonly SolidColorBrush RoleAppendedBg = FreezeBrush(0xEE, 0xF4, 0xEA);
    private static readonly SolidColorBrush RoleAppendedBorder = FreezeBrush(0x7B, 0xA8, 0x6F);
    private static readonly SolidColorBrush RoleAppendedFg = FreezeBrush(0x2B, 0x57, 0x22);
    private static readonly SolidColorBrush StatusOkBrush = FreezeBrush(0x19, 0x5A, 0x2A);
    private static readonly SolidColorBrush StatusModifiedBrush = FreezeBrush(0x9A, 0x55, 0x00);
    private static readonly SolidColorBrush StatusMissingBrush = FreezeBrush(0x6E, 0x6E, 0x6E);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public MainWindow(string? initialFilePath = null)
    {
        InitializeComponent();
        _initialFilePath = initialFilePath;
        _resourceProvider = new AirGapResourceProvider(_sessionHost);
        Loaded += OnMainWindowLoaded;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!ConfirmDiscardUnsavedChanges("close Plant 3D Offline Viewer"))
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        CancellationTokenSource? cts = _refreshCts;
        _refreshCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            try { cts.Dispose(); } catch { /* ignore */ }
        }

        StopChangeMonitor();
        _sessionHost.Dispose();
        base.OnClosed(e);
    }

    private bool ConfirmDiscardUnsavedChanges(string actionLabel)
    {
        if (!HasAnyUnsavedChanges)
            return true;

        MessageBoxResult choice = MessageBox.Show(
            this,
            $"You have unsaved changes (3D pins, viewpoints, redlines, appended DWGs, or area packages).\n\nDiscard unsaved changes and {actionLabel}?",
            "Unsaved Changes — Plant 3D Offline Viewer",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return choice == MessageBoxResult.Yes;
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await InitializeHardenedWebViewAsync();

            if (!string.IsNullOrWhiteSpace(_initialFilePath))
            {
                if (_initialFilePath.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                    await AppendOrOpenDwgFilesAsync([_initialFilePath]);
                else
                    OpenModelFile(_initialFilePath);
            }
            else if (_sessionHost.HasOpenModel && ViewerWebView.Visibility == Visibility.Visible && _loadGeneration == 0)
            {
                _loadGeneration++;
                ViewerWebView.CoreWebView2.Navigate($"{AirGapResourceProvider.EntryUrl}?load={_loadGeneration}");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Failed to initialize the offline WebView2 engine.\n\nEnsure Microsoft Edge WebView2 Runtime is installed.\n\nDetails: {ex.Message}",
                "Plant 3D Offline Viewer",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task InitializeHardenedWebViewAsync()
    {
        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Plant3DViewer",
            "WebView2Data");
        Directory.CreateDirectory(userDataFolder);

        var envOptions = new CoreWebView2EnvironmentOptions(
            additionalBrowserArguments: "--disable-background-networking --disable-sync --no-first-run");

        CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder,
            options: envOptions);

        await ViewerWebView.EnsureCoreWebView2Async(environment);

        CoreWebView2 core = ViewerWebView.CoreWebView2;

        // Strict offline security lockdown
        CoreWebView2Settings settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true;

        ViewerWebView.AllowExternalDrop = false;

        // Block all popups / new windows
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
        };

        // Deny all browser hardware/privacy permissions
        core.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
        };

        // Block all navigation outside https://p3d.local/
        core.NavigationStarting += (_, args) =>
        {
            if (!AirGapResourceProvider.IsAllowedUri(args.Uri))
            {
                args.Cancel = true;
                UpdateStatus($"Blocked external navigation: {args.Uri}");
            }
        };

        // Allow only local in-memory blob downloads (BOM CSV / Review JSON); block external downloads
        core.DownloadStarting += (_, args) =>
        {
            string dlUri = args.DownloadOperation?.Uri ?? string.Empty;
            bool isLocalBlob = dlUri.StartsWith("blob:https://p3d.local/", StringComparison.OrdinalIgnoreCase);
            if (!isLocalBlob && !AirGapResourceProvider.IsAllowedUri(dlUri))
            {
                args.Cancel = true;
            }
        };

        // Intercept 100% of resource requests and serve strictly from AirGapResourceProvider
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.WebMessageReceived += OnWebMessageReceived;

        _webViewReady = true;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        string rawUri = e.Request.Uri;

        // Allow strictly local in-memory blobs created by https://p3d.local/ (e.g., GZip DecompressionStream / BOM CSV)
        if (rawUri.StartsWith("blob:https://p3d.local/", StringComparison.OrdinalIgnoreCase))
            return;

        AirGapResponse resp = _resourceProvider.ResolveRequest(rawUri);
        var stream = new MemoryStream(resp.Body, writable: false);
        var headerBuilder = new StringBuilder();
        headerBuilder.Append("Content-Type: ").Append(resp.ContentType).Append("\r\n");

        if (resp.ExtraHeaders is not null)
        {
            foreach (KeyValuePair<string, string> kv in resp.ExtraHeaders)
            {
                headerBuilder.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            }
        }

        e.Response = ViewerWebView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream,
            resp.StatusCode,
            resp.ReasonPhrase,
            headerBuilder.ToString());
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string json = e.WebMessageAsJson;
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            string msgType = root.TryGetProperty("type", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString() ?? string.Empty
                : string.Empty;

            switch (msgType)
            {
                case "save":
                    HandleBridgeSaveMessage(root);
                    break;
                case "sync":
                    HandleBridgeSyncMessage(root);
                    break;
                case "dirty-state":
                    if (root.TryGetProperty("dirty", out JsonElement dirtyEl) &&
                        (dirtyEl.ValueKind == JsonValueKind.True || dirtyEl.ValueKind == JsonValueKind.False))
                    {
                        _reviewDirty = dirtyEl.GetBoolean();
                        RefreshWindowChrome();
                    }
                    break;
                case "open-file":
                    PromptAndOpenFile();
                    break;
            }
        }
        catch (Exception ex)
        {
            UpdateStatus($"Bridge message error: {ex.Message}");
        }
    }

    private void HandleBridgeSaveMessage(JsonElement root)
    {
        string reqId = ReadStringProperty(root, "reqId");
        string? previousPath = _sessionHost.CurrentFilePath;
        bool saveOk = false;

        _changeMonitor?.Suspend();
        try
        {
            saveOk = HandleBridgeSaveMessageCore(root, reqId);
        }
        catch (Exception ex)
        {
            string msg = $"Save failed: {ex.Message}";
            UpdateStatus(msg);
            PostBridgeJson(new
            {
                type = "save-result",
                reqId,
                ok = false,
                cancelled = false,
                conflict = false,
                message = msg,
                savedName = string.Empty,
                updatedAt = 0L
            });
        }
        finally
        {
            if (saveOk)
            {
                _pendingDiskUpdate = null;
                _dismissedDiskBannerKey = null;

                if (!string.Equals(previousPath, _sessionHost.CurrentFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    StartChangeMonitor();
                }
                else
                {
                    _changeMonitor?.Resume(refreshBaseline: true);
                }

                UpdateAlertBanner();
            }
            else
            {
                _changeMonitor?.Resume(refreshBaseline: false);
            }

            TaskCompletionSource<bool>? pending = _pendingSaveTcs;
            _pendingSaveTcs = null;
            pending?.TrySetResult(saveOk);
        }
    }

    private bool HandleBridgeSaveMessageCore(JsonElement root, string reqId)
    {
        bool saveAs = root.TryGetProperty("saveAs", out JsonElement saveAsEl) && saveAsEl.ValueKind == JsonValueKind.True;
        bool forceOverwrite = root.TryGetProperty("forceOverwrite", out JsonElement forceEl) && forceEl.ValueKind == JsonValueKind.True;

        string payloadJson = "{}";
        if (root.TryGetProperty("payload", out JsonElement payloadEl))
        {
            payloadJson = payloadEl.ValueKind == JsonValueKind.String
                ? payloadEl.GetString() ?? "{}"
                : payloadEl.GetRawText();
        }

        long payloadUpdatedAt = 0;
        int pinsCount = 0;
        int viewpointsCount = 0;
        try
        {
            using JsonDocument payloadDoc = JsonDocument.Parse(payloadJson);
            JsonElement pr = payloadDoc.RootElement;
            if (pr.ValueKind == JsonValueKind.Object)
            {
                if (pr.TryGetProperty("updatedAt", out JsonElement tsEl) && tsEl.TryGetInt64(out long ts))
                    payloadUpdatedAt = ts;
                if (pr.TryGetProperty("reviewPins", out JsonElement pinsEl) && pinsEl.ValueKind == JsonValueKind.Array)
                    pinsCount = pinsEl.GetArrayLength();
                if (pr.TryGetProperty("viewpoints", out JsonElement vpsEl) && vpsEl.ValueKind == JsonValueKind.Array)
                    viewpointsCount = vpsEl.GetArrayLength();
            }
        }
        catch
        {
            // Keep defaults if payload was non-standard JSON
        }

        List<P3dViewAppendedPackage>? appendedFromJs = ParseAppendedPackagesFromBridge(root);

        bool needsSaveAsDialog = saveAs ||
                                 _sessionHost.CurrentFileKind == DesktopFileKind.AreaPackage ||
                                 string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath);
        string? targetPath = null;
        string? newPassword = null;

        if (needsSaveAsDialog)
        {
            string defaultDir = !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath)
                ? Path.GetDirectoryName(_sessionHost.CurrentFilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                : GetDefaultDirectoryForUnsavedSession();

            string baseName = !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath)
                ? Path.GetFileNameWithoutExtension(_sessionHost.CurrentFilePath)
                : SanitizeSuggestedFileName(_sessionHost.ModelTitle);

            var sfd = new SaveFileDialog
            {
                Title = "Save Offline Secure Desktop Model (.p3dview)",
                Filter = SaveAsFileFilter,
                DefaultExt = ".p3dview",
                AddExtension = true,
                InitialDirectory = Directory.Exists(defaultDir) ? defaultDir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                FileName = baseName + ".p3dview"
            };

            if (sfd.ShowDialog(this) != true)
            {
                PostBridgeJson(new
                {
                    type = "save-result",
                    reqId,
                    ok = false,
                    cancelled = true,
                    conflict = false,
                    message = "Save As cancelled.",
                    savedName = string.Empty,
                    updatedAt = 0L
                });
                return false;
            }

            targetPath = sfd.FileName;

            var pwdDlg = new PasswordDialog(Path.GetFileName(targetPath), PasswordDialogMode.SetOptionalPassword)
            {
                Owner = this
            };
            if (pwdDlg.ShowDialog() != true)
            {
                PostBridgeJson(new
                {
                    type = "save-result",
                    reqId,
                    ok = false,
                    cancelled = true,
                    conflict = false,
                    message = "Save As cancelled.",
                    savedName = string.Empty,
                    updatedAt = 0L
                });
                return false;
            }

            newPassword = pwdDlg.EnteredPassword;
        }

        var sw = Stopwatch.StartNew();
        var request = new DesktopSaveRequest
        {
            ReviewJson = payloadJson,
            ReviewUpdatedAt = payloadUpdatedAt,
            ReviewPinsCount = pinsCount,
            ReviewViewpointsCount = viewpointsCount,
            SaveAs = needsSaveAsDialog,
            TargetPath = targetPath,
            NewPassword = newPassword,
            ForceOverwrite = forceOverwrite,
            AppendedPackages = appendedFromJs
        };

        DesktopSaveResult result = _sessionHost.HandleSave(request);

        if (result.Conflict)
        {
            if (string.Equals(result.ConflictKind, "export-mismatch", StringComparison.Ordinal))
            {
                MessageBox.Show(
                    this,
                    $"{result.Message}\n\nIn-place overwrite is disabled when the target file belongs to a different export. Click Sync (F5) to load the newer model, or use Save As (Ctrl+Shift+S) to write a separate .p3dview file.",
                    "Save Blocked — Different Model Export",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                UpdateStatus("Save blocked — file on disk belongs to a different export (use Sync or Save As)");
                PostBridgeJson(new
                {
                    type = "save-result",
                    reqId,
                    ok = false,
                    cancelled = true,
                    conflict = true,
                    message = result.Message,
                    savedName = result.SavedName ?? string.Empty,
                    updatedAt = 0L
                });
                return false;
            }

            string conflictPrompt =
                $"{result.Message}\n\nRecommended: Click No and press Sync first to load the latest comments.\n\nClick Yes to force overwrite anyway, or No to cancel Save.";

            MessageBoxResult choice = MessageBox.Show(
                this,
                conflictPrompt,
                "Save Conflict Warning — Plant 3D Offline Viewer",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (choice == MessageBoxResult.Yes)
            {
                request = new DesktopSaveRequest
                {
                    ReviewJson = payloadJson,
                    ReviewUpdatedAt = payloadUpdatedAt,
                    ReviewPinsCount = pinsCount,
                    ReviewViewpointsCount = viewpointsCount,
                    SaveAs = needsSaveAsDialog,
                    TargetPath = targetPath,
                    NewPassword = newPassword,
                    ForceOverwrite = true,
                    AppendedPackages = appendedFromJs
                };
                result = _sessionHost.HandleSave(request);
            }
            else
            {
                UpdateStatus("Save cancelled — newer changes exist on disk (click Sync first)");
                PostBridgeJson(new
                {
                    type = "save-result",
                    reqId,
                    ok = false,
                    cancelled = true,
                    conflict = true,
                    message = result.Message,
                    savedName = result.SavedName ?? string.Empty,
                    updatedAt = 0L
                });
                return false;
            }
        }

        sw.Stop();
        if (result.Ok)
        {
            _reviewDirty = false;
            RefreshWindowChrome();
            UpdateStatus($"{result.Message} ({sw.ElapsedMilliseconds} ms)");
        }
        else
        {
            UpdateStatus(result.Message);
        }

        PostBridgeJson(new
        {
            type = "save-result",
            reqId,
            ok = result.Ok,
            cancelled = result.Cancelled,
            conflict = result.Conflict,
            message = result.Message,
            savedName = result.SavedName ?? string.Empty,
            updatedAt = result.UpdatedAt
        });
        return result.Ok;
    }

    private void HandleBridgeSyncMessage(JsonElement root)
    {
        string reqId = ReadStringProperty(root, "reqId");
        bool syncOk = false;
        try
        {
            syncOk = HandleBridgeSyncMessageCore(reqId);
        }
        catch (Exception ex)
        {
            string msg = $"Sync failed: {ex.Message}";
            UpdateStatus(msg);
            PostBridgeJson(new
            {
                type = "sync-result",
                reqId,
                status = "error",
                reviewData = (object?)null,
                updatedAt = 0L,
                message = msg
            });
        }
        finally
        {
            TaskCompletionSource<bool>? pending = _pendingSyncTcs;
            _pendingSyncTcs = null;
            pending?.TrySetResult(syncOk);
        }
    }

    private bool HandleBridgeSyncMessageCore(string reqId)
    {
        if (_forceNextSyncNewModel)
        {
            _forceNextSyncNewModel = false;
            _reviewDirty = false;
            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            if (!_sessionHost.HasUnsavedLayerChanges)
                _changeMonitor?.ResetDiskBaseline();
            RefreshWindowChrome();
            UpdateAlertBanner();
            PostBridgeJson(new
            {
                type = "sync-result",
                reqId,
                status = "new-model",
                reviewData = (object?)null,
                updatedAt = _sessionHost.LoadedDiskReviewUpdatedAt,
                message = "Refreshed 3D model from DWG — reloading geometry while keeping current view."
            });
            return true;
        }

        var sw = Stopwatch.StartNew();
        DesktopSyncResult result = _sessionHost.HandleSync();
        sw.Stop();

        if (string.Equals(result.Status, "new-model", StringComparison.Ordinal) && result.RequiresPassword)
        {
            string? path = _sessionHost.CurrentFilePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                PostBridgeJson(new
                {
                    type = "sync-result",
                    reqId,
                    status = "error",
                    reviewData = (object?)null,
                    updatedAt = 0L,
                    message = "No open file path available for reload."
                });
                return false;
            }

            DesktopOpenOutcome unlock = _sessionHost.OpenFile(path, PromptForUnlockPassword, maxPasswordAttempts: 5);
            if (!unlock.Ok)
            {
                string msg = unlock.Cancelled
                    ? "Sync cancelled — password required for updated encrypted model."
                    : (unlock.ErrorMessage ?? "Failed to decrypt updated model.");
                UpdateStatus(msg);
                PostBridgeJson(new
                {
                    type = "sync-result",
                    reqId,
                    status = "error",
                    reviewData = (object?)null,
                    updatedAt = 0L,
                    message = msg
                });
                return false;
            }

            _reviewDirty = false;
            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            _changeMonitor?.ResetDiskBaseline();
            TriggerAsyncDwgCheck(forceNotify: true);
            RefreshWindowChrome();
            UpdateAlertBanner();
            UpdateStatus("Unlocked updated encrypted model — reloading geometry...");
            PostBridgeJson(new
            {
                type = "sync-result",
                reqId,
                status = "new-model",
                reviewData = (object?)null,
                updatedAt = _sessionHost.LoadedDiskReviewUpdatedAt,
                message = "Newer encrypted model unlocked — reloading geometry while keeping current view."
            });
            return true;
        }

        JsonNode? reviewNode = null;
        if (string.Equals(result.Status, "updated", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(result.ReviewJson))
        {
            try
            {
                reviewNode = JsonNode.Parse(result.ReviewJson);
            }
            catch
            {
                reviewNode = null;
            }
        }

        bool ok = !string.Equals(result.Status, "error", StringComparison.Ordinal);
        if (ok)
        {
            _reviewDirty = false;
            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            _changeMonitor?.ResetDiskBaseline();
            if (string.Equals(result.Status, "new-model", StringComparison.Ordinal))
            {
                TriggerAsyncDwgCheck(forceNotify: true);
            }
            RefreshWindowChrome();
            UpdateAlertBanner();
        }

        UpdateStatus($"{result.Message} ({sw.ElapsedMilliseconds} ms)");
        PostBridgeJson(new
        {
            type = "sync-result",
            reqId,
            status = result.Status,
            reviewData = reviewNode,
            updatedAt = result.UpdatedAt,
            message = result.Message
        });
        return ok;
    }

    private void OpenModelFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        if (_sessionHost.HasOpenModel && !ConfirmDiscardUnsavedChanges("open another model"))
            return;

        var sw = Stopwatch.StartNew();
        DesktopOpenOutcome outcome = _sessionHost.OpenFile(filePath, PromptForUnlockPassword, maxPasswordAttempts: 5);
        sw.Stop();

        if (outcome.Cancelled)
        {
            UpdateStatus("Open cancelled.");
            return;
        }

        if (!outcome.Ok)
        {
            string err = outcome.ErrorMessage ?? "Failed to open model file.";
            UpdateStatus(err);
            MessageBox.Show(this, err, "Open Model Failed — Plant 3D Offline Viewer", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _reviewDirty = false;
        _forceNextSyncNewModel = false;
        _pendingDiskUpdate = null;
        _dismissedDiskBannerKey = null;
        _lastDwgCheck = null;
        _dismissedDwgBannerKey = null;
        _activeProgressBannerText = null;
        _transientBanner = null;
        PopupDwgSources.IsOpen = false;

        StartChangeMonitor();
        RefreshWindowChrome();
        UpdateAlertBanner();

        string fileName = Path.GetFileName(outcome.FilePath ?? filePath);
        string encTag = outcome.IsEncrypted ? " [AES-256]" : string.Empty;
        UpdateStatus($"Opened \"{fileName}\"{encTag} — {outcome.ChunkCount} chunk(s), {outcome.AppendedCount} appended ({sw.ElapsedMilliseconds} ms)");

        WelcomeOverlay.Visibility = Visibility.Collapsed;
        ViewerWebView.Visibility = Visibility.Visible;

        if (_webViewReady)
        {
            _loadGeneration++;
            ViewerWebView.CoreWebView2.Navigate($"{AirGapResourceProvider.EntryUrl}?load={_loadGeneration}");
        }
    }

    private string? PromptForUnlockPassword(string fileName, bool isRetry)
    {
        var dialog = new PasswordDialog(fileName, PasswordDialogMode.Unlock, isRetry)
        {
            Owner = this
        };
        return dialog.ShowDialog() == true ? dialog.EnteredPassword : null;
    }

    private void PromptAndOpenFile()
    {
        var ofd = new OpenFileDialog
        {
            Title = "Open Plant 3D Model Offline",
            Filter = OpenFileFilter,
            CheckFileExists = true
        };

        if (ofd.ShowDialog(this) == true)
        {
            OpenModelFile(ofd.FileName);
        }
    }

    private void AppendPackagesFromPaths(IEnumerable<string> paths)
    {
        if (!_sessionHost.HasOpenModel || !_webViewReady)
            return;

        int added = 0;
        foreach (string p in paths)
        {
            try
            {
                var (idx, title, _) = _sessionHost.AppendAreaPackage(p);
                PostBridgeJson(new
                {
                    type = "cmd",
                    action = "append-package",
                    index = idx,
                    url = $"{AirGapResourceProvider.VirtualOrigin}/model/appended/{idx}",
                    title,
                    markUnsaved = false
                });
                added++;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    $"Failed to append \"{Path.GetFileName(p)}\": {ex.Message}",
                    "Append Area Package — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        if (added > 0)
        {
            RefreshWindowChrome();
            TriggerAsyncDwgCheck(forceNotify: true);
            UpdateStatus($"Appended {added} area package(s) into active scene (unsaved — press Ctrl+S to save)");
        }
    }

    private void PostHostCommand(string action)
    {
        if (!_webViewReady || !_sessionHost.HasOpenModel)
            return;

        PostBridgeJson(new { type = "cmd", action });
    }

    private void PostBridgeJson(object message)
    {
        if (!_webViewReady || ViewerWebView.CoreWebView2 is null)
            return;

        string json = JsonSerializer.Serialize(message);
        ViewerWebView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void RefreshWindowChrome()
    {
        bool hasModel = _sessionHost.HasOpenModel;
        bool busy = _isRefreshing || _isRefreshFlowActive;
        bool canInteract = hasModel && !busy;
        bool canRefreshDwg = canInteract && _sessionHost.HasLinkedDwg;

        BtnOpen.IsEnabled = !busy;
        BtnAppend.IsEnabled = canInteract;
        BtnAppendDwg.IsEnabled = !busy;
        BtnPopupAddDwg.IsEnabled = !busy;
        BtnSave.IsEnabled = canInteract;
        BtnSaveAs.IsEnabled = canInteract;
        BtnSync.IsEnabled = canInteract && !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath);
        BtnRefreshDwg.IsEnabled = canRefreshDwg;
        BtnBannerRefresh.IsEnabled = canRefreshDwg;
        BtnPopupRefresh.IsEnabled = canRefreshDwg;

        bool canCancelBackground = _isRefreshing && _refreshCts is not null;
        BtnCancelRefresh.Visibility = canCancelBackground ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelRefresh.IsEnabled = canCancelBackground && !IsRefreshCancellationRequested();

        BadgeEncrypted.Visibility = _sessionHost.IsEncrypted ? Visibility.Visible : Visibility.Collapsed;

        UpdateDwgBadge();

        if (!hasModel)
        {
            Title = "Plant 3D Offline Viewer";
            return;
        }

        string fileName = !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath)
            ? Path.GetFileName(_sessionHost.CurrentFilePath)
            : "Unsaved";
        string dirtyMark = HasAnyUnsavedChanges ? "*" : string.Empty;
        string encMark = _sessionHost.IsEncrypted ? " [Encrypted]" : string.Empty;
        Title = $"{dirtyMark}{_sessionHost.ModelTitle} [{fileName}]{encMark} — Plant 3D Offline Viewer";
    }

    private void StartChangeMonitor()
    {
        StopChangeMonitor();
        if (!_sessionHost.HasOpenModel)
            return;

        var monitor = new DwgChangeMonitor(_sessionHost);
        monitor.DiskModelUpdated += OnMonitorDiskModelUpdated;
        monitor.SourceDwgStatusChanged += OnMonitorSourceDwgStatusChanged;
        _changeMonitor = monitor;
        monitor.Start();
    }

    private void StopChangeMonitor()
    {
        DwgChangeMonitor? old = _changeMonitor;
        _changeMonitor = null;
        if (old is null)
            return;

        old.DiskModelUpdated -= OnMonitorDiskModelUpdated;
        old.SourceDwgStatusChanged -= OnMonitorSourceDwgStatusChanged;
        old.Dispose();
    }

    private void TriggerAsyncDwgCheck(bool forceNotify)
    {
        DwgChangeMonitor? monitor = _changeMonitor;
        if (monitor is null)
            return;

        _ = Task.Run(() => monitor.CheckDwgSourcesNow(forceNotify));
    }

    private void OnMonitorDiskModelUpdated(bool isNewModel, string summary)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_sessionHost.HasOpenModel || _isRefreshing)
                return;

            _pendingDiskUpdate = (isNewModel, summary);
            _dismissedDiskBannerKey = null;
            UpdateAlertBanner();
        });
    }

    private void OnMonitorSourceDwgStatusChanged(DwgChangeCheckResult result)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_sessionHost.HasOpenModel)
                return;

            _lastDwgCheck = result;
            if (!result.HasModifications)
                _dismissedDwgBannerKey = null;

            UpdateDwgBadge();
            UpdateAlertBanner();

            if (PopupDwgSources.IsOpen)
                PopulateDwgSourcesPopup();
        });
    }

    private void UpdateDwgBadge()
    {
        bool hasSources = _sessionHost.HasOpenModel &&
                          (_sessionHost.HasLinkedDwg ||
                           (_sessionHost.SourceLink?.Xrefs.Count ?? 0) > 0 ||
                           (_lastDwgCheck?.AllFiles.Count ?? 0) > 0);

        if (!hasSources)
        {
            BtnDwgSources.Visibility = Visibility.Collapsed;
            PopupDwgSources.IsOpen = false;
            return;
        }

        BtnDwgSources.Visibility = Visibility.Visible;

        if (_lastDwgCheck is null)
        {
            ApplyBadgeStyle("DWG: Linked", "CuiBadgeSafeBg", "CuiBadgeSafeBorder", "CuiBadgeSafeFg");
            BtnDwgSources.ToolTip = "Checking linked source DWG files... Click for details.";
            return;
        }

        if (_lastDwgCheck.HasModifications)
        {
            int count = _lastDwgCheck.ModifiedFiles.Count;
            ApplyBadgeStyle($"DWG: {count} Modified", "CuiBadgeLockBg", "CuiBadgeLockBorder", "CuiBadgeLockFg");
            BtnDwgSources.ToolTip = $"{_lastDwgCheck.SummaryText}\nClick to inspect modified source DWG files.";
            return;
        }

        if (!_lastDwgCheck.HasAnyAccessibleSource)
        {
            ApplyBadgeStyle("DWG: Offline", "CuiBadgeNeutralBg", "CuiBadgeNeutralBorder", "CuiBadgeNeutralFg");
            BtnDwgSources.ToolTip = "Linked source DWG paths are not accessible on this PC.\nClick to view linked paths.";
            return;
        }

        ApplyBadgeStyle("DWG: Linked", "CuiBadgeSafeBg", "CuiBadgeSafeBorder", "CuiBadgeSafeFg");
        BtnDwgSources.ToolTip = !string.IsNullOrWhiteSpace(_lastDwgCheck.SummaryText)
            ? $"{_lastDwgCheck.SummaryText}\nClick to view or manage linked DWG files."
            : "All linked source DWG files are up to date.\nClick to view or manage linked DWG files.";
    }

    private void ApplyBadgeStyle(string label, string bgKey, string borderKey, string fgKey)
    {
        BtnDwgSources.Content = label;
        BtnDwgSources.Background = (Brush)FindResource(bgKey);
        BtnDwgSources.BorderBrush = (Brush)FindResource(borderKey);
        BtnDwgSources.Foreground = (Brush)FindResource(fgKey);
    }

    private void UpdateAlertBanner()
    {
        // Priority 0: Active background DWG extraction or refresh progress (works on Welcome screen too!)
        if (!string.IsNullOrWhiteSpace(_activeProgressBannerText))
        {
            AlertBanner.Background = (Brush)FindResource("CuiBannerSyncBg");
            AlertBanner.BorderBrush = (Brush)FindResource("CuiBannerSyncBorder");
            TxtAlertBanner.Foreground = (Brush)FindResource("CuiBannerSyncFg");
            TxtAlertBanner.Text = _activeProgressBannerText;

            BtnBannerSync.Visibility = Visibility.Collapsed;
            BtnBannerRefresh.Visibility = Visibility.Collapsed;
            BtnBannerDetails.Visibility = Visibility.Collapsed;
            BtnBannerDismiss.Visibility = Visibility.Collapsed;
            AlertBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_sessionHost.HasOpenModel)
        {
            // Priority 1: Exported model / review file on disk is already newer -> prompt Sync (never auto-reload)
            if (_pendingDiskUpdate is { } diskUpd)
            {
                string diskKey = $"{diskUpd.IsNewModel}|{diskUpd.Summary}";
                if (!string.Equals(diskKey, _dismissedDiskBannerKey, StringComparison.Ordinal))
                {
                    AlertBanner.Background = (Brush)FindResource("CuiBannerSyncBg");
                    AlertBanner.BorderBrush = (Brush)FindResource("CuiBannerSyncBorder");
                    TxtAlertBanner.Foreground = (Brush)FindResource("CuiBannerSyncFg");
                    TxtAlertBanner.Text = string.IsNullOrWhiteSpace(diskUpd.Summary)
                        ? (diskUpd.IsNewModel ? "Model updated from DWG — Click Sync" : "New review comments on disk — Click Sync")
                        : diskUpd.Summary;

                    BtnBannerSync.Visibility = Visibility.Visible;
                    BtnBannerRefresh.Visibility = Visibility.Collapsed;
                    BtnBannerDetails.Visibility = Visibility.Collapsed;
                    BtnBannerDismiss.Visibility = Visibility.Visible;
                    AlertBanner.Visibility = Visibility.Visible;
                    return;
                }
            }

            // Priority 2: Linked source .dwg / XREF / appended source .dwg modified on disk -> prompt Refresh
            if (_lastDwgCheck is { HasModifications: true } dwgCheck)
            {
                string dwgKey = BuildDwgModifiedKey(dwgCheck);
                if (!string.Equals(dwgKey, _dismissedDwgBannerKey, StringComparison.Ordinal))
                {
                    AlertBanner.Background = (Brush)FindResource("CuiBannerDwgBg");
                    AlertBanner.BorderBrush = (Brush)FindResource("CuiBannerDwgBorder");
                    TxtAlertBanner.Foreground = (Brush)FindResource("CuiBannerDwgFg");
                    TxtAlertBanner.Text = FormatDwgModifiedBannerText(dwgCheck);

                    BtnBannerSync.Visibility = Visibility.Collapsed;
                    BtnBannerRefresh.Visibility = _sessionHost.HasLinkedDwg ? Visibility.Visible : Visibility.Collapsed;
                    BtnBannerRefresh.IsEnabled = !(_isRefreshing || _isRefreshFlowActive) && _sessionHost.HasLinkedDwg;
                    BtnBannerDetails.Visibility = Visibility.Visible;
                    BtnBannerDismiss.Visibility = Visibility.Visible;
                    AlertBanner.Visibility = Visibility.Visible;
                    return;
                }
            }
        }

        // Priority 3: Transient success / status notice (e.g., after appending/removing DWG or refreshing)
        if (_transientBanner is { } notice && !string.IsNullOrWhiteSpace(notice.Message))
        {
            if (notice.IsWarning)
            {
                AlertBanner.Background = (Brush)FindResource("CuiBannerDwgBg");
                AlertBanner.BorderBrush = (Brush)FindResource("CuiBannerDwgBorder");
                TxtAlertBanner.Foreground = (Brush)FindResource("CuiBannerDwgFg");
            }
            else
            {
                AlertBanner.Background = (Brush)FindResource("CuiBadgeSafeBg");
                AlertBanner.BorderBrush = (Brush)FindResource("CuiBadgeSafeBorder");
                TxtAlertBanner.Foreground = (Brush)FindResource("CuiBadgeSafeFg");
            }

            TxtAlertBanner.Text = notice.Message;
            BtnBannerSync.Visibility = Visibility.Collapsed;
            BtnBannerRefresh.Visibility = Visibility.Collapsed;
            BtnBannerDetails.Visibility = Visibility.Collapsed;
            BtnBannerDismiss.Visibility = Visibility.Visible;
            AlertBanner.Visibility = Visibility.Visible;
            return;
        }

        AlertBanner.Visibility = Visibility.Collapsed;
    }

    private void PopulateDwgSourcesPopup()
    {
        DwgChangeCheckResult check = _lastDwgCheck
            ?? DwgLinkTracker.CheckLinkStatus(_sessionHost.SourceLink, _sessionHost.GetAppendedSourceStamps());

        string? lastExportRaw = _sessionHost.SourceLink?.LastExportUtc;
        if (!string.IsNullOrWhiteSpace(lastExportRaw) &&
            DateTimeOffset.TryParse(lastExportRaw, out DateTimeOffset exportedAt))
        {
            TxtDwgPopupExportTime.Text = $"Last export: {exportedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        }
        else
        {
            TxtDwgPopupExportTime.Text = string.Empty;
        }

        IReadOnlyList<P3dViewSourceLayer>? sourceLayers = _sessionHost.SourceLayers;
        int totalGeometryChunks = sourceLayers is { Count: > 0 }
            ? sourceLayers.Sum(l => Math.Max(0, l.ChunkCount))
            : _sessionHost.ChunkCount;

        var layerByPath = new Dictionary<string, P3dViewSourceLayer>(StringComparer.OrdinalIgnoreCase);
        if (sourceLayers is { Count: > 0 })
        {
            foreach (P3dViewSourceLayer layer in sourceLayers)
            {
                if (layer is null || string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                    continue;
                string norm = NormalizePathForLookup(layer.SourceDwgPath);
                if (!layerByPath.ContainsKey(norm))
                    layerByPath[norm] = layer;
            }
        }

        bool isModelFederated = _sessionHost.SourceLink?.IsFederated == true;
        var rows = new List<DwgSourceRowViewModel>(check.AllFiles.Count);
        foreach (DwgFileChangeDetail file in check.AllFiles)
        {
            P3dViewSourceLayer? matchedLayer = null;
            if (!file.IsAppendedSource && !string.IsNullOrWhiteSpace(file.Path))
            {
                layerByPath.TryGetValue(NormalizePathForLookup(file.Path), out matchedLayer);
            }

            bool isFederatedRow = !file.IsAppendedSource &&
                ((matchedLayer is not null && IncrementalRefreshPlanner.IsFederatedLayer(matchedLayer)) ||
                 (sourceLayers is not { Count: > 0 } && isModelFederated && file.IsXref));

            string roleLabel;
            Brush roleBg;
            Brush roleBorder;
            Brush roleFg;

            if (file.IsAppendedSource)
            {
                roleLabel = "Appended";
                roleBg = RoleAppendedBg;
                roleBorder = RoleAppendedBorder;
                roleFg = RoleAppendedFg;
            }
            else if (isFederatedRow)
            {
                roleLabel = "DWG";
                roleBg = RoleDwgBg;
                roleBorder = RoleDwgBorder;
                roleFg = RoleDwgFg;
            }
            else if (file.IsXref)
            {
                roleLabel = "XREF";
                roleBg = RoleXrefBg;
                roleBorder = RoleXrefBorder;
                roleFg = RoleXrefFg;
            }
            else
            {
                roleLabel = "Master";
                roleBg = RoleMasterBg;
                roleBorder = RoleMasterBorder;
                roleFg = RoleMasterFg;
            }

            string statusText;
            Brush statusFg;
            FontWeight statusWeight;

            switch (file.Status)
            {
                case DwgFileChangeStatus.Modified:
                    statusText = file.CurrentLastWriteUtc.HasValue
                        ? $"Modified {file.CurrentLastWriteUtc.Value.ToLocalTime():HH:mm:ss}"
                        : "Modified";
                    statusFg = StatusModifiedBrush;
                    statusWeight = FontWeights.SemiBold;
                    break;
                case DwgFileChangeStatus.Missing:
                    statusText = "Not accessible";
                    statusFg = StatusMissingBrush;
                    statusWeight = FontWeights.Normal;
                    break;
                default:
                    statusText = "Up to date";
                    statusFg = StatusOkBrush;
                    statusWeight = FontWeights.Normal;
                    break;
            }

            bool canRemove = !file.IsAppendedSource &&
                             matchedLayer is not null &&
                             IncrementalRefreshPlanner.IsFederatedLayer(matchedLayer) &&
                             !string.IsNullOrWhiteSpace(matchedLayer.LayerKey) &&
                             (totalGeometryChunks - Math.Max(0, matchedLayer.ChunkCount)) >= 1;

            rows.Add(new DwgSourceRowViewModel(
                roleLabel,
                roleBg,
                roleBorder,
                roleFg,
                file.Name,
                file.Path,
                statusText,
                statusFg,
                statusWeight,
                LayerKey: matchedLayer?.LayerKey,
                CanRemove: canRemove));
        }

        ListDwgSources.ItemsSource = rows;
        bool busy = _isRefreshing || _isRefreshFlowActive;
        BtnPopupRefresh.IsEnabled = !busy && _sessionHost.HasLinkedDwg;
        BtnPopupAddDwg.IsEnabled = !busy;
    }

    private static string FormatDwgModifiedBannerText(DwgChangeCheckResult check)
    {
        if (check.ModifiedFiles.Count == 1)
        {
            DwgFileChangeDetail m = check.ModifiedFiles[0];
            string timePart = m.CurrentLastWriteUtc.HasValue
                ? $" ({m.CurrentLastWriteUtc.Value.ToLocalTime():HH:mm:ss})"
                : string.Empty;
            return $"New data in DWG: {m.Name}{timePart} — Click Refresh";
        }

        string fileList = string.Join(", ", check.ModifiedFiles.Take(3).Select(f => f.Name));
        if (check.ModifiedFiles.Count > 3)
            fileList += $" (+{check.ModifiedFiles.Count - 3} more)";

        return $"New data in DWG: {fileList} — Click Refresh";
    }

    private static string BuildDwgModifiedKey(DwgChangeCheckResult check)
    {
        var sb = new StringBuilder();
        foreach (DwgFileChangeDetail f in check.ModifiedFiles)
        {
            sb.Append(f.Path)
              .Append('|')
              .Append(f.CurrentLastWriteUtc?.Ticks ?? 0L)
              .Append('|')
              .Append(f.CurrentFileSizeBytes ?? -1L)
              .Append(';');
        }
        return sb.ToString();
    }

    private async Task<bool> SaveFromViewerAsync()
    {
        if (!_webViewReady || !_sessionHost.HasOpenModel)
            return false;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingSaveTcs = tcs;
        PostHostCommand("save");

        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(120)));
        if (completed != tcs.Task)
        {
            if (ReferenceEquals(_pendingSaveTcs, tcs))
                _pendingSaveTcs = null;
            return false;
        }

        return await tcs.Task;
    }

    private async Task TriggerSyncAndAwaitAsync()
    {
        if (!_webViewReady || !_sessionHost.HasOpenModel)
            return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingSyncTcs = tcs;
        PostHostCommand("sync");

        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        if (completed != tcs.Task && ReferenceEquals(_pendingSyncTcs, tcs))
        {
            _pendingSyncTcs = null;
        }
    }

    private void UpdateStatus(string message)
    {
        _ = message;
    }

    private static string ReadStringProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static List<P3dViewAppendedPackage>? ParseAppendedPackagesFromBridge(JsonElement root)
    {
        if (!root.TryGetProperty("appendedPackages", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<P3dViewAppendedPackage>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string title = ReadStringProperty(item, "title");
            string b64 = ReadStringProperty(item, "b64");
            if (string.IsNullOrWhiteSpace(b64))
                continue;

            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                if (bytes.Length > 0)
                    list.Add(new P3dViewAppendedPackage(string.IsNullOrWhiteSpace(title) ? "Appended" : title, bytes));
            }
            catch
            {
                // Skip invalid base64 entries
            }
        }

        return list.Count > 0 ? list : null;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => PromptAndOpenFile();

    private void OnAppendClick(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Append Plant 3D Area Package (.p3dweb)",
            Filter = AppendFileFilter,
            Multiselect = true,
            CheckFileExists = true
        };

        if (ofd.ShowDialog(this) == true && ofd.FileNames.Length > 0)
        {
            AppendPackagesFromPaths(ofd.FileNames);
        }
    }

    private async void OnAppendDwgClick(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive)
            return;

        PopupDwgSources.IsOpen = false;

        var ofd = new OpenFileDialog
        {
            Title = _sessionHost.HasOpenModel
                ? "Append AutoCAD Plant 3D Drawing(s) (.dwg)"
                : "Open AutoCAD Plant 3D Drawing(s) (.dwg)",
            Filter = AppendDwgFileFilter,
            Multiselect = true,
            CheckFileExists = true
        };

        if (ofd.ShowDialog(this) == true && ofd.FileNames.Length > 0)
        {
            await AppendOrOpenDwgFilesAsync(ofd.FileNames);
        }
    }

    private async Task AppendOrOpenDwgFilesAsync(IReadOnlyList<string> dwgPaths)
    {
        if (_isRefreshing || _isRefreshFlowActive || _isClosed || dwgPaths is null || dwgPaths.Count == 0)
            return;

        var validPaths = new List<string>(dwgPaths.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in dwgPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string full = NormalizePathForLookup(raw);
            if (!full.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                continue;
            if (seen.Add(full))
                validPaths.Add(full);
        }

        if (validPaths.Count == 0)
            return;

        _isRefreshFlowActive = true;
        RefreshWindowChrome();

        try
        {
            AcCoreConsoleInstallation? consoleInstall = await Task.Run(() => AcCoreConsoleLocator.FindBest());
            if (_isClosed)
                return;

            if (consoleInstall is null)
            {
                MessageBox.Show(
                    this,
                    "AutoCAD Plant 3D Core Console (accoreconsole.exe) was not found on this machine.\n\n" +
                    "Direct .dwg extraction requires a local installation of AutoCAD Plant 3D 2026 or 2027.",
                    "Append DWG — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            bool discardUnsavedInJs = false;
            if (_sessionHost.HasOpenModel && _reviewDirty)
            {
                var (proceed, discard) = await PromptSaveBeforeRefreshAsync("Append DWG");
                if (!proceed || _isClosed)
                    return;
                discardUnsavedInJs = discard;
            }

            bool wasModelOpen = _sessionHost.HasOpenModel;
            IReadOnlyList<P3dViewSourceLayer>? existingLayers = _sessionHost.SourceLayers;
            DwgSourceLinkMetadata? existingLink = _sessionHost.SourceLink;

            bool isExistingFederatedModel = wasModelOpen &&
                ((existingLink?.IsFederated ?? false) ||
                 (existingLayers?.Any(IncrementalRefreshPlanner.IsFederatedLayer) ?? false));
            bool includeXrefsInsideDwgs = isExistingFederatedModel
                ? (existingLink?.ExportProfile?.IncludeXrefs ?? false)
                : false;

            List<string>? alreadyFederatedDwgPaths = null;
            if (wasModelOpen)
            {
                var existingPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (existingLayers is { Count: > 0 })
                {
                    foreach (P3dViewSourceLayer layer in existingLayers)
                    {
                        if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                            existingPathSet.Add(layer.SourceDwgPath);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(existingLink?.MasterDwg?.Path))
                {
                    existingPathSet.Add(existingLink.MasterDwg.Path);
                }

                if (existingPathSet.Count > 0)
                    alreadyFederatedDwgPaths = existingPathSet.ToList();
            }

            var cts = new CancellationTokenSource();
            _refreshCts = cts;
            _isRefreshing = true;
            _transientBanner = null;
            _activeProgressBannerText = $"Extracting {validPaths.Count} DWG{(validPaths.Count == 1 ? "" : "s")} in background — AutoCAD unaffected...";
            RefreshWindowChrome();
            UpdateAlertBanner();

            bool monitorSuspended = false;
            bool monitorRestarted = false;

            try
            {
                var progress = new Progress<(int Completed, int Total, string Status)>(p =>
                {
                    if (_isClosed || !_isRefreshing || IsRefreshCancellationRequested())
                        return;

                    _activeProgressBannerText = !string.IsNullOrWhiteSpace(p.Status)
                        ? (p.Completed > 0 ? $"Extracting DWGs: {p.Status}" : p.Status)
                        : $"Extracting {p.Completed}/{p.Total} DWG(s) in background — AutoCAD unaffected...";
                    UpdateAlertBanner();
                });

                var batchRequest = new BackgroundDwgBatchRequest
                {
                    DwgPaths = validPaths,
                    IncludeXrefsInsideDwgs = includeXrefsInsideDwgs,
                    AlreadyFederatedDwgPaths = alreadyFederatedDwgPaths,
                    ExportProfile = existingLink?.ExportProfile?.Clone(),
                    FixedWorldOriginCad = wasModelOpen ? _sessionHost.WorldOriginCad : null,
                    FixedUnit = wasModelOpen ? _sessionHost.Unit : null,
                    ModelTitle = wasModelOpen ? _sessionHost.ModelTitle : null,
                    InstallationOverride = consoleInstall,
                    MaxParallelWorkers = 3
                };

                BackgroundDwgBatchResult batchResult = await BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync(
                    batchRequest,
                    progress,
                    cts.Token);

                if (_isClosed)
                    return;

                if (batchResult.WasCancelled || cts.IsCancellationRequested)
                {
                    _transientBanner = ("Background DWG extraction cancelled.", true);
                    return;
                }

                if (!batchResult.Ok)
                {
                    string errMsg = string.IsNullOrWhiteSpace(batchResult.Message)
                        ? "Background DWG extraction did not succeed."
                        : batchResult.Message;
                    _transientBanner = ($"DWG extraction failed: {errMsg}", true);
                    MessageBox.Show(
                        this,
                        $"Could not extract selected DWG file(s):\n\n{errMsg}",
                        "Append DWG Failed — Plant 3D Offline Viewer",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                _activeProgressBannerText = "Applying federated DWG layers...";
                UpdateAlertBanner();

                _changeMonitor?.Suspend();
                monitorSuspended = true;

                DesktopRefreshApplyResult apply = await Task.Run(() =>
                    _sessionHost.ApplyFederatedLayerMutationsAtomic(
                        addedOrReplacedLayers: batchResult.Layers,
                        removedLayerKeys: null,
                        fallbackOriginCad: batchResult.WorldOriginCad,
                        fallbackUnit: batchResult.Unit,
                        fallbackModelTitle: batchResult.ModelTitle,
                        fallbackProfile: batchResult.SourceLink?.ExportProfile));

                if (_isClosed)
                    return;

                if (!apply.Ok)
                {
                    _transientBanner = ($"Failed to apply DWG layers: {apply.Message}", true);
                    MessageBox.Show(
                        this,
                        $"DWG extraction completed, but updating the model failed:\n\n{apply.Message}",
                        "Append DWG Failed — Plant 3D Offline Viewer",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }

                _pendingDiskUpdate = null;
                _dismissedDiskBannerKey = null;
                _dismissedDwgBannerKey = null;

                if (wasModelOpen)
                {
                    if (discardUnsavedInJs && _webViewReady && ViewerWebView.CoreWebView2 is not null)
                    {
                        try
                        {
                            await ViewerWebView.CoreWebView2.ExecuteScriptAsync(
                                "try { window.P3D && window.P3D.app && window.P3D.app.ui && window.P3D.app.ui._setReviewDirty(false); } catch (e) {}");
                        }
                        catch
                        {
                            // Ignore script errors if viewer is mid-navigation
                        }
                    }

                    _forceNextSyncNewModel = true;
                    await TriggerSyncAndAwaitAsync();
                    if (_isClosed)
                        return;
                }
                else
                {
                    _reviewDirty = false;
                    _forceNextSyncNewModel = false;
                    _lastDwgCheck = null;
                    PopupDwgSources.IsOpen = false;
                    WelcomeOverlay.Visibility = Visibility.Collapsed;
                    ViewerWebView.Visibility = Visibility.Visible;

                    if (_webViewReady)
                    {
                        _loadGeneration++;
                        ViewerWebView.CoreWebView2.Navigate($"{AirGapResourceProvider.EntryUrl}?load={_loadGeneration}");
                    }
                }

                StartChangeMonitor();
                monitorRestarted = true;

                await RefreshDwgStatusBadgeAsync();
                if (_isClosed)
                    return;

                string elapsed = batchResult.ElapsedMs >= 1000
                    ? $"{batchResult.ElapsedMs / 1000.0:F1}s"
                    : $"{batchResult.ElapsedMs} ms";
                string failNote = batchResult.FailedDwgCount > 0
                    ? $" ({batchResult.FailedDwgCount} failed)"
                    : string.Empty;
                int layerTotal = _sessionHost.SourceLayers?.Count ?? batchResult.SucceededDwgCount;
                string unsavedSuffix = FormatUnsavedLayerSuffix();

                string successMsg = wasModelOpen
                    ? $"Appended {batchResult.SucceededDwgCount} DWG{(batchResult.SucceededDwgCount == 1 ? "" : "s")}{failNote} ({layerTotal} total layer{(layerTotal == 1 ? "" : "s")}) in {elapsed}{unsavedSuffix}"
                    : $"Opened {batchResult.SucceededDwgCount} federated DWG{(batchResult.SucceededDwgCount == 1 ? "" : "s")}{failNote} ({batchResult.TotalComponents:N0} components) in {elapsed}{unsavedSuffix}";

                _transientBanner = (successMsg, batchResult.FailedDwgCount > 0);
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed)
                    _transientBanner = ("Background DWG extraction cancelled.", true);
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    _transientBanner = ($"Append DWG failed: {ex.Message}", true);
                    MessageBox.Show(
                        this,
                        $"Unexpected error during background DWG extraction:\n\n{ex.Message}",
                        "Append DWG — Plant 3D Offline Viewer",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            finally
            {
                _isRefreshing = false;
                _activeProgressBannerText = null;
                if (ReferenceEquals(_refreshCts, cts))
                    _refreshCts = null;
                try { cts.Dispose(); } catch { /* ignore */ }

                if (monitorSuspended && !monitorRestarted)
                    _changeMonitor?.Resume(refreshBaseline: false);
            }
        }
        finally
        {
            _isRefreshFlowActive = false;
            if (!_isClosed)
            {
                RefreshWindowChrome();
                UpdateAlertBanner();
            }
        }
    }

    private async void OnRemoveFederatedLayerClick(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive || !_sessionHost.HasOpenModel)
            return;

        if ((sender as FrameworkElement)?.Tag is not DwgSourceRowViewModel row ||
            !row.CanRemove ||
            string.IsNullOrWhiteSpace(row.LayerKey))
        {
            return;
        }

        PopupDwgSources.IsOpen = false;

        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Remove \"{row.Name}\" from this 3D model?\n\n" +
            "All 3D pins, viewpoints, redlines, section boxes, appended packages, and coordinate origin will be preserved.",
            "Remove DWG Layer — Plant 3D Offline Viewer",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
            return;

        _isRefreshFlowActive = true;
        RefreshWindowChrome();

        bool monitorSuspended = false;
        bool monitorRestarted = false;

        try
        {
            bool discardUnsavedInJs = false;
            if (_reviewDirty)
            {
                var (proceed, discard) = await PromptSaveBeforeRefreshAsync("Remove DWG Layer");
                if (!proceed || _isClosed)
                    return;
                discardUnsavedInJs = discard;
            }

            _isRefreshing = true;
            _transientBanner = null;
            _changeMonitor?.Suspend();
            monitorSuspended = true;
            RefreshWindowChrome();

            var sw = Stopwatch.StartNew();
            DesktopRefreshApplyResult apply = await Task.Run(() =>
                _sessionHost.ApplyFederatedLayerMutationsAtomic(
                    addedOrReplacedLayers: null,
                    removedLayerKeys: [row.LayerKey!]));
            sw.Stop();

            if (_isClosed)
                return;

            if (!apply.Ok)
            {
                _transientBanner = ($"Could not remove \"{row.Name}\": {apply.Message}", true);
                MessageBox.Show(
                    this,
                    $"Could not remove \"{row.Name}\":\n\n{apply.Message}",
                    "Remove DWG Layer Failed — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            _dismissedDwgBannerKey = null;

            if (discardUnsavedInJs && _webViewReady && ViewerWebView.CoreWebView2 is not null)
            {
                try
                {
                    await ViewerWebView.CoreWebView2.ExecuteScriptAsync(
                        "try { window.P3D && window.P3D.app && window.P3D.app.ui && window.P3D.app.ui._setReviewDirty(false); } catch (e) {}");
                }
                catch
                {
                    // Ignore script errors if viewer is mid-navigation
                }
            }

            _forceNextSyncNewModel = true;
            await TriggerSyncAndAwaitAsync();
            if (_isClosed)
                return;

            StartChangeMonitor();
            monitorRestarted = true;

            await RefreshDwgStatusBadgeAsync();
            if (_isClosed)
                return;

            string unsavedSuffix = FormatUnsavedLayerSuffix();
            _transientBanner = ($"Removed \"{row.Name}\" in {sw.ElapsedMilliseconds} ms — coordinates and reviews preserved{unsavedSuffix}", false);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                _transientBanner = ($"Remove DWG failed: {ex.Message}", true);
                MessageBox.Show(
                    this,
                    $"Unexpected error removing DWG layer:\n\n{ex.Message}",
                    "Remove DWG Layer — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            _isRefreshing = false;
            _isRefreshFlowActive = false;
            if (monitorSuspended && !monitorRestarted)
                _changeMonitor?.Resume(refreshBaseline: false);
            if (!_isClosed)
            {
                RefreshWindowChrome();
                UpdateAlertBanner();
            }
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => PostHostCommand("save");

    private void OnSaveAsClick(object sender, RoutedEventArgs e) => PostHostCommand("save-as");

    private void OnSyncClick(object sender, RoutedEventArgs e) => PostHostCommand("sync");

    private void OnBannerSyncClick(object sender, RoutedEventArgs e) => PostHostCommand("sync");

    private void OnDwgSourcesClick(object sender, RoutedEventArgs e)
    {
        if (PopupDwgSources.IsOpen)
        {
            PopupDwgSources.IsOpen = false;
            return;
        }

        PopulateDwgSourcesPopup();
        PopupDwgSources.IsOpen = true;
    }

    private void OnBannerDetailsClick(object sender, RoutedEventArgs e)
    {
        PopulateDwgSourcesPopup();
        PopupDwgSources.IsOpen = true;
    }

    private async void OnPopupCheckNowClick(object sender, RoutedEventArgs e)
    {
        DwgChangeCheckResult? result = await Task.Run(() =>
            _changeMonitor?.CheckDwgSourcesNow(forceNotify: false)
            ?? DwgLinkTracker.CheckLinkStatus(_sessionHost.SourceLink, _sessionHost.GetAppendedSourceStamps()));

        if (result is not null)
        {
            _lastDwgCheck = result;
            if (!result.HasModifications)
                _dismissedDwgBannerKey = null;
            UpdateDwgBadge();
            UpdateAlertBanner();
            PopulateDwgSourcesPopup();
        }
    }

    private void OnPopupCloseClick(object sender, RoutedEventArgs e)
    {
        PopupDwgSources.IsOpen = false;
    }

    private void OnBannerDismissClick(object sender, RoutedEventArgs e)
    {
        if (BtnBannerSync.Visibility == Visibility.Visible && _pendingDiskUpdate is { } diskUpd)
        {
            _dismissedDiskBannerKey = $"{diskUpd.IsNewModel}|{diskUpd.Summary}";
        }
        else if (BtnBannerDetails.Visibility == Visibility.Visible && _lastDwgCheck is { HasModifications: true } dwgCheck)
        {
            _dismissedDwgBannerKey = BuildDwgModifiedKey(dwgCheck);
        }
        else
        {
            _transientBanner = null;
        }

        UpdateAlertBanner();
    }

    private void OnCancelRefreshClick(object sender, RoutedEventArgs e)
    {
        CancellationTokenSource? cts = _refreshCts;
        if (cts is null)
            return;

        BtnCancelRefresh.IsEnabled = false;
        _activeProgressBannerText = "Cancelling background DWG operation...";
        UpdateAlertBanner();
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Operation finished before cancellation ran
        }
    }

    private async void OnRefreshDwgClick(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive || !_sessionHost.HasOpenModel)
            return;

        PopupDwgSources.IsOpen = false;

        if (!_sessionHost.HasLinkedDwg)
        {
            MessageBox.Show(
                this,
                "This model does not have any linked source DWG files.",
                "Refresh from DWG — Plant 3D Offline Viewer",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _isRefreshFlowActive = true;
        RefreshWindowChrome();
        try
        {
            // Primary Zero-Freeze Engine: detect local AutoCAD Plant 3D Core Console (accoreconsole.exe) first.
            // Fall back to interactive Named Pipe IPC ONLY if no local accoreconsole.exe is installed.
            AcCoreConsoleInstallation? consoleInstall = await Task.Run(() => AcCoreConsoleLocator.FindBest());
            if (_isClosed)
                return;

            if (consoleInstall is not null)
            {
                await RunBackgroundAcCoreRefreshAsync(consoleInstall);
                return;
            }

            DwgSourceLinkMetadata? sourceLink = _sessionHost.SourceLink;
            if (sourceLink?.MasterDwg is null ||
                string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path) ||
                string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath))
            {
                MessageBox.Show(
                    this,
                    "AutoCAD Plant 3D Core Console (accoreconsole.exe) is required to refresh federated multi-DWG models, and was not found on this machine.",
                    "Refresh from DWG — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            await RunLegacyPipeRefreshAsync();
        }
        finally
        {
            _isRefreshFlowActive = false;
            if (!_isClosed)
            {
                RefreshWindowChrome();
                UpdateAlertBanner();
            }
        }
    }

    private async Task<(bool Proceed, bool DiscardUnsavedInJs)> PromptSaveBeforeRefreshAsync(string actionTitle = "Refresh from DWG")
    {
        if (!_reviewDirty)
            return (true, false);

        MessageBoxResult choice = MessageBox.Show(
            this,
            "You have unsaved review changes (3D pins, viewpoints, or redlines).\n\n" +
            $"Save them first so they are preserved before {actionTitle}?\n\n" +
            $"• Yes: Save now, then continue\n" +
            $"• No: Continue using the last saved review data\n" +
            $"• Cancel: Abort {actionTitle}",
            $"Unsaved Review Changes — {actionTitle}",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        if (choice == MessageBoxResult.Cancel)
            return (false, false);

        if (choice == MessageBoxResult.Yes)
        {
            UpdateStatus($"Saving unsaved review changes before {actionTitle}...");
            bool saved = await SaveFromViewerAsync();
            if (!saved)
            {
                UpdateStatus($"{actionTitle} cancelled — unsaved changes were not saved.");
                return (false, false);
            }
            return (true, false);
        }

        return (true, true);
    }

    private async Task RefreshDwgStatusBadgeAsync()
    {
        DwgChangeCheckResult? check = await Task.Run(() =>
            DwgLinkTracker.CheckLinkStatus(_sessionHost.SourceLink, _sessionHost.GetAppendedSourceStamps()));
        if (_isClosed)
            return;

        if (check is not null)
        {
            _lastDwgCheck = check;
            if (!check.HasModifications)
                _dismissedDwgBannerKey = null;
        }

        UpdateDwgBadge();
        UpdateAlertBanner();
    }

    private async Task RunBackgroundAcCoreRefreshAsync(AcCoreConsoleInstallation consoleInstall)
    {
        // Fast passive pre-check: if multi-layer metadata exists and all DWGs are already up to date,
        // skip prompting/work and report cleanly.
        IReadOnlyList<P3dViewSourceLayer>? initialLayers = _sessionHost.SourceLayers;
        DwgSourceLinkMetadata? initialLink = _sessionHost.SourceLink;
        if (initialLayers is { Count: > 0 })
        {
            IncrementalRefreshPlan prePlan = await Task.Run(() =>
                IncrementalRefreshPlanner.PlanRefresh(initialLayers, initialLink));
            if (_isClosed)
                return;

            if (prePlan.Kind == IncrementalRefreshPlanKind.UpToDate)
            {
                await RefreshDwgStatusBadgeAsync();
                if (!_isClosed)
                {
                    string msg = prePlan.HasAccessibleSource
                        ? "All linked DWG files are already up to date."
                        : "Source DWG files are not accessible on this PC.";
                    _transientBanner = (msg, !prePlan.HasAccessibleSource);
                    UpdateAlertBanner();
                }
                return;
            }
        }

        var (proceed, discardUnsavedInJs) = await PromptSaveBeforeRefreshAsync("Refresh from DWG");
        if (!proceed || _isClosed)
            return;

        // Re-read current session state in case Save As promoted an unsaved/area model to .p3dview
        DwgSourceLinkMetadata? sourceLink = _sessionHost.SourceLink;
        IReadOnlyList<P3dViewSourceLayer>? sourceLayers = _sessionHost.SourceLayers;
        if (!_sessionHost.HasLinkedDwg)
            return;

        IncrementalRefreshPlan plan = await Task.Run(() =>
            IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink));
        if (_isClosed)
            return;

        if (plan.Kind == IncrementalRefreshPlanKind.UpToDate && sourceLayers is { Count: > 0 })
        {
            await RefreshDwgStatusBadgeAsync();
            if (!_isClosed)
            {
                string msg = plan.HasAccessibleSource
                    ? "All linked DWG files are already up to date."
                    : "Source DWG files are not accessible on this PC.";
                _transientBanner = (msg, !plan.HasAccessibleSource);
                UpdateAlertBanner();
            }
            return;
        }

        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        _isRefreshing = true;
        _transientBanner = null;
        _activeProgressBannerText = FormatInitialBackgroundRefreshStatus(plan);
        _changeMonitor?.Suspend();
        RefreshWindowChrome();
        UpdateAlertBanner();

        bool committedRefresh = false;

        try
        {
            var progress = new Progress<(int Completed, int Total, string Status)>(p =>
            {
                if (_isClosed || !_isRefreshing || IsRefreshCancellationRequested())
                    return;

                if (plan.Kind == IncrementalRefreshPlanKind.IncrementalXrefsOnly &&
                    p.Completed == 0 &&
                    p.Total == 1 &&
                    plan.ModifiedLayers.Count == 1)
                {
                    string dwgName = GetSourceLayerDisplayFileName(plan.ModifiedLayers[0]);
                    _activeProgressBannerText = $"Refreshing 1/1 modified DWG ({dwgName}) in background — AutoCAD unaffected...";
                    UpdateAlertBanner();
                }
                else if (!string.IsNullOrWhiteSpace(p.Status))
                {
                    _activeProgressBannerText = p.Status;
                    UpdateAlertBanner();
                }
            });

            var bgRequest = new BackgroundRefreshRequest
            {
                Plan = plan,
                SourceLink = sourceLink,
                ExistingLayers = sourceLayers,
                ExportProfile = sourceLink?.ExportProfile,
                FixedWorldOriginCad = _sessionHost.WorldOriginCad,
                InstallationOverride = consoleInstall
            };

            BackgroundRefreshRunResult runResult = await BackgroundAcCoreRefreshRunner.RunAsync(
                bgRequest,
                progress,
                cts.Token);

            if (_isClosed)
                return;

            if (runResult.WasCancelled || cts.IsCancellationRequested)
            {
                _transientBanner = ("Background DWG refresh cancelled.", true);
                return;
            }

            if (runResult.WasUpToDate)
            {
                await RefreshDwgStatusBadgeAsync();
                if (!_isClosed)
                    _transientBanner = ("All linked DWG files are already up to date.", false);
                return;
            }

            if (!runResult.Ok)
            {
                string errMsg = string.IsNullOrWhiteSpace(runResult.Message)
                    ? "Background refresh did not succeed."
                    : runResult.Message;
                _transientBanner = ($"Refresh failed: {errMsg}", true);
                MessageBox.Show(
                    this,
                    $"Could not refresh model from source DWG:\n\n{errMsg}",
                    "Refresh from DWG Failed — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _activeProgressBannerText = "Applying refreshed DWG layers...";
            UpdateAlertBanner();
            DesktopRefreshApplyResult apply = await Task.Run(() =>
                _sessionHost.ApplyBackgroundRefreshAtomic(runResult));

            if (_isClosed)
                return;

            if (!apply.Ok)
            {
                _transientBanner = ($"Refresh failed: {apply.Message}", true);
                MessageBox.Show(
                    this,
                    $"Background refresh compiled updated geometry, but saving the model failed:\n\n{apply.Message}",
                    "Refresh Commit Failed — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            committedRefresh = true;
            _forceNextSyncNewModel = true;
            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            _dismissedDwgBannerKey = null;

            if (discardUnsavedInJs && _webViewReady && ViewerWebView.CoreWebView2 is not null)
            {
                try
                {
                    await ViewerWebView.CoreWebView2.ExecuteScriptAsync(
                        "try { window.P3D && window.P3D.app && window.P3D.app.ui && window.P3D.app.ui._setReviewDirty(false); } catch (e) {}");
                }
                catch
                {
                    // Ignore script execution errors if viewer is mid-navigation
                }
            }

            await TriggerSyncAndAwaitAsync();
            if (_isClosed)
                return;

            await RefreshDwgStatusBadgeAsync();
            if (!_isClosed)
                _transientBanner = (FormatBackgroundRefreshSummary(plan, runResult), false);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
                _transientBanner = ("Background DWG refresh cancelled.", true);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                _transientBanner = ($"Refresh failed: {ex.Message}", true);
                MessageBox.Show(
                    this,
                    $"Unexpected error during background DWG Refresh:\n\n{ex.Message}",
                    "Refresh from DWG — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            _isRefreshing = false;
            _activeProgressBannerText = null;
            if (ReferenceEquals(_refreshCts, cts))
                _refreshCts = null;
            try { cts.Dispose(); } catch { /* ignore */ }
            _changeMonitor?.Resume(refreshBaseline: committedRefresh && !_sessionHost.HasUnsavedLayerChanges);
            if (!_isClosed)
            {
                RefreshWindowChrome();
                UpdateAlertBanner();
            }
        }
    }

    private async Task RunLegacyPipeRefreshAsync()
    {
        var (proceed, discardUnsavedInJs) = await PromptSaveBeforeRefreshAsync();
        if (!proceed || _isClosed)
            return;

        // Re-read current path/link in case Save As promoted a .p3dweb to .p3dview
        string? targetPath = _sessionHost.CurrentFilePath;
        DwgSourceLinkMetadata? sourceLink = _sessionHost.SourceLink;
        if (sourceLink?.MasterDwg is null || string.IsNullOrWhiteSpace(targetPath))
            return;

        _isRefreshing = true;
        _changeMonitor?.Suspend();
        RefreshWindowChrome();
        UpdateStatus("Refreshing from source DWG via AutoCAD Plant 3D...");

        bool committedRefresh = false;

        try
        {
            bool stageOnlyForEncrypted = _sessionHost.CurrentFileKind == DesktopFileKind.P3dView &&
                                         (_sessionHost.IsEncrypted || _sessionHost.HasUnsavedLayerChanges);
            var ipcRequest = new DwgRefreshIpcRequest
            {
                Action = DwgLinkProtocol.ActionRefresh,
                TargetOutputPath = targetPath,
                SourceDwgPath = sourceLink.MasterDwg.Path,
                ExportProfile = sourceLink.ExportProfile,
                FixedWorldOriginCad = _sessionHost.WorldOriginCad,
                StageOnlyForEncrypted = stageOnlyForEncrypted
            };

            DwgRefreshIpcResponse resp = await _pipeClient.SendRefreshAsync(ipcRequest);
            if (_isClosed)
                return;

            if (DwgRefreshPipeClient.IsServerUnavailable(resp))
            {
                UpdateStatus("AutoCAD Plant 3D is not running — Refresh unavailable.");
                MessageBox.Show(
                    this,
                    "AutoCAD Plant 3D is not currently running (or the Plant3DtoHTML plugin is not loaded).\n\n" +
                    "To refresh this 3D model from its linked DWG:\n" +
                    "1. Open AutoCAD Plant 3D (with Plant3DtoHTML loaded) and click Refresh again, OR\n" +
                    "2. Run the P3D2HTMLREFRESH command inside AutoCAD Plant 3D.",
                    "AutoCAD Plant 3D Not Running — Refresh from DWG",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!resp.Ok)
            {
                string errMsg = DwgRefreshPipeClient.GetDisplayMessage(resp);
                UpdateStatus($"Refresh failed: {errMsg}");
                MessageBox.Show(
                    this,
                    $"Could not refresh model from source DWG:\n\n{errMsg}",
                    "Refresh from DWG Failed — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (!string.IsNullOrEmpty(resp.StagingFilePath))
            {
                string stagingFilePath = resp.StagingFilePath;
                DesktopRefreshApplyResult apply = await Task.Run(() =>
                    _sessionHost.ApplyRefreshedStagingAtomic(stagingFilePath));
                if (_isClosed)
                    return;

                if (!apply.Ok)
                {
                    UpdateStatus($"Refresh failed: {apply.Message}");
                    MessageBox.Show(
                        this,
                        $"AutoCAD compiled the updated model, but saving the encrypted .p3dview failed:\n\n{apply.Message}",
                        "Refresh Commit Failed — Plant 3D Offline Viewer",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }

                _forceNextSyncNewModel = true;
            }

            committedRefresh = true;
            _pendingDiskUpdate = null;
            _dismissedDiskBannerKey = null;
            _dismissedDwgBannerKey = null;
            UpdateAlertBanner();

            if (discardUnsavedInJs && _webViewReady && ViewerWebView.CoreWebView2 is not null)
            {
                try
                {
                    await ViewerWebView.CoreWebView2.ExecuteScriptAsync(
                        "try { window.P3D && window.P3D.app && window.P3D.app.ui && window.P3D.app.ui._setReviewDirty(false); } catch (e) {}");
                }
                catch
                {
                    // Ignore script execution errors if viewer is mid-navigation
                }
            }

            await TriggerSyncAndAwaitAsync();
            if (_isClosed)
                return;

            await RefreshDwgStatusBadgeAsync();
            if (_isClosed)
                return;

            string elapsedText = resp.ElapsedMs >= 1000
                ? $"{resp.ElapsedMs / 1000.0:0.0}s"
                : $"{resp.ElapsedMs} ms";
            string unsavedNote = resp.HadUnsavedEdits
                ? " (source DWG had unsaved edits in AutoCAD)"
                : string.Empty;
            UpdateStatus($"Refreshed from DWG ({resp.TotalComponents:N0} components in {elapsedText}){unsavedNote}");
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                UpdateStatus($"Refresh failed: {ex.Message}");
                MessageBox.Show(
                    this,
                    $"Unexpected error during DWG Refresh:\n\n{ex.Message}",
                    "Refresh from DWG — Plant 3D Offline Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            _isRefreshing = false;
            _changeMonitor?.Resume(refreshBaseline: committedRefresh && !_sessionHost.HasUnsavedLayerChanges);
            if (!_isClosed)
                RefreshWindowChrome();
        }
    }

    private bool IsRefreshCancellationRequested()
    {
        CancellationTokenSource? cts = _refreshCts;
        if (cts is null)
            return false;

        try
        {
            return cts.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static string FormatInitialBackgroundRefreshStatus(IncrementalRefreshPlan plan)
    {
        if (plan.Kind == IncrementalRefreshPlanKind.IncrementalXrefsOnly)
        {
            int count = Math.Max(1, plan.ModifiedLayers.Count);
            if (count == 1)
            {
                string dwgName = GetSourceLayerDisplayFileName(plan.ModifiedLayers[0]);
                return $"Refreshing 1/1 modified DWG ({dwgName}) in background — AutoCAD unaffected...";
            }

            string preview = string.Join(", ", plan.ModifiedLayers.Take(2).Select(GetSourceLayerDisplayFileName));
            if (count > 2)
                preview += $" +{count - 2} more";
            return $"Refreshing {count} modified DWGs ({preview}) in background — AutoCAD unaffected...";
        }

        string masterName = !string.IsNullOrWhiteSpace(plan.MasterDwgPath)
            ? Path.GetFileName(plan.MasterDwgPath)
            : "Master.dwg";

        if (plan.Kind == IncrementalRefreshPlanKind.FullUpgrade)
            return $"Upgrading {masterName} to multi-layer incremental format in background — AutoCAD unaffected...";

        int modifiedFedCount = plan.ModifiedLayers.Count(IncrementalRefreshPlanner.IsFederatedLayer);
        int reusableCount = plan.ReusableLayers.Count;
        bool hasReusableFederated = plan.ReusableLayers.Any(IncrementalRefreshPlanner.IsFederatedLayer);
        string reusableNoun = hasReusableFederated
            ? (reusableCount == 1 ? "layer" : "layers")
            : (reusableCount == 1 ? "XREF" : "XREFs");

        string targetDesc = modifiedFedCount > 0
            ? $"{masterName} + {modifiedFedCount} modified DWG{(modifiedFedCount == 1 ? "" : "s")}"
            : masterName;

        return reusableCount > 0
            ? $"Refreshing {targetDesc} (reusing {reusableCount} unchanged {reusableNoun}) in background — AutoCAD unaffected..."
            : $"Refreshing {targetDesc} in background — AutoCAD unaffected...";
    }

    private string FormatBackgroundRefreshSummary(IncrementalRefreshPlan plan, BackgroundRefreshRunResult runResult)
    {
        string elapsedText = runResult.ElapsedMs >= 1000
            ? $"{runResult.ElapsedMs / 1000.0:F1}s"
            : $"{runResult.ElapsedMs} ms";
        string unsavedSuffix = FormatUnsavedLayerSuffix();

        if (runResult.PlanKind == IncrementalRefreshPlanKind.IncrementalXrefsOnly)
        {
            int modifiedCount = Math.Max(1, runResult.LayerReplacements.Count);
            int skippedCount = plan.ReusableLayers.Count;
            string dwgWord = modifiedCount == 1 ? "DWG" : "DWGs";
            string skippedPart = skippedCount > 0 ? $" ({skippedCount} unchanged skipped)" : string.Empty;
            return $"Refreshed {modifiedCount} modified {dwgWord}{skippedPart} in {elapsedText} — AutoCAD unaffected{unsavedSuffix}";
        }

        if (runResult.PlanKind == IncrementalRefreshPlanKind.FullWithLayerReuse)
        {
            int modifiedFedCount = runResult.OrderedLayers is { Count: > 0 }
                ? runResult.OrderedLayers.Count(l => !l.Reused && l.Layer is not null && IncrementalRefreshPlanner.IsFederatedLayer(l.Layer))
                : plan.ModifiedLayers.Count(IncrementalRefreshPlanner.IsFederatedLayer);
            int reusedCount = runResult.OrderedLayers?.Count(l => l.Reused) ?? plan.ReusableLayers.Count;
            bool hasReusedFederated = runResult.OrderedLayers is { Count: > 0 }
                ? runResult.OrderedLayers.Any(l => l.Reused && l.Layer is not null && IncrementalRefreshPlanner.IsFederatedLayer(l.Layer))
                : plan.ReusableLayers.Any(IncrementalRefreshPlanner.IsFederatedLayer);
            string reusedNoun = hasReusedFederated
                ? (reusedCount == 1 ? "layer" : "layers")
                : (reusedCount == 1 ? "XREF" : "XREFs");

            string targetPart = modifiedFedCount > 0
                ? $"host + {modifiedFedCount} federated DWG{(modifiedFedCount == 1 ? "" : "s")}"
                : "host DWG";
            string reusedPart = reusedCount > 0
                ? $" ({reusedCount} unchanged {reusedNoun} reused)"
                : string.Empty;
            return $"Refreshed {targetPart}{reusedPart} in {elapsedText} — AutoCAD unaffected{unsavedSuffix}";
        }

        if (runResult.PlanKind == IncrementalRefreshPlanKind.FullUpgrade)
        {
            int layerCount = runResult.FullUpgradeLayers?.Count
                ?? runResult.OrderedLayers?.Count
                ?? _sessionHost.SourceLayers?.Count
                ?? 0;
            string layerPart = layerCount > 0
                ? $" ({layerCount} layer{(layerCount == 1 ? "" : "s")})"
                : string.Empty;
            return $"Upgraded to multi-layer format{layerPart} in {elapsedText} — AutoCAD unaffected{unsavedSuffix}";
        }

        return $"Refreshed from DWG in {elapsedText} — AutoCAD unaffected{unsavedSuffix}";
    }

    private string FormatUnsavedLayerSuffix()
    {
        if (!_sessionHost.HasUnsavedLayerChanges)
            return string.Empty;

        return !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath)
            ? " — unsaved (press Ctrl+S to save)"
            : " — Click Save As to save .p3dview";
    }

    private static string GetSourceLayerDisplayFileName(P3dViewSourceLayer layer)
    {
        if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
            return Path.GetFileName(layer.SourceDwgPath);
        if (!string.IsNullOrWhiteSpace(layer.SourceName))
            return layer.SourceName.Trim();
        return string.IsNullOrWhiteSpace(layer.LayerKey) ? "DWG" : layer.LayerKey;
    }

    private static string NormalizePathForLookup(string path)
    {
        string trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private string GetDefaultDirectoryForUnsavedSession()
    {
        IReadOnlyList<P3dViewSourceLayer>? layers = _sessionHost.SourceLayers;
        if (layers is { Count: > 0 })
        {
            foreach (P3dViewSourceLayer layer in layers)
            {
                if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                {
                    string? dir = Path.GetDirectoryName(layer.SourceDwgPath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        return dir;
                }
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private static string SanitizeSuggestedFileName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "Plant3D_Model";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(title.Length);
        foreach (char c in title.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string cleaned = sb.ToString().Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Plant3D_Model" : cleaned;
    }

    private void OnRegisterAssocClick(object sender, RoutedEventArgs e)
    {
        FileAssociationResult res = DesktopSessionHost.RegisterFileAssociation();
        UpdateStatus(res.Message);
        MessageBox.Show(
            this,
            res.Message + (res.Ok ? "\n\nDouble-clicking any .p3dview file in Windows Explorer will now open directly in Plant3DViewer.exe." : string.Empty),
            "Register .p3dview File Association",
            MessageBoxButton.OK,
            res.Ok ? MessageBoxImage.Information : MessageBoxImage.Error);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive)
            return;

        ModifierKeys mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            PromptAndOpenFile();
            return;
        }

        if (_sessionHost.HasOpenModel)
        {
            if (mods == ModifierKeys.Control && e.Key == Key.S)
            {
                e.Handled = true;
                PostHostCommand("save");
                return;
            }

            if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
            {
                e.Handled = true;
                PostHostCommand("save-as");
                return;
            }

            if (mods == ModifierKeys.None && e.Key == Key.F5 && !string.IsNullOrWhiteSpace(_sessionHost.CurrentFilePath))
            {
                e.Handled = true;
                PostHostCommand("sync");
            }
        }
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (_isRefreshing || _isRefreshFlowActive)
            return;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        e.Handled = true;

        string[] dwgFiles = files
            .Where(f => !string.IsNullOrWhiteSpace(f) &&
                        f.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(f))
            .ToArray();

        if (dwgFiles.Length > 0 && dwgFiles.Length == files.Length)
        {
            _ = AppendOrOpenDwgFilesAsync(dwgFiles);
            return;
        }

        if (_sessionHost.HasOpenModel &&
            files.All(f => f.EndsWith(".p3dweb", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".p3dw", StringComparison.OrdinalIgnoreCase)))
        {
            AppendPackagesFromPaths(files);
            return;
        }

        if (dwgFiles.Length > 0)
        {
            _ = AppendOrOpenDwgFilesAsync(dwgFiles);
            return;
        }

        OpenModelFile(files[0]);
    }
}
