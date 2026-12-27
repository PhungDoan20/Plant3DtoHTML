using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Plugin.Extraction;
using Plant3DtoHTML.Plugin.Links;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfVisibility = System.Windows.Visibility;

namespace Plant3DtoHTML.Plugin.UI;

public sealed class ProjectDwgCheckItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public string FullPath { get; init; } = string.Empty;
    public string RelativeDisplayPath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string FolderGroup { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public bool IsActiveDrawing { get; init; }
    public bool IsFromProject { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public string FormattedSize => PlantProjectDwgDiscoverer.FormatFileSize(FileSizeBytes);
    public WpfVisibility ActiveBadgeVisibility => IsActiveDrawing ? WpfVisibility.Visible : WpfVisibility.Collapsed;

    public string ToolTipText
    {
        get
        {
            string sourceTag = IsFromProject ? "Plant 3D Project" : "Folder / External";
            string modified = LastWriteUtc == default
                ? string.Empty
                : $" | Modified: {LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            return $"{FullPath}\n{sourceTag} | {FormattedSize}{modified}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class XrefCheckItem : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public bool IsLoaded { get; set; } = true;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public string DisplayLabel => $"{Name} ({Status})";
    public string StatusSuffix => string.IsNullOrWhiteSpace(Status) ? "" : $"({Status})";

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class LinkedModelRowItem
{
    public required DwgLinkEntry Entry { get; init; }
    public required DwgChangeCheckResult CheckResult { get; init; }
    public bool TargetFileExists { get; init; }
    public string TargetOutputPath => Entry.TargetOutputPath;
    public string DisplayTargetName { get; init; } = string.Empty;
    public string SourceSummary { get; init; } = string.Empty;
    public string SourceToolTip { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public Brush StatusBrush { get; init; } = Brushes.Gray;
    public FontWeight StatusFontWeight { get; init; } = FontWeights.Normal;
    public string LastExportDisplay { get; init; } = string.Empty;
}

public sealed class TrackedSourceFileRowItem
{
    public string RoleLabel { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public Brush StatusBrush { get; init; } = Brushes.Gray;
    public FontWeight StatusFontWeight { get; init; } = FontWeights.Normal;
    public string RecordedTimeDisplay { get; init; } = string.Empty;
    public string CurrentTimeDisplay { get; init; } = string.Empty;
}

public partial class ExportDialog : Window
{
    private static readonly SolidColorBrush RowNormalBrush = Brushes.White;
    private static readonly SolidColorBrush RowFocusedBrush = CreateFrozenBrush(0xDC, 0xEB, 0xFA);
    private static readonly SolidColorBrush TabActiveBgBrush = CreateFrozenBrush(0xEC, 0xEC, 0xEC);
    private static readonly SolidColorBrush TabInactiveBgBrush = CreateFrozenBrush(0xD8, 0xD8, 0xD8);
    private static readonly SolidColorBrush TabActiveBorderBrush = CreateFrozenBrush(0x9D, 0x9D, 0x9D);
    private static readonly SolidColorBrush TabInactiveBorderBrush = CreateFrozenBrush(0xA6, 0xA6, 0xA6);
    private static readonly SolidColorBrush TabActiveFgBrush = CreateFrozenBrush(0x1A, 0x1A, 0x1A);
    private static readonly SolidColorBrush TabInactiveFgBrush = CreateFrozenBrush(0x33, 0x33, 0x33);
    private static readonly SolidColorBrush StatusUpToDateBrush = CreateFrozenBrush(0x1E, 0x7E, 0x34);
    private static readonly SolidColorBrush StatusModifiedBrush = CreateFrozenBrush(0xB4, 0x53, 0x09);
    private static readonly SolidColorBrush StatusMissingBrush = CreateFrozenBrush(0x6B, 0x72, 0x80);
    private static readonly Geometry ChevronUpData = Geometry.Parse("M 1,6 L 4.5,2.5 L 8,6 M 1,10 L 4.5,6.5 L 8,10");
    private static readonly Geometry ChevronDownData = Geometry.Parse("M 1,2.5 L 4.5,6 L 8,2.5 M 1,6.5 L 4.5,10 L 8,6.5");
    private static readonly Geometry CatExpandedArrowData = Geometry.Parse("M 0,1 L 7,1 L 3.5,5.5 Z");
    private static readonly Geometry CatCollapsedArrowData = Geometry.Parse("M 1.5,0 L 6,3.5 L 1.5,7 Z");

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Dictionary<string, (string Title, string Description)> PropertyHelpMap = new(StringComparer.Ordinal)
    {
        ["ViewerTitle"] = ("Viewer Title",
            "Title shown in the Plant3DViewer desktop window or HTML 3D Viewer browser tab and top header bar."),
        ["OutputPath"] = ("Output Path",
            "Destination file or folder path (local or shared network folder). Extension updates automatically between .p3dview, .html, folder, and .p3dweb when changing Packaging Mode."),
        ["EncryptionPassword"] = ("Encryption Password",
            "Optional AES-256-GCM password (PBKDF2-HMAC-SHA256) to encrypt the .p3dview model and review data. Leave blank for fast unencrypted binary packaging."),
        ["OpenAfterExport"] = ("Open After Export",
            "Automatically launches Plant3DViewer.exe for .p3dview models (never a web browser), or opens exported .html files in your default browser."),
        ["LinkToSourceDwg"] = ("Link to Source DWG",
            "Embeds read-only Master DWG and attached XREF timestamps into the exported model and registers it under Linked Models / Refresh so future CAD changes can be refreshed while preserving WorldOriginCad, 3D Pins, Viewpoints, Redlines, and Appended packages."),
        ["TessellationQuality"] = ("Tessellation Quality",
            "Controls BRep/SubDMesh chord tolerance and cylinder segment density. Balanced is recommended for most Plant 3D models; Ultra-Light maximizes speed on mega-plants."),
        ["GpuInstancing"] = ("GPU Instancing",
            "Deduplicates identical pipes, elbows, flanges, valves, and structural parts into shared GPU prototypes to cut file size and draw calls dramatically."),
        ["IncludeInsulation"] = ("Insulation Jacket",
            "Exports pipe and fitting insulation geometry (pipes, elbows, tees, reducers) with interactive Off / Translucent / Solid Cladding modes in the viewer."),
        ["IncludeFasteners"] = ("Fasteners",
            "Includes bolts, gaskets, and weld markers. Usually left off on large models to keep file size compact and navigation smooth."),
        ["IncludeGenericProxy"] = ("3D Solids & Proxies",
            "Includes standard AutoCAD 3D Solids, SubDMeshes, and Advance Steel / Revit proxy objects alongside Plant 3D piping and equipment."),
        ["DrawingUnits"] = ("Detected Units",
            "Drawing coordinate units detected from the AutoCAD database (INSUNITS). Coordinates are automatically recentered for sub-millimeter precision."),
        ["SelectedObjects"] = ("Selected Objects",
            "Number of pre-selected or picked CAD objects. Click Pick... to select specific lines, equipment, or structures in the AutoCAD viewport."),
        ["ExportScope"] = ("Export Scope",
            "Full Drawing exports all visible 3D objects in ModelSpace. Current Selection Only exports picked entities. Project / Multi-DWG Files (Navisworks Mode) federates multiple .dwg files in parallel in the background without XREF Attach."),
        ["ProjectMultiDwg"] = ("Project / Multi-DWG Federation (Navisworks Mode)",
            "Select multiple Plant 3D project or folder .dwg files to combine into one unified 3D model without attaching XREFs or opening drawings in AutoCAD. Runs 100% read-only in isolated background workers so AutoCAD never freezes."),
        ["IncludeXrefsInMultiDwg"] = ("Include XREFs Inside Selected DWGs",
            "Off by default for maximum speed and zero duplicate geometry. When enabled, nested XREFs inside each selected DWG are also extracted while automatically skipping cross-XREFs whose full path is already selected directly."),
        ["Xrefs"] = ("External References (XREFs)",
            "Include nested attached XREFs (piping, equipment, Advance Steel, civil) in the export. Uncheck individual XREFs to exclude them."),
        ["DesktopPackage"] = ("Offline Secure Desktop Model (.p3dview)",
            "Recommended air-gapped binary package for Plant3DViewer.exe with optional AES-256-GCM encryption, zero-dialog Ctrl+S save, and 10 ms shared-folder review Sync."),
        ["SingleHtml"] = ("Single Standalone HTML (.html)",
            "Bundles the entire offline WebGL2 viewer and compressed P3DW binary geometry into one self-contained .html file (recommended up to ~50k parts)."),
        ["ChunkedFolder"] = ("Chunked Offline Project Folder",
            "Creates an offline folder with index.html and progressive chunk_*.js payloads for ultra-large plants (50k – 200k+ parts), plus a .p3dweb area copy."),
        ["AreaPackage"] = ("Appendable Area Package (.p3dweb)",
            "Exports a compact binary .p3dweb package that can be drag-and-dropped into Plant3DViewer.exe or any HTML 3D Viewer to append multiple disciplines aligned by CAD World Origin.")
    };

    private readonly Document? _doc;
    private readonly string _dwgName;
    private readonly string _unitShortName;
    private readonly List<ProjectDwgCheckItem> _allProjectDwgs = new();
    private ObjectId[]? _selectedIds;
    private bool _isInitializing = true;
    private bool _isExporting;
    private bool _projectDwgsDiscovered;
    private string? _discoveredProjectName;
    private bool _isProjectSourcePlant3d;
    private CancellationTokenSource? _refreshCts;
    private Border? _highlightedPropLabel;

    private sealed class DirectProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    public ObservableCollection<XrefCheckItem> XrefItems { get; } = new();
    public ObservableCollection<ProjectDwgCheckItem> FilteredProjectDwgs { get; } = new();
    public ObservableCollection<LinkedModelRowItem> LinkedModelItems { get; } = new();
    public ObservableCollection<TrackedSourceFileRowItem> TrackedSourceItems { get; } = new();

    public ExportDialog(
        Document? doc,
        ObjectId[]? initialSelection,
        OutputMode initialMode = OutputMode.DesktopPackage,
        bool openLinkedTab = false)
    {
        InitializeComponent();
        _doc = doc;
        _selectedIds = initialSelection;

        LvLinkedModels.ItemsSource = LinkedModelItems;
        LvSourceFiles.ItemsSource = TrackedSourceItems;
        ListProjectDwgs.ItemsSource = FilteredProjectDwgs;

        if (_doc != null)
        {
            var (unit, _) = DrawingTraverser.DetectDrawingUnits(_doc.Database);
            _unitShortName = CoordinateConverter.GetUnitShortName(unit);
            _dwgName = Path.GetFileName(_doc.Name);
            if (string.IsNullOrWhiteSpace(_dwgName)) _dwgName = "Drawing1.dwg";

            string stem = Path.GetFileNameWithoutExtension(_doc.Name);
            if (string.IsNullOrWhiteSpace(stem)) stem = "Plant3D_Model";

            TxtModelTitle.Text = stem;
            TxtRootDrawingName.Text = _dwgName;
            TxtPropUnits.Text = $"{_unitShortName} ({unit})";

            string dwgDir = Path.GetDirectoryName(_doc.Name) ?? "";
            if (string.IsNullOrWhiteSpace(dwgDir) || !Directory.Exists(dwgDir))
                dwgDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            bool hasInitialSel = initialSelection != null && initialSelection.Length > 0;
            CmbScope.SelectedIndex = hasInitialSel ? 1 : 0;
            CbLinkToSourceDwg.IsChecked = !hasInitialSel;

            CmbQuality.SelectedIndex = 1;

            int modeIndex = initialMode switch
            {
                OutputMode.DesktopPackage => 0,
                OutputMode.SingleHtml => 1,
                OutputMode.ChunkedFolder => 2,
                OutputMode.AreaPackage => 3,
                _ => 0
            };
            ListOutputModes.SelectedIndex = modeIndex;

            TxtOutputPath.Text = initialMode switch
            {
                OutputMode.DesktopPackage => Path.Combine(dwgDir, stem + "_3DViewer.p3dview"),
                OutputMode.SingleHtml => Path.Combine(dwgDir, stem + "_3DViewer.html"),
                OutputMode.ChunkedFolder => Path.Combine(dwgDir, stem + "_3DViewer"),
                OutputMode.AreaPackage => Path.Combine(dwgDir, stem + "_3DViewer.p3dweb"),
                _ => Path.Combine(dwgDir, stem + "_3DViewer.p3dview")
            };

            List<DetectedXrefInfo> xrefs;
            using (_doc.LockDocument())
            {
                xrefs = DrawingTraverser.GetAttachedXrefs(_doc.Database);
            }
            foreach (var x in xrefs)
            {
                XrefItems.Add(new XrefCheckItem
                {
                    Name = x.Name,
                    Status = x.Status,
                    IsLoaded = x.IsLoaded,
                    IsSelected = x.IsLoaded
                });
            }
            ItemsXrefs.ItemsSource = XrefItems;
            TxtNoXrefs.Visibility = XrefItems.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            bool hasLoadedXrefs = XrefItems.Any(x => x.IsLoaded);
            BtnXrefsAll.IsEnabled = hasLoadedXrefs;
            BtnXrefsNone.IsEnabled = hasLoadedXrefs;
        }
        else
        {
            _unitShortName = "-";
            _dwgName = "None";
            CbiScopeFullDrawing.IsEnabled = false;
            CbiScopeSelectionOnly.IsEnabled = false;
            CmbScope.SelectedIndex = 2; // Project / Multi-DWG Files
            CmbQuality.SelectedIndex = 1;
            ListOutputModes.SelectedIndex = 0;
            CbLinkToSourceDwg.IsChecked = true;
            TxtRootDrawingName.Text = "(No active drawing)";
            TxtPropUnits.Text = "Auto-detected per DWG";
            TxtNoXrefs.Visibility = WpfVisibility.Visible;
            BtnXrefsAll.IsEnabled = false;
            BtnXrefsNone.IsEnabled = false;

            string defaultTitle = PlantProjectDwgDiscoverer.TryGetActiveProjectName() ?? "Plant3D_Federated";
            TxtModelTitle.Text = defaultTitle;
            string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string safeStem = SanitizeStemForFilename(defaultTitle);
            TxtOutputPath.Text = Path.Combine(docsDir, safeStem + "_3DViewer.p3dview");
        }

        _isInitializing = false;

        ApplyScopeViewState();
        UpdateDrawingContextSummary();
        UpdateModeSummaryAndHelp(GetSelectedOutputMode());
        ReloadLinkedModels();
        SelectTab(openLinkedTab || _doc == null);
    }

    private void UpdateExportButtonCaption(OutputMode mode)
    {
        if (BtnExport == null) return;
        BtnExport.Content = mode switch
        {
            OutputMode.DesktopPackage => "Export .p3dview",
            OutputMode.ChunkedFolder => "Export Folder",
            OutputMode.AreaPackage => "Export .p3dweb",
            _ => "Export 3D HTML"
        };
    }

    private OutputMode GetSelectedOutputMode()
    {
        if (ListOutputModes?.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "DesktopPackage" => OutputMode.DesktopPackage,
                "SingleHtml" => OutputMode.SingleHtml,
                "ChunkedFolder" => OutputMode.ChunkedFolder,
                "AreaPackage" => OutputMode.AreaPackage,
                _ => OutputMode.DesktopPackage
            };
        }
        return OutputMode.DesktopPackage;
    }

    private ExportScope GetSelectedScope()
    {
        if (CmbScope?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "SelectionOnly" => ExportScope.SelectionOnly,
                "ProjectMultiDwg" => ExportScope.ProjectMultiDwg,
                _ => ExportScope.FullDrawing
            };
        }

        return CmbScope?.SelectedIndex switch
        {
            1 => ExportScope.SelectionOnly,
            2 => ExportScope.ProjectMultiDwg,
            _ => ExportScope.FullDrawing
        };
    }

    private bool CanExportCurrentScope()
    {
        return !_isExporting && (_doc != null || GetSelectedScope() == ExportScope.ProjectMultiDwg);
    }

    private string? GetActiveDocumentPath()
    {
        if (_doc == null)
            return null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_doc.Name) && Path.IsPathRooted(_doc.Name))
                return Path.GetFullPath(_doc.Name);
            string? dbFile = _doc.Database?.Filename;
            if (!string.IsNullOrWhiteSpace(dbFile) && Path.IsPathRooted(dbFile))
                return Path.GetFullPath(dbFile);
        }
        catch { /* ignore */ }
        return null;
    }

    private static string SanitizeStemForFilename(string raw)
    {
        string stem = string.IsNullOrWhiteSpace(raw) ? "Plant3D_Model" : raw.Trim();
        foreach (char inv in Path.GetInvalidFileNameChars())
            stem = stem.Replace(inv, '_');
        return string.IsNullOrWhiteSpace(stem) ? "Plant3D_Model" : stem;
    }

    private QualityPreset GetSelectedQuality()
    {
        return CmbQuality?.SelectedIndex switch
        {
            0 => QualityPreset.UltraLight,
            2 => QualityPreset.HighDetail,
            _ => QualityPreset.Balanced
        };
    }

    private void UpdateDrawingContextSummary()
    {
        ExportScope scope = GetSelectedScope();
        if (scope == ExportScope.ProjectMultiDwg)
        {
            int selectedDwgs = _allProjectDwgs.Count(d => d.IsSelected);
            int totalDwgs = _allProjectDwgs.Count;
            string projectLabel = _isProjectSourcePlant3d && !string.IsNullOrWhiteSpace(_discoveredProjectName)
                ? $"Project: {_discoveredProjectName}"
                : (_doc != null ? $"Active: {_dwgName}" : "Multi-DWG Federation");

            TxtDrawingInfo.Text = $"{projectLabel} | Navisworks Mode | Selected: {selectedDwgs} of {totalDwgs} DWGs";
            TxtPropSelection.Text = $"{selectedDwgs} of {totalDwgs} DWG(s) selected";
            return;
        }

        if (_doc == null)
        {
            TxtDrawingInfo.Text = "No active drawing open | Select Project / Multi-DWG Files or Linked Models Refresh";
            TxtRootDrawingMeta.Text = "  (Open a drawing to export)";
            TxtPropSelection.Text = "No active drawing";
            return;
        }

        int selCount = _selectedIds?.Length ?? 0;
        bool isSelScope = scope == ExportScope.SelectionOnly;
        TxtDrawingInfo.Text = $"Drawing: {_dwgName} | Units: {_unitShortName} | Attached XREFs: {XrefItems.Count} | Pre-selected: {selCount:N0}";
        TxtRootDrawingMeta.Text = isSelScope
            ? $"  (Selection: {selCount:N0} objects)"
            : "  (Full ModelSpace)";
        TxtPropSelection.Text = selCount > 0
            ? $"{selCount:N0} object(s)" + (isSelScope ? " [Active]" : " [Full Drawing active]")
            : (isSelScope ? "0 objects (Click Pick...)" : "0 objects (Full Drawing)");
    }

    private void SetContextualHelp(string key)
    {
        if (TxtHelpTitle == null || TxtHelpDescription == null) return;
        if (PropertyHelpMap.TryGetValue(key, out var entry))
        {
            TxtHelpTitle.Text = entry.Title;
            TxtHelpDescription.Text = entry.Description;
        }
    }

    private void UpdateModeSummaryAndHelp(OutputMode mode)
    {
        if (TxtActiveModeSummary == null) return;

        bool isDesktop = mode == OutputMode.DesktopPackage;
        if (RowEncryptionPassword != null)
        {
            RowEncryptionPassword.Visibility = isDesktop ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            if (!isDesktop && _highlightedPropLabel == LblEncryptionPassword && LblEncryptionPassword != null)
            {
                LblEncryptionPassword.Background = RowNormalBrush;
                _highlightedPropLabel = null;
            }
        }

        switch (mode)
        {
            case OutputMode.DesktopPackage:
                TxtActiveModeSummary.Text = "Offline Secure Desktop Model (.p3dview)";
                if (CbOpenAfterExport != null) CbOpenAfterExport.IsEnabled = true;
                if (TxtOpenAfterExportLabel != null) TxtOpenAfterExportLabel.Text = "Launch in Plant3DViewer.exe";
                SetContextualHelp("DesktopPackage");
                break;
            case OutputMode.ChunkedFolder:
                TxtActiveModeSummary.Text = "Chunked Offline Project Folder";
                if (CbOpenAfterExport != null) CbOpenAfterExport.IsEnabled = true;
                if (TxtOpenAfterExportLabel != null) TxtOpenAfterExportLabel.Text = "Launch in default browser";
                SetContextualHelp("ChunkedFolder");
                break;
            case OutputMode.AreaPackage:
                TxtActiveModeSummary.Text = "Appendable Area Package (.p3dweb)";
                if (CbOpenAfterExport != null) CbOpenAfterExport.IsEnabled = false;
                if (TxtOpenAfterExportLabel != null) TxtOpenAfterExportLabel.Text = "Launch in default browser";
                SetContextualHelp("AreaPackage");
                break;
            default:
                TxtActiveModeSummary.Text = "Single Standalone HTML (.html)";
                if (CbOpenAfterExport != null) CbOpenAfterExport.IsEnabled = true;
                if (TxtOpenAfterExportLabel != null) TxtOpenAfterExportLabel.Text = "Launch in default browser";
                SetContextualHelp("SingleHtml");
                break;
        }
        UpdateExportButtonCaption(mode);
    }

    private void HighlightPropertyLabel(string propKey)
    {
        if (_highlightedPropLabel != null)
            _highlightedPropLabel.Background = RowNormalBrush;

        Border? target = propKey switch
        {
            "ViewerTitle" => LblViewerTitle,
            "OutputPath" => LblOutputPath,
            "EncryptionPassword" => LblEncryptionPassword,
            "OpenAfterExport" => LblOpenAfterExport,
            "LinkToSourceDwg" => LblLinkToSourceDwg,
            "TessellationQuality" => LblTessellationQuality,
            "GpuInstancing" => LblGpuInstancing,
            "IncludeInsulation" => LblIncludeInsulation,
            "IncludeFasteners" => LblIncludeFasteners,
            "IncludeGenericProxy" => LblIncludeGenericProxy,
            "DrawingUnits" => LblDrawingUnits,
            "SelectedObjects" => LblSelectedObjects,
            _ => null
        };

        if (target != null)
        {
            target.Background = RowFocusedBrush;
            _highlightedPropLabel = target;
        }
    }

    private void PwdExportPassword_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (TxtPasswordHint != null && PwdExportPassword != null)
        {
            TxtPasswordHint.Visibility = string.IsNullOrEmpty(PwdExportPassword.Password)
                ? WpfVisibility.Visible
                : WpfVisibility.Collapsed;
        }
    }

    private void PropRow_Activated(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
        {
            HighlightPropertyLabel(key);
            SetContextualHelp(key);
        }
    }

    private void OnDrawingNodeClicked(object sender, RoutedEventArgs e) => SetContextualHelp("ExportScope");
    private void OnScopeControlFocused(object sender, RoutedEventArgs e) => SetContextualHelp("ExportScope");
    private void OnXrefControlFocused(object sender, RoutedEventArgs e) => SetContextualHelp("Xrefs");
    private void OnMultiDwgControlFocused(object sender, RoutedEventArgs e) => SetContextualHelp("ProjectMultiDwg");
    private void OnMultiDwgXrefOptionFocused(object sender, RoutedEventArgs e) => SetContextualHelp("IncludeXrefsInMultiDwg");

    private void CategoryHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        (UIElement? panel, System.Windows.Shapes.Path? arrow) = tag switch
        {
            "CatGeneral" => (PanelCatGeneral, ArrowCatGeneral),
            "CatGeometry" => (PanelCatGeometry, ArrowCatGeometry),
            "CatFilters" => (PanelCatFilters, ArrowCatFilters),
            "CatDrawingInfo" => (PanelCatDrawingInfo, ArrowCatDrawingInfo),
            _ => (null, null)
        };
        if (panel == null || arrow == null) return;

        bool collapsing = panel.Visibility == WpfVisibility.Visible;
        panel.Visibility = collapsing ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        arrow.Data = collapsing ? CatCollapsedArrowData : CatExpandedArrowData;
    }

    private void BtnToggleXrefPane_Click(object sender, RoutedEventArgs e)
    {
        bool collapsing = BodyXrefPane.Visibility == WpfVisibility.Visible;
        BodyXrefPane.Visibility = collapsing ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        RowLeftTopPane.Height = collapsing ? GridLength.Auto : new GridLength(56, GridUnitType.Star);
        IconChevronXref.Data = collapsing ? ChevronDownData : ChevronUpData;
        UpdateLeftSplitterState();
    }

    private void BtnToggleModePane_Click(object sender, RoutedEventArgs e)
    {
        bool collapsing = BodyModePane.Visibility == WpfVisibility.Visible;
        BodyModePane.Visibility = collapsing ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        RowLeftBottomPane.Height = collapsing ? GridLength.Auto : new GridLength(44, GridUnitType.Star);
        IconChevronMode.Data = collapsing ? ChevronDownData : ChevronUpData;
        UpdateLeftSplitterState();
    }

    private void UpdateLeftSplitterState()
    {
        if (SplitterLeftPanes != null)
        {
            SplitterLeftPanes.IsEnabled =
                BodyXrefPane.Visibility == WpfVisibility.Visible &&
                BodyModePane.Visibility == WpfVisibility.Visible;
        }
    }

    private void BtnTogglePropsPane_Click(object sender, RoutedEventArgs e)
    {
        bool collapsing = BodyPropsPane.Visibility == WpfVisibility.Visible;
        BodyPropsPane.Visibility = collapsing ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        BorderPropsPane.VerticalAlignment = collapsing ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        IconChevronProps.Data = collapsing ? ChevronDownData : ChevronUpData;
    }

    private void BtnResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        CmbQuality.SelectedIndex = 1; // Balanced
        CbEnableInstancing.IsChecked = true;
        CbIncludeInsulation.IsChecked = true;
        CbIncludeFasteners.IsChecked = false;
        CbIncludeGenericProxy.IsChecked = true;
        CbOpenAfterExport.IsChecked = true;
        ExportScope scope = GetSelectedScope();
        CbLinkToSourceDwg.IsChecked = scope is ExportScope.FullDrawing or ExportScope.ProjectMultiDwg;
        if (CbIncludeXrefsInMultiDwg != null)
            CbIncludeXrefsInMultiDwg.IsChecked = false;
        TxtProgressStatus.Text = "Restored recommended Balanced quality and default object filters.";
    }

    private void BtnXrefsAll_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedScope() == ExportScope.ProjectMultiDwg)
        {
            foreach (ProjectDwgCheckItem item in FilteredProjectDwgs)
                item.IsSelected = true;
            UpdateMultiDwgSummary();
            SetContextualHelp("ProjectMultiDwg");
            return;
        }

        CbIncludeXrefs.IsChecked = true;
        foreach (var item in XrefItems)
        {
            if (item.IsLoaded) item.IsSelected = true;
        }
        SetContextualHelp("Xrefs");
    }

    private void BtnXrefsNone_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedScope() == ExportScope.ProjectMultiDwg)
        {
            foreach (ProjectDwgCheckItem item in FilteredProjectDwgs)
                item.IsSelected = false;
            UpdateMultiDwgSummary();
            SetContextualHelp("ProjectMultiDwg");
            return;
        }

        foreach (var item in XrefItems)
        {
            if (item.IsLoaded) item.IsSelected = false;
        }
        SetContextualHelp("Xrefs");
    }

    private void CmbScope_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        ExportScope scope = GetSelectedScope();
        if (CbLinkToSourceDwg != null)
            CbLinkToSourceDwg.IsChecked = scope is ExportScope.FullDrawing or ExportScope.ProjectMultiDwg;
        ApplyScopeViewState();
        UpdateDrawingContextSummary();
        SetContextualHelp(scope == ExportScope.ProjectMultiDwg ? "ProjectMultiDwg" : "ExportScope");
    }

    private void ApplyScopeViewState()
    {
        ExportScope scope = GetSelectedScope();
        bool isMulti = scope == ExportScope.ProjectMultiDwg;

        if (TxtSourcePaneHeader != null)
            TxtSourcePaneHeader.Text = isMulti ? "Project / Multi-DWG Files" : "Drawing & Attached XREFs";

        if (PanelSingleDwgView != null)
            PanelSingleDwgView.Visibility = isMulti ? WpfVisibility.Collapsed : WpfVisibility.Visible;

        if (PanelMultiDwgView != null)
            PanelMultiDwgView.Visibility = isMulti ? WpfVisibility.Visible : WpfVisibility.Collapsed;

        if (BtnPickSelection != null)
            BtnPickSelection.Visibility = isMulti || _doc == null ? WpfVisibility.Collapsed : WpfVisibility.Visible;

        if (BtnPropPickSelection != null)
            BtnPropPickSelection.Visibility = isMulti || _doc == null ? WpfVisibility.Collapsed : WpfVisibility.Visible;

        if (isMulti)
        {
            EnsureProjectDwgsDiscovered();
            if (BtnXrefsAll != null)
            {
                BtnXrefsAll.ToolTip = "Select all visible DWGs in checklist";
                BtnXrefsAll.IsEnabled = FilteredProjectDwgs.Count > 0;
            }
            if (BtnXrefsNone != null)
            {
                BtnXrefsNone.ToolTip = "Deselect all visible DWGs in checklist";
                BtnXrefsNone.IsEnabled = FilteredProjectDwgs.Count > 0;
            }
            UpdateMultiDwgSummary();
        }
        else
        {
            bool xrefsEnabled = CbIncludeXrefs?.IsChecked == true;
            bool hasLoadedXrefs = XrefItems.Any(x => x.IsLoaded);
            if (BtnXrefsAll != null)
            {
                BtnXrefsAll.ToolTip = "Select all loaded XREFs";
                BtnXrefsAll.IsEnabled = xrefsEnabled && hasLoadedXrefs;
            }
            if (BtnXrefsNone != null)
            {
                BtnXrefsNone.ToolTip = "Deselect all XREFs";
                BtnXrefsNone.IsEnabled = xrefsEnabled && hasLoadedXrefs;
            }
        }

        if (BtnExport != null && LinkedModelsGrid?.Visibility != WpfVisibility.Visible)
        {
            BtnExport.IsEnabled = CanExportCurrentScope();
            BtnExport.IsDefault = CanExportCurrentScope();
        }
    }

    private void EnsureProjectDwgsDiscovered()
    {
        if (_projectDwgsDiscovered)
            return;

        _projectDwgsDiscovered = true;
        string? activePath = GetActiveDocumentPath();

        List<DiscoveredProjectDwg> discovered = PlantProjectDwgDiscoverer.DiscoverProjectDwgs(
            activePath,
            out _discoveredProjectName,
            out _isProjectSourcePlant3d);

        _allProjectDwgs.Clear();
        foreach (DiscoveredProjectDwg dwg in discovered)
        {
            AddProjectDwgItemInternal(dwg, preCheck: dwg.IsActiveDrawing);
        }

        ApplyMultiDwgFilter();
        UpdateMultiDwgSummary();
    }

    private bool AddProjectDwgItemInternal(DiscoveredProjectDwg dwg, bool preCheck)
    {
        string normNew = DrawingTraverser.NormalizePathKey(dwg.FullPath);
        foreach (ProjectDwgCheckItem existing in _allProjectDwgs)
        {
            if (string.Equals(DrawingTraverser.NormalizePathKey(existing.FullPath), normNew, StringComparison.OrdinalIgnoreCase))
            {
                if (preCheck)
                    existing.IsSelected = true;
                return false;
            }
        }

        var item = new ProjectDwgCheckItem
        {
            FullPath = dwg.FullPath,
            RelativeDisplayPath = dwg.RelativeDisplayPath,
            FileName = dwg.FileName,
            FolderGroup = dwg.FolderGroup,
            FileSizeBytes = dwg.FileSizeBytes,
            LastWriteUtc = dwg.LastWriteUtc,
            IsActiveDrawing = dwg.IsActiveDrawing,
            IsFromProject = dwg.IsFromProject,
            IsSelected = preCheck
        };
        item.PropertyChanged += OnProjectDwgItemPropertyChanged;
        _allProjectDwgs.Add(item);
        return true;
    }

    private void OnProjectDwgItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectDwgCheckItem.IsSelected))
        {
            UpdateMultiDwgSummary();
        }
    }

    private void TxtMultiDwgFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyMultiDwgFilter();
    }

    private void ApplyMultiDwgFilter()
    {
        string query = TxtMultiDwgFilter?.Text?.Trim() ?? string.Empty;
        if (TxtMultiDwgFilterHint != null)
            TxtMultiDwgFilterHint.Visibility = string.IsNullOrEmpty(query) ? WpfVisibility.Visible : WpfVisibility.Collapsed;

        FilteredProjectDwgs.Clear();
        foreach (ProjectDwgCheckItem item in _allProjectDwgs)
        {
            if (string.IsNullOrEmpty(query) ||
                item.RelativeDisplayPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredProjectDwgs.Add(item);
            }
        }

        if (TxtNoProjectDwgs != null)
        {
            TxtNoProjectDwgs.Visibility = FilteredProjectDwgs.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            TxtNoProjectDwgs.Text = _allProjectDwgs.Count == 0
                ? "No .dwg files discovered. Click '+ Add DWG...' or '+ Folder...' to select drawings."
                : "No DWGs match the current filter.";
        }

        if (GetSelectedScope() == ExportScope.ProjectMultiDwg)
        {
            bool anyVisible = FilteredProjectDwgs.Count > 0;
            if (BtnXrefsAll != null) BtnXrefsAll.IsEnabled = anyVisible;
            if (BtnXrefsNone != null) BtnXrefsNone.IsEnabled = anyVisible;
        }
    }

    private void UpdateMultiDwgSummary()
    {
        int selectedCount = 0;
        long selectedBytes = 0;
        foreach (ProjectDwgCheckItem item in _allProjectDwgs)
        {
            if (item.IsSelected)
            {
                selectedCount++;
                selectedBytes += Math.Max(0L, item.FileSizeBytes);
            }
        }

        string sizeText = selectedBytes >= 1024L * 1024L
            ? $"{selectedBytes / (1024.0 * 1024.0):F1} MB"
            : (selectedBytes == 0 ? "0.0 MB" : $"{selectedBytes / 1024.0:F0} KB");

        if (TxtMultiDwgSummary != null)
        {
            TxtMultiDwgSummary.Text =
                $"Selected: {selectedCount} of {_allProjectDwgs.Count} DWGs ({sizeText}) — extracts in background without attaching XREFs";
        }

        if (GetSelectedScope() == ExportScope.ProjectMultiDwg)
        {
            UpdateDrawingContextSummary();
        }
    }

    private void BtnAddProjectDwgs_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        var ofd = new OpenFileDialog
        {
            Title = "Add DWG File(s) to Project / Multi-DWG Federation",
            Filter = "AutoCAD Drawing (*.dwg)|*.dwg",
            Multiselect = true,
            CheckFileExists = true
        };

        string? activePath = GetActiveDocumentPath();
        if (!string.IsNullOrWhiteSpace(activePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(activePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    ofd.InitialDirectory = dir;
            }
            catch { /* ignore */ }
        }

        if (ofd.ShowDialog(this) != true || ofd.FileNames == null || ofd.FileNames.Length == 0)
            return;

        int added = 0;
        foreach (string file in ofd.FileNames)
        {
            DiscoveredProjectDwg? discovered = PlantProjectDwgDiscoverer.CreateFromFilePath(file, activePath);
            if (discovered != null && AddProjectDwgItemInternal(discovered, preCheck: true))
                added++;
        }

        ApplyMultiDwgFilter();
        UpdateMultiDwgSummary();
        TxtProgressStatus.Text = added > 0
            ? $"Added {added} DWG file{(added == 1 ? "" : "s")} to Multi-DWG checklist."
            : "Selected DWG file(s) checked in checklist.";
    }

    private void BtnAddProjectFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        var ofd = new OpenFolderDialog
        {
            Title = "Select Folder to Scan for .dwg Files (Read-Only)"
        };

        string? activePath = GetActiveDocumentPath();
        if (!string.IsNullOrWhiteSpace(activePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(activePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    ofd.InitialDirectory = dir;
            }
            catch { /* ignore */ }
        }

        if (ofd.ShowDialog(this) != true || string.IsNullOrWhiteSpace(ofd.FolderName))
            return;

        List<DiscoveredProjectDwg> scanned = PlantProjectDwgDiscoverer.DiscoverFromFolder(ofd.FolderName, activePath);
        if (scanned.Count == 0)
        {
            MessageBox.Show(this,
                $"No .dwg files were found in:\n{ofd.FolderName}",
                "No DWG Files Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        int added = 0;
        foreach (DiscoveredProjectDwg dwg in scanned)
        {
            if (AddProjectDwgItemInternal(dwg, preCheck: true))
                added++;
        }

        ApplyMultiDwgFilter();
        UpdateMultiDwgSummary();
        TxtProgressStatus.Text = added > 0
            ? $"Added {added} DWG file{(added == 1 ? "" : "s")} from '{Path.GetFileName(ofd.FolderName)}'."
            : $"All {scanned.Count} DWG file(s) from '{Path.GetFileName(ofd.FolderName)}' were already listed and are checked.";
    }

    private void CmbQuality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        SetContextualHelp("TessellationQuality");
    }

    private void CbIncludeXrefs_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = CbIncludeXrefs.IsChecked == true;
        bool hasLoaded = XrefItems.Any(x => x.IsLoaded);
        if (BorderXrefList != null) BorderXrefList.IsEnabled = enabled;
        if (BtnXrefsAll != null) BtnXrefsAll.IsEnabled = enabled && hasLoaded;
        if (BtnXrefsNone != null) BtnXrefsNone.IsEnabled = enabled && hasLoaded;
        SetContextualHelp("Xrefs");
    }

    private static string StripKnownViewerExtension(string path)
    {
        if (path.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase))
            return path[..^8];
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            return path[..^5];
        if (path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            return path[..^4];
        if (path.EndsWith(".p3dweb", StringComparison.OrdinalIgnoreCase))
            return path[..^7];
        return path;
    }

    private void ListOutputModes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isExporting || TxtOutputPath == null) return;
        OutputMode mode = GetSelectedOutputMode();
        UpdateModeSummaryAndHelp(mode);

        string cur = TxtOutputPath.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(cur)) return;

        bool endsWithSep = cur.EndsWith(Path.DirectorySeparatorChar) || cur.EndsWith(Path.AltDirectorySeparatorChar);
        if (endsWithSep || cur.EndsWith(':'))
        {
            if (mode == OutputMode.ChunkedFolder) return;
            string dirBase = cur.EndsWith(':') ? cur + Path.DirectorySeparatorChar : cur;
            string stem = TxtModelTitle?.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(stem)) stem = "Plant3D_Model";
            foreach (char inv in Path.GetInvalidFileNameChars())
                stem = stem.Replace(inv, '_');
            string suffix = mode switch
            {
                OutputMode.DesktopPackage => "_3DViewer.p3dview",
                OutputMode.AreaPackage => "_3DViewer.p3dweb",
                _ => "_3DViewer.html"
            };
            TxtOutputPath.Text = Path.Combine(dirBase, stem + suffix);
            return;
        }

        string stemPath = StripKnownViewerExtension(cur);
        TxtOutputPath.Text = mode switch
        {
            OutputMode.DesktopPackage => stemPath + ".p3dview",
            OutputMode.ChunkedFolder => stemPath,
            OutputMode.AreaPackage => stemPath + ".p3dweb",
            _ => stemPath + ".html"
        };
    }

    private void BtnPickSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting || _doc == null) return;
        Editor ed = _doc.Editor;
        using (EditorUserInteraction userInteraction = ed.StartUserInteraction(this))
        {
            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\nSelect Plant 3D / 3D CAD objects to export: "
            };
            PromptSelectionResult psr = ed.GetSelection(pso);
            if (psr.Status == PromptStatus.OK && psr.Value != null)
            {
                _selectedIds = psr.Value.GetObjectIds();
                CmbScope.SelectedIndex = 1; // Current Selection Only
                UpdateDrawingContextSummary();
                TxtProgressStatus.Text = $"Selected {_selectedIds.Length:N0} objects in drawing.";
            }
        }
        Activate();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        OutputMode mode = GetSelectedOutputMode();
        string cleanedPath = TxtOutputPath.Text.Trim().Trim('"');

        if (mode == OutputMode.ChunkedFolder)
        {
            string folderInit = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(cleanedPath))
                {
                    if (Directory.Exists(cleanedPath))
                    {
                        folderInit = cleanedPath;
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(cleanedPath);
                        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                            folderInit = parent;
                    }
                }
            }
            catch
            {
                // Ignore malformed path text when opening browse dialog
            }

            var ofd = new OpenFolderDialog
            {
                Title = "Select Output Folder for Chunked Offline 3D Viewer",
                InitialDirectory = folderInit
            };

            if (ofd.ShowDialog(this) == true)
            {
                TxtOutputPath.Text = ofd.FolderName;
            }
            return;
        }

        string fileName = "";
        string initialDir = "";
        try
        {
            fileName = Path.GetFileName(cleanedPath);
            string? dir = Path.GetDirectoryName(cleanedPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                initialDir = dir;
        }
        catch
        {
            // Ignore malformed path text when opening browse dialog
        }

        (string title, string filter, string defaultExt) = mode switch
        {
            OutputMode.DesktopPackage => (
                "Save Offline Secure Desktop Model (.p3dview)",
                "Plant 3D Secure Desktop Model (*.p3dview)|*.p3dview",
                ".p3dview"),
            OutputMode.AreaPackage => (
                "Save Appendable Area Package (.p3dweb)",
                "Plant 3D Web Area Package (*.p3dweb)|*.p3dweb",
                ".p3dweb"),
            _ => (
                "Save Plant 3D HTML 3D Viewer",
                "HTML 3D Viewer (*.html)|*.html",
                ".html")
        };

        var sfd = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            DefaultExt = defaultExt,
            AddExtension = true,
            FileName = fileName,
            InitialDirectory = initialDir
        };

        if (sfd.ShowDialog(this) == true)
        {
            TxtOutputPath.Text = sfd.FileName;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isExporting)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void UpdateProgressAndPump(int percent, string status)
    {
        PbExport.Value = percent;
        TxtProgressStatus.Text = status;
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        ExportScope scope = GetSelectedScope();
        if (scope == ExportScope.ProjectMultiDwg)
        {
            await ExportProjectMultiDwgAsync();
            return;
        }

        if (_doc == null) return;
        if (scope == ExportScope.SelectionOnly && (_selectedIds == null || _selectedIds.Length == 0))
        {
            MessageBox.Show(this,
                "Please click 'Pick...' to select CAD objects or switch scope to 'Full Drawing (ModelSpace)'.",
                "No Objects Selected",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var selectedXrefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in XrefItems)
        {
            if (item.IsLoaded && item.IsSelected)
                selectedXrefs.Add(item.Name);
        }

        OutputMode mode = GetSelectedOutputMode();
        string exportOutputPath = TxtOutputPath.Text.Trim().Trim('"');

        string? encryptionPassword = null;
        if (mode == OutputMode.DesktopPackage && PwdExportPassword != null)
        {
            string trimmedPwd = PwdExportPassword.Password.Trim();
            if (trimmedPwd.Length > 0)
                encryptionPassword = trimmedPwd;
        }

        bool includeXrefs = CbIncludeXrefs.IsChecked == true && (XrefItems.Count == 0 || selectedXrefs.Count > 0);
        bool linkToSourceDwg = CbLinkToSourceDwg.IsChecked == true;
        var options = new ExportOptions
        {
            Scope = scope,
            Mode = mode,
            Quality = GetSelectedQuality(),
            IncludeXrefs = includeXrefs,
            SelectedXrefNames = XrefItems.Count > 0 ? selectedXrefs : null,
            EnableInstancing = CbEnableInstancing.IsChecked == true,
            IncludeInsulation = CbIncludeInsulation.IsChecked == true,
            IncludeFasteners = CbIncludeFasteners.IsChecked == true,
            IncludeGenericAndProxy = CbIncludeGenericProxy.IsChecked == true,
            ModelTitle = TxtModelTitle.Text.Trim(),
            OutputPath = exportOutputPath,
            EncryptionPassword = encryptionPassword,
            LinkToSourceDwg = linkToSourceDwg,
            OpenAfterExport = CbOpenAfterExport.IsChecked == true
        };

        SetBusyUiState(true);
        UpdateProgressAndPump(5, "Starting 3D geometry and Plant 3D DataLinks extraction...");

        try
        {
            var uiPaintSw = Stopwatch.StartNew();
            var progress = new DirectProgress<(int Percent, string Status)>(rep =>
            {
                PbExport.Value = rep.Percent;
                TxtProgressStatus.Text = rep.Status;
                if (uiPaintSw.ElapsedMilliseconds >= 35 || rep.Percent >= 85)
                {
                    Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                    uiPaintSw.Restart();
                }
            });

            bool useLayeredExport =
                scope == ExportScope.FullDrawing &&
                options.IncludeXrefs &&
                mode is OutputMode.DesktopPackage or OutputMode.SingleHtml or OutputMode.ChunkedFolder;

            RawSceneData? rawScene = null;
            LayeredExtractionResult? layeredResult = null;
            int extractedComponents;
            DwgSourceLinkMetadata? exportedSourceLink;

            using (DocumentLock docLock = _doc.LockDocument())
            {
                if (useLayeredExport)
                {
                    layeredResult = DrawingTraverser.ExtractLayeredScenes(
                        _doc, options, preselectedIds: null, reusableLayers: null,
                        shadowToOriginalPathMap: null, shadowDcfReader: null, progress, CancellationToken.None);
                    extractedComponents = layeredResult.TotalExtractedComponents;
                    exportedSourceLink = layeredResult.SourceLink;
                }
                else
                {
                    rawScene = DrawingTraverser.ExtractScene(
                        _doc, options, _selectedIds, progress, CancellationToken.None);
                    extractedComponents = rawScene.Components.Count;
                    exportedSourceLink = rawScene.SourceLink;
                }
            }

            if (extractedComponents == 0)
            {
                PbExport.Value = 0;
                TxtProgressStatus.Text = "No visible 3D geometry found in the selected scope.";
                MessageBox.Show(this,
                    "No visible 3D solids, pipes, equipment, or meshes were found to export.",
                    "Export Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string packStatus = mode == OutputMode.DesktopPackage
                ? (encryptionPassword != null
                    ? $"Compiling & encrypting {extractedComponents:N0} components (.p3dview AES-256-GCM)..."
                    : $"Compiling & packaging {extractedComponents:N0} components (.p3dview)...")
                : $"Compiling & compressing {extractedComponents:N0} components (P3DW GZip)...";
            UpdateProgressAndPump(88, packStatus);
            PbExport.IsIndeterminate = true;
            ExportResult res;
            try
            {
                res = useLayeredExport
                    ? await Task.Run(() => HtmlPackager.ExportLayered(layeredResult!.ExtractedLayers, layeredResult.SourceLink, options))
                    : await Task.Run(() => HtmlPackager.Export(rawScene!, options));
            }
            finally
            {
                PbExport.IsIndeterminate = false;
            }

            if (options.LinkToSourceDwg)
            {
                DwgRefreshService.RegisterExportedLink(res.MainOutputPath, exportedSourceLink, res.WorldOriginCad);
                ReloadLinkedModels(res.MainOutputPath);
            }

            string sizeStr = res.OutputBytes >= 1024 * 1024
                ? $"{res.OutputBytes / (1024.0 * 1024.0):F2} MB"
                : $"{res.OutputBytes / 1024.0:F1} KB";

            string summary =
                $"Export Complete in {res.ElapsedMs / 1000.0:F2}s — Size: {sizeStr} ({res.CompressionRatio:F1}x compression) | " +
                $"Components: {res.TotalComponents:N0} (Pipes: {res.ParametricPipes:N0}, Instanced: {res.InstancedParts:N0} across {res.UniquePrototypes} prototypes, Batched: {res.BatchedParts:N0}) | " +
                $"Triangles: {res.TotalTriangles:N0}" +
                (res.InsulatedPipes + res.InsulatedFittings > 0
                    ? $" | Insulated: {res.InsulatedPipes:N0} pipes, {res.InsulatedFittings:N0} fittings"
                    : "") +
                (mode == OutputMode.DesktopPackage && encryptionPassword != null ? " | AES-256 Encrypted" : "") +
                (options.LinkToSourceDwg ? " | Linked to Source DWG" : "") +
                (res.SkippedProxies > 0 ? $" | Skipped Locked Proxies: {res.SkippedProxies}" : "");

            PbExport.Value = 100;
            TxtProgressStatus.Text = summary;
            try
            {
                _doc.Editor.WriteMessage($"\n[Plant3DtoHTML] {summary}\n[Plant3DtoHTML] Output: {res.MainOutputPath}\n");
            }
            catch { /* ignore editor write failure after export */ }

            if (options.OpenAfterExport && File.Exists(res.MainOutputPath))
            {
                try
                {
                    OpenModelInViewer(res.MainOutputPath);
                }
                catch (System.Exception launchEx)
                {
                    TxtProgressStatus.Text = $"{summary} | Could not launch viewer: {launchEx.Message}";
                    MessageBox.Show(this,
                        $"Export completed successfully:\n{res.MainOutputPath}\n\nHowever, the viewer could not be launched automatically:\n{launchEx.Message}",
                        "Plant3DtoHTML — Viewer Launch Warning",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
        catch (System.Exception ex)
        {
            TxtProgressStatus.Text = "Export failed: " + ex.Message;
            MessageBox.Show(this,
                $"Export failed:\n{ex.Message}\n\n{ex.StackTrace}",
                "Plant3DtoHTML Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            PbExport.IsIndeterminate = false;
            SetBusyUiState(false);
        }
    }

    private async Task ExportProjectMultiDwgAsync()
    {
        var checkedItems = _allProjectDwgs.Where(d => d.IsSelected).ToList();
        if (checkedItems.Count == 0)
        {
            MessageBox.Show(this,
                "Please check at least one .dwg file in the Project / Multi-DWG checklist (or click '+ Add DWG...' / '+ Folder...').",
                "No DWGs Selected",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var existingPaths = new List<string>(checkedItems.Count);
        var missingNames = new List<string>();
        foreach (ProjectDwgCheckItem item in checkedItems)
        {
            if (File.Exists(item.FullPath))
                existingPaths.Add(item.FullPath);
            else
                missingNames.Add(item.RelativeDisplayPath);
        }

        if (existingPaths.Count == 0)
        {
            MessageBox.Show(this,
                "None of the selected .dwg files could be found on disk:\n" + string.Join("\n", missingNames.Take(10)),
                "Selected DWGs Missing",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        OutputMode mode = GetSelectedOutputMode();
        if (mode == OutputMode.AreaPackage && existingPaths.Count > 1)
        {
            MessageBox.Show(this,
                "Appendable Area Package (.p3dweb) stores a single geometry payload and cannot package multiple federated DWGs.\n\n" +
                "Please select Offline Secure Desktop Model (.p3dview), Single Standalone HTML (.html), or Chunked Offline Project Folder to export multiple DWGs.",
                "Unsupported Output Mode for Multi-DWG Federation",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        string exportOutputPath = TxtOutputPath.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(exportOutputPath))
        {
            MessageBox.Show(this,
                "Please specify an Output Path before exporting.",
                "Output Path Required",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        AcCoreConsoleInstallation? acCoreInstall = AcCoreConsoleLocator.FindBest(DwgRefreshService.GetAcadYearString());
        if (acCoreInstall == null || !File.Exists(acCoreInstall.AcCoreConsolePath))
        {
            MessageBox.Show(this,
                "AutoCAD Plant 3D Core Console (accoreconsole.exe) was not found on this machine.\n\n" +
                "Project / Multi-DWG Federation requires accoreconsole.exe to extract drawings in isolated background workers without freezing AutoCAD.",
                "AutoCAD Core Console Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (DwgRefreshService.HasUnsavedActiveEditsForPaths(_doc, existingPaths, out string? dirtyName))
        {
            MessageBoxResult warnConfirm = MessageBox.Show(
                this,
                $"The active drawing '{dirtyName}' has unsaved edits (DBMOD != 0).\n\n" +
                "Background Multi-DWG Federation reads the last saved (Ctrl+S) .dwg files from disk so AutoCAD stays 0% frozen.\n\n" +
                "Continue extracting from the last saved files on disk?",
                "Unsaved Drawing Edits",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (warnConfirm != MessageBoxResult.Yes)
                return;
        }

        string? encryptionPassword = null;
        if (mode == OutputMode.DesktopPackage && PwdExportPassword != null)
        {
            string trimmedPwd = PwdExportPassword.Password.Trim();
            if (trimmedPwd.Length > 0)
                encryptionPassword = trimmedPwd;
        }

        bool includeXrefsInMultiDwg = CbIncludeXrefsInMultiDwg?.IsChecked == true;
        bool linkToSourceDwg = CbLinkToSourceDwg.IsChecked == true;
        string modelTitle = TxtModelTitle.Text.Trim();
        if (string.IsNullOrWhiteSpace(modelTitle))
        {
            modelTitle = !string.IsNullOrWhiteSpace(_discoveredProjectName)
                ? _discoveredProjectName
                : (existingPaths.Count == 1
                    ? Path.GetFileNameWithoutExtension(existingPaths[0])
                    : $"Federated_Model_{existingPaths.Count}DWGs");
        }

        var options = new ExportOptions
        {
            Scope = ExportScope.ProjectMultiDwg,
            Mode = mode,
            Quality = GetSelectedQuality(),
            IncludeXrefs = includeXrefsInMultiDwg,
            IncludeXrefsInMultiDwg = includeXrefsInMultiDwg,
            SelectedDwgPaths = existingPaths,
            EnableInstancing = CbEnableInstancing.IsChecked == true,
            IncludeInsulation = CbIncludeInsulation.IsChecked == true,
            IncludeFasteners = CbIncludeFasteners.IsChecked == true,
            IncludeGenericAndProxy = CbIncludeGenericProxy.IsChecked == true,
            ModelTitle = modelTitle,
            OutputPath = exportOutputPath,
            EncryptionPassword = encryptionPassword,
            LinkToSourceDwg = linkToSourceDwg,
            OpenAfterExport = CbOpenAfterExport.IsChecked == true
        };

        DwgExportProfileSnapshot profile = DwgExportProfileSnapshot.FromExportOptions(options);
        profile.IncludeXrefs = includeXrefsInMultiDwg;
        profile.SelectedXrefNames = null;

        var batchRequest = new BackgroundDwgBatchRequest
        {
            DwgPaths = existingPaths,
            IncludeXrefsInsideDwgs = includeXrefsInMultiDwg,
            ExportProfile = profile,
            ModelTitle = modelTitle,
            PreferredAcadVersion = DwgRefreshService.GetAcadYearString(),
            InstallationOverride = acCoreInstall
        };

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        SetBusyUiState(true, showCancelRefresh: true);
        PbExport.IsIndeterminate = true;
        TxtProgressStatus.Text = $"Extracting {existingPaths.Count} DWG{(existingPaths.Count == 1 ? "" : "s")} in background — AutoCAD unaffected...";

        try
        {
            IProgress<(int Completed, int Total, string Status)> bgProgress =
                new Progress<(int Completed, int Total, string Status)>(rep =>
                {
                    if (rep.Total > 0 && rep.Completed > 0)
                    {
                        PbExport.IsIndeterminate = false;
                        PbExport.Value = Math.Clamp((int)Math.Round(5.0 + 80.0 * rep.Completed / rep.Total), 5, 85);
                    }
                    else
                    {
                        PbExport.IsIndeterminate = true;
                    }
                    TxtProgressStatus.Text = rep.Status;
                });

            BackgroundDwgBatchResult batch = await BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync(
                batchRequest,
                bgProgress,
                cts.Token);

            if (batch.WasCancelled)
            {
                PbExport.IsIndeterminate = false;
                PbExport.Value = 0;
                TxtProgressStatus.Text = "Background multi-DWG export cancelled.";
                return;
            }

            if (!batch.Ok)
            {
                PbExport.IsIndeterminate = false;
                PbExport.Value = 0;
                TxtProgressStatus.Text = "Multi-DWG export failed: " + batch.Message;
                MessageBox.Show(this,
                    batch.Message,
                    "Plant3DtoHTML — Multi-DWG Export",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            DwgSourceLinkMetadata? federatedSourceLink = null;
            if (options.LinkToSourceDwg && batch.SourceLink != null)
            {
                federatedSourceLink = new DwgSourceLinkMetadata
                {
                    MasterDwg = null,
                    IsFederated = true,
                    Xrefs = batch.SourceLink.Xrefs,
                    ExportProfile = profile.Clone(),
                    LastExportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                };
                options.SourceLink = federatedSourceLink;
            }

            PbExport.IsIndeterminate = true;
            TxtProgressStatus.Text = mode == OutputMode.DesktopPackage && encryptionPassword != null
                ? $"Packaging & encrypting {batch.TotalComponents:N0} components from {batch.SucceededDwgCount} DWG(s) (.p3dview AES-256-GCM)..."
                : $"Packaging {batch.TotalComponents:N0} components from {batch.SucceededDwgCount} DWG(s)...";

            ExportResult res = await Task.Run(() => HtmlPackager.ExportFederatedLayers(batch, options), cts.Token);

            if (options.LinkToSourceDwg && federatedSourceLink != null)
            {
                DwgRefreshService.RegisterExportedLink(res.MainOutputPath, federatedSourceLink, res.WorldOriginCad);
                ReloadLinkedModels(res.MainOutputPath);
            }

            string sizeStr = res.OutputBytes >= 1024 * 1024
                ? $"{res.OutputBytes / (1024.0 * 1024.0):F2} MB"
                : $"{res.OutputBytes / 1024.0:F1} KB";
            double totalSeconds = (batch.ElapsedMs + res.ElapsedMs) / 1000.0;

            string summary =
                $"Federated Export Complete in {totalSeconds:F1}s — {batch.SucceededDwgCount} DWG{(batch.SucceededDwgCount == 1 ? "" : "s")} | " +
                $"Size: {sizeStr} | Components: {res.TotalComponents:N0} | Triangles: {res.TotalTriangles:N0}" +
                (batch.FailedDwgCount > 0 ? $" | Failed DWGs: {batch.FailedDwgCount}" : "") +
                (mode == OutputMode.DesktopPackage && encryptionPassword != null ? " | AES-256 Encrypted" : "") +
                (options.LinkToSourceDwg ? " | Linked for Refresh" : "");

            PbExport.IsIndeterminate = false;
            PbExport.Value = 100;
            TxtProgressStatus.Text = summary;
            try
            {
                _doc?.Editor.WriteMessage($"\n[Plant3DtoHTML] {summary}\n[Plant3DtoHTML] Output: {res.MainOutputPath}\n");
            }
            catch { /* ignore editor write failure */ }

            if (batch.FailedDwgCount > 0 && batch.FailedDwgs.Count > 0)
            {
                MessageBox.Show(this,
                    $"Federated model was exported with {batch.SucceededDwgCount} DWG(s), but {batch.FailedDwgCount} DWG(s) failed:\n\n" +
                    string.Join("\n", batch.FailedDwgs.Take(10)),
                    "Plant3DtoHTML — Partial Multi-DWG Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (options.OpenAfterExport && File.Exists(res.MainOutputPath))
            {
                try
                {
                    OpenModelInViewer(res.MainOutputPath);
                }
                catch (System.Exception launchEx)
                {
                    TxtProgressStatus.Text = $"{summary} | Could not launch viewer: {launchEx.Message}";
                    MessageBox.Show(this,
                        $"Export completed successfully:\n{res.MainOutputPath}\n\nHowever, the viewer could not be launched automatically:\n{launchEx.Message}",
                        "Plant3DtoHTML — Viewer Launch Warning",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
        catch (OperationCanceledException)
        {
            PbExport.IsIndeterminate = false;
            PbExport.Value = 0;
            TxtProgressStatus.Text = "Background multi-DWG export cancelled.";
        }
        catch (System.Exception ex)
        {
            PbExport.IsIndeterminate = false;
            TxtProgressStatus.Text = "Multi-DWG export failed: " + ex.Message;
            MessageBox.Show(this,
                $"Multi-DWG export failed:\n{ex.Message}",
                "Plant3DtoHTML Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _refreshCts = null;
            PbExport.IsIndeterminate = false;
            SetBusyUiState(false, showCancelRefresh: false);
        }
    }

    // ==================== LINKED MODELS / REFRESH TAB ====================

    private void BtnTabExport_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        SelectTab(showLinkedTab: false);
    }

    private void BtnTabLinked_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        ReloadLinkedModels(LvLinkedModels.SelectedItem is LinkedModelRowItem sel ? sel.TargetOutputPath : null);
        SelectTab(showLinkedTab: true);
    }

    private void SelectTab(bool showLinkedTab)
    {
        MainWorkspaceGrid.Visibility = showLinkedTab ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        LinkedModelsGrid.Visibility = showLinkedTab ? WpfVisibility.Visible : WpfVisibility.Collapsed;

        TabBorderExport.Background = showLinkedTab ? TabInactiveBgBrush : TabActiveBgBrush;
        TabBorderExport.BorderBrush = showLinkedTab ? TabInactiveBorderBrush : TabActiveBorderBrush;
        TabBorderExport.Margin = showLinkedTab ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, -1);
        TabBorderExport.Padding = showLinkedTab ? new Thickness(11, 3, 11, 3) : new Thickness(11, 3, 11, 4);
        TxtTabExportLabel.FontWeight = showLinkedTab ? FontWeights.Normal : FontWeights.SemiBold;
        TxtTabExportLabel.Foreground = showLinkedTab ? TabInactiveFgBrush : TabActiveFgBrush;

        TabBorderLinked.Background = showLinkedTab ? TabActiveBgBrush : TabInactiveBgBrush;
        TabBorderLinked.BorderBrush = showLinkedTab ? TabActiveBorderBrush : TabInactiveBorderBrush;
        TabBorderLinked.Margin = showLinkedTab ? new Thickness(0, 0, 0, -1) : new Thickness(0, 2, 0, 0);
        TabBorderLinked.Padding = showLinkedTab ? new Thickness(11, 3, 11, 4) : new Thickness(11, 3, 11, 3);
        TxtTabLinkedLabel.FontWeight = showLinkedTab ? FontWeights.SemiBold : FontWeights.Normal;
        TxtTabLinkedLabel.Foreground = showLinkedTab ? TabActiveFgBrush : TabInactiveFgBrush;

        BtnExport.Visibility = showLinkedTab ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        BtnExport.IsDefault = !showLinkedTab && CanExportCurrentScope();
        BtnExport.IsEnabled = !showLinkedTab && CanExportCurrentScope();

        if (!showLinkedTab && _doc == null && GetSelectedScope() != ExportScope.ProjectMultiDwg)
        {
            TxtProgressStatus.Text = "Open a drawing in AutoCAD Plant 3D or switch scope to Project / Multi-DWG Files.";
        }
    }

    private void SetBusyUiState(bool busy, bool showCancelRefresh = false)
    {
        _isExporting = busy;
        BtnTabExport.IsEnabled = !busy;
        BtnTabLinked.IsEnabled = !busy;
        MainWorkspaceGrid.IsEnabled = !busy;
        LinkedModelsGrid.IsEnabled = !busy;
        BtnExport.IsEnabled = !busy && (_doc != null || GetSelectedScope() == ExportScope.ProjectMultiDwg);
        BtnClose.IsEnabled = !busy;
        if (BtnCancelRefresh != null)
        {
            BtnCancelRefresh.Visibility = busy && showCancelRefresh ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            BtnCancelRefresh.IsEnabled = busy && showCancelRefresh;
        }
        UpdateLinkedActionButtons();
    }

    private void BtnCancelRefresh_Click(object sender, RoutedEventArgs e)
    {
        CancellationTokenSource? cts = _refreshCts;
        if (cts == null) return;

        BtnCancelRefresh.IsEnabled = false;
        TxtProgressStatus.Text = "Cancelling background operation...";
        try { cts.Cancel(); } catch { /* ignore */ }
    }

    private void ReloadLinkedModels(string? selectTargetPath = null)
    {
        string? prevSelection = selectTargetPath ??
            (LvLinkedModels.SelectedItem is LinkedModelRowItem cur ? cur.TargetOutputPath : null);

        List<DwgLinkEntry> entries;
        try
        {
            entries = new DwgLinkRegistry().GetAllLinks();
        }
        catch
        {
            entries = new List<DwgLinkEntry>();
        }

        LinkedModelItems.Clear();
        int modifiedCount = 0;

        foreach (var entry in entries)
        {
            DwgChangeCheckResult check = DwgLinkTracker.CheckLinkStatus(entry.SourceLink);
            bool targetExists = File.Exists(entry.TargetOutputPath) || Directory.Exists(entry.TargetOutputPath);

            if (check.HasModifications)
                modifiedCount++;

            string displayTarget = FormatTargetDisplayName(entry.TargetOutputPath, targetExists);
            string masterName = entry.SourceLink?.MasterDwg?.Name ?? "";
            if (string.IsNullOrWhiteSpace(masterName) && !string.IsNullOrWhiteSpace(entry.SourceLink?.MasterDwg?.Path))
                masterName = Path.GetFileName(entry.SourceLink.MasterDwg.Path);

            int xrefCount = entry.SourceLink?.Xrefs?.Count ?? 0;
            bool isPureFederated = IsPureFederatedSourceLink(entry.SourceLink);
            string sourceSummary;
            if (isPureFederated)
            {
                string fedLabel = $"{xrefCount} federated DWG{(xrefCount == 1 ? "" : "s")}";
                sourceSummary = check.HasModifications
                    ? $"{fedLabel} ({string.Join(", ", check.ModifiedFiles.Select(m => m.Name))})"
                    : fedLabel;
            }
            else if (check.HasModifications)
            {
                sourceSummary = string.Join(", ", check.ModifiedFiles.Select(m => m.Name));
            }
            else if (!string.IsNullOrWhiteSpace(masterName))
            {
                sourceSummary = xrefCount > 0 ? $"{masterName} (+{xrefCount} XREF{(xrefCount == 1 ? "" : "s")})" : masterName;
            }
            else
            {
                sourceSummary = "(Unknown source DWG)";
            }

            string sourceToolTip;
            if (isPureFederated && entry.SourceLink?.Xrefs is { Count: > 0 } fedXrefs)
            {
                IEnumerable<string> previewPaths = fedXrefs.Take(10).Select(x => x.Path);
                sourceToolTip = $"Federated DWGs ({fedXrefs.Count}):\n" + string.Join("\n", previewPaths) +
                                (fedXrefs.Count > 10 ? $"\n... +{fedXrefs.Count - 10} more" : string.Empty);
            }
            else if (!string.IsNullOrWhiteSpace(entry.SourceLink?.MasterDwg?.Path))
            {
                sourceToolTip = $"Master: {entry.SourceLink.MasterDwg.Path} | Tracked XREFs: {xrefCount}";
            }
            else
            {
                sourceToolTip = sourceSummary;
            }

            (string statusText, Brush statusBrush, FontWeight statusWeight) = check.OverallStatus switch
            {
                DwgFileChangeStatus.Modified => (check.SummaryText, StatusModifiedBrush, FontWeights.SemiBold),
                DwgFileChangeStatus.UpToDate => (
                    targetExists
                        ? (string.IsNullOrWhiteSpace(check.SummaryText) ? "Up to date" : check.SummaryText)
                        : "Target file missing",
                    targetExists ? StatusUpToDateBrush : StatusMissingBrush,
                    FontWeights.Normal),
                _ => ("Missing source DWG", StatusMissingBrush, FontWeights.Normal)
            };

            LinkedModelItems.Add(new LinkedModelRowItem
            {
                Entry = entry,
                CheckResult = check,
                TargetFileExists = targetExists,
                DisplayTargetName = displayTarget,
                SourceSummary = sourceSummary,
                SourceToolTip = sourceToolTip,
                StatusText = statusText,
                StatusBrush = statusBrush,
                StatusFontWeight = statusWeight,
                LastExportDisplay = FormatIsoUtcToLocal(entry.SourceLink?.LastExportUtc)
            });
        }

        // Update top tab amber count badge
        if (modifiedCount > 0)
        {
            TxtTabLinkedLabel.Text = "Linked Models";
            TxtTabLinkedBadge.Text = $"{modifiedCount} Modified";
            BadgeLinkedModified.Visibility = WpfVisibility.Visible;
        }
        else
        {
            TxtTabLinkedLabel.Text = "Linked Models / Refresh";
            BadgeLinkedModified.Visibility = WpfVisibility.Collapsed;
        }

        TxtNoLinkedModels.Visibility = LinkedModelItems.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        TxtLinkedSummary.Text = modifiedCount > 0
            ? $"{LinkedModelItems.Count} linked | {modifiedCount} modified"
            : $"{LinkedModelItems.Count} linked model{(LinkedModelItems.Count == 1 ? "" : "s")}";

        LinkedModelRowItem? toSelect = null;
        if (!string.IsNullOrWhiteSpace(prevSelection))
        {
            toSelect = LinkedModelItems.FirstOrDefault(i =>
                string.Equals(i.TargetOutputPath, prevSelection, StringComparison.OrdinalIgnoreCase));
        }
        toSelect ??= LinkedModelItems.FirstOrDefault(i => i.CheckResult.HasModifications) ?? LinkedModelItems.FirstOrDefault();

        LvLinkedModels.SelectedItem = toSelect;
        PopulateSourceFileBreakdown(toSelect);
        UpdateLinkedActionButtons();
    }

    private void PopulateSourceFileBreakdown(LinkedModelRowItem? selected)
    {
        TrackedSourceItems.Clear();

        if (selected == null)
        {
            TxtSelectedLinkPath.Text = string.Empty;
            TxtSelectLinkHint.Visibility = WpfVisibility.Visible;
            return;
        }

        TxtSelectedLinkPath.Text = selected.TargetOutputPath;
        TxtSelectedLinkPath.ToolTip = selected.TargetOutputPath;
        TxtSelectLinkHint.Visibility = selected.CheckResult.AllFiles.Count == 0
            ? WpfVisibility.Visible
            : WpfVisibility.Collapsed;

        bool isPureFederated = IsPureFederatedSourceLink(selected.Entry.SourceLink);
        foreach (var file in selected.CheckResult.AllFiles)
        {
            (string statusText, Brush brush, FontWeight weight) = file.Status switch
            {
                DwgFileChangeStatus.Modified => ("Modified", StatusModifiedBrush, FontWeights.SemiBold),
                DwgFileChangeStatus.UpToDate => ("Up to date", StatusUpToDateBrush, FontWeights.Normal),
                _ => ("Missing", StatusMissingBrush, FontWeights.Normal)
            };

            string roleLabel = !file.IsXref
                ? "Master DWG"
                : (isPureFederated ? "DWG" : "XREF");

            TrackedSourceItems.Add(new TrackedSourceFileRowItem
            {
                RoleLabel = roleLabel,
                Name = file.Name,
                Path = file.Path,
                StatusText = statusText,
                StatusBrush = brush,
                StatusFontWeight = weight,
                RecordedTimeDisplay = FormatUtcToLocal(file.RecordedLastWriteUtc),
                CurrentTimeDisplay = file.CurrentLastWriteUtc.HasValue
                    ? FormatUtcToLocal(file.CurrentLastWriteUtc.Value)
                    : "Not found"
            });
        }
    }

    private static bool IsPureFederatedSourceLink(DwgSourceLinkMetadata? sourceLink)
    {
        if (sourceLink == null)
            return false;
        bool hasMaster = sourceLink.MasterDwg != null && !string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path);
        if (hasMaster)
            return false;
        return sourceLink.IsFederated || (sourceLink.Xrefs is { Count: > 0 });
    }

    private void UpdateLinkedActionButtons()
    {
        LinkedModelRowItem? selected = LvLinkedModels?.SelectedItem as LinkedModelRowItem;
        bool hasSelection = selected != null;
        bool hasOutdated = LinkedModelItems.Any(i => i.CheckResult.HasModifications);
        bool enabled = !_isExporting;
        bool canEditDwgs = hasSelection &&
                           selected!.TargetFileExists &&
                           !selected.TargetOutputPath.EndsWith(".p3dweb", StringComparison.OrdinalIgnoreCase);

        if (BtnRefreshSelected != null) BtnRefreshSelected.IsEnabled = enabled && hasSelection;
        if (BtnEditLinkedDwgs != null) BtnEditLinkedDwgs.IsEnabled = enabled && canEditDwgs;
        if (BtnRefreshAllOutdated != null) BtnRefreshAllOutdated.IsEnabled = enabled && hasOutdated;
        if (BtnCheckLinksNow != null) BtnCheckLinksNow.IsEnabled = enabled;
        if (BtnOpenLinkedViewer != null) BtnOpenLinkedViewer.IsEnabled = enabled && hasSelection;
        if (BtnUnlinkModel != null) BtnUnlinkModel.IsEnabled = enabled && hasSelection;
    }

    private void LvLinkedModels_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PopulateSourceFileBreakdown(LvLinkedModels.SelectedItem as LinkedModelRowItem);
        UpdateLinkedActionButtons();
    }

    private void BtnCheckLinksNow_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        ReloadLinkedModels();
        int modCount = LinkedModelItems.Count(i => i.CheckResult.HasModifications);
        TxtProgressStatus.Text = modCount > 0
            ? $"Checked {LinkedModelItems.Count} linked model(s): {modCount} modified on disk."
            : $"Checked {LinkedModelItems.Count} linked model(s): all accessible DWG sources are up to date.";
    }

    private async void BtnRefreshSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        if (LvLinkedModels.SelectedItem is not LinkedModelRowItem selected)
            return;

        await ExecuteLinkedRefreshBatchAsync(new[] { selected });
    }

    private async void BtnEditLinkedDwgs_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        if (LvLinkedModels.SelectedItem is not LinkedModelRowItem selected)
            return;

        if (!selected.TargetFileExists)
        {
            MessageBox.Show(this,
                $"The exported model file was not found on disk:\n{selected.TargetOutputPath}",
                "Model File Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        DwgRefreshService.ModelLayerInspection inspection;
        try
        {
            inspection = DwgRefreshService.InspectModelForLayerManagement(selected.TargetOutputPath, selected.Entry);
        }
        catch (System.Exception ex)
        {
            MessageBox.Show(this,
                $"Failed to inspect model layers for '{selected.DisplayTargetName}':\n{ex.Message}",
                "Inspect Model Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        if (!inspection.Exists)
        {
            MessageBox.Show(this,
                $"The exported model file was not found on disk:\n{selected.TargetOutputPath}",
                "Model File Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (inspection.Mode == OutputMode.AreaPackage)
        {
            MessageBox.Show(this,
                "Editing linked DWGs is supported for .p3dview, Standalone HTML (.html), and Chunked Folder models.",
                "Unsupported Model Format",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dlg = new ManageLinkedDwgsDialog(selected.TargetOutputPath, inspection, GetActiveDocumentPath())
        {
            Owner = this
        };

        if (dlg.ShowDialog() != true)
            return;

        IReadOnlyList<string> keysToRemove = dlg.LayerKeysToRemove;
        IReadOnlyList<string> newDwgPaths = dlg.NewDwgPathsToAdd;
        if (keysToRemove.Count == 0 && newDwgPaths.Count == 0)
            return;

        AcCoreConsoleInstallation? acCoreInstall = null;
        if (newDwgPaths.Count > 0)
        {
            acCoreInstall = AcCoreConsoleLocator.FindBest(DwgRefreshService.GetAcadYearString());
            if (acCoreInstall == null || !File.Exists(acCoreInstall.AcCoreConsolePath))
            {
                MessageBox.Show(this,
                    "AutoCAD Plant 3D Core Console (accoreconsole.exe) was not found on this machine.\n\n" +
                    "Adding new DWG files requires accoreconsole.exe for background zero-touch extraction.",
                    "AutoCAD Core Console Not Found",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (DwgRefreshService.HasUnsavedActiveEditsForPaths(_doc, newDwgPaths, out string? dirtyName))
            {
                MessageBoxResult warnConfirm = MessageBox.Show(
                    this,
                    $"The active drawing '{dirtyName}' has unsaved edits (DBMOD != 0).\n\n" +
                    "Background extraction reads the last saved (Ctrl+S) .dwg files from disk so AutoCAD stays 0% frozen.\n\n" +
                    "Continue extracting from the last saved files on disk?",
                    "Unsaved Drawing Edits",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (warnConfirm != MessageBoxResult.Yes)
                    return;
            }
        }

        string? password = null;
        if (inspection.IsEncrypted)
        {
            var (unlockedState, resolvedPwd, pwdCancelled, inspectErr) =
                DwgRefreshService.InspectAndUnlockExistingModel(selected.TargetOutputPath, PromptEncryptedRefreshPassword);
            if (pwdCancelled)
            {
                TxtProgressStatus.Text = "Edit DWGs cancelled.";
                return;
            }
            if (unlockedState == null || string.IsNullOrEmpty(resolvedPwd))
            {
                MessageBox.Show(this,
                    string.IsNullOrWhiteSpace(inspectErr) ? "Failed to unlock encrypted .p3dview model." : inspectErr,
                    "Unlock Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }
            password = resolvedPwd;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        bool hasAdditions = newDwgPaths.Count > 0;
        SetBusyUiState(true, showCancelRefresh: hasAdditions);

        string updatedTargetPath = selected.TargetOutputPath;
        try
        {
            IReadOnlyList<LayeredStagingEntry>? addedLayers = null;
            double[]? fallbackOrigin = null;
            string? fallbackUnit = null;
            List<string>? partialFailedDwgs = null;

            if (hasAdditions)
            {
                DwgExportProfileSnapshot baseProfile = inspection.SourceLink?.ExportProfile?.Clone()
                    ?? new DwgExportProfileSnapshot
                    {
                        Mode = inspection.Mode,
                        ModelTitle = inspection.ModelTitle
                    };
                baseProfile.IncludeXrefs = dlg.IncludeXrefsForNewDwgs;
                baseProfile.SelectedXrefNames = null;

                var batchReq = new BackgroundDwgBatchRequest
                {
                    DwgPaths = newDwgPaths,
                    IncludeXrefsInsideDwgs = dlg.IncludeXrefsForNewDwgs,
                    AlreadyFederatedDwgPaths = dlg.RemainingExistingDwgPaths,
                    ExportProfile = baseProfile,
                    FixedWorldOriginCad = inspection.WorldOriginCad,
                    FixedUnit = inspection.Unit,
                    ModelTitle = inspection.ModelTitle,
                    PreferredAcadVersion = DwgRefreshService.GetAcadYearString(),
                    InstallationOverride = acCoreInstall
                };

                PbExport.IsIndeterminate = true;
                TxtProgressStatus.Text = $"Extracting {newDwgPaths.Count} newly added DWG{(newDwgPaths.Count == 1 ? "" : "s")} in background — AutoCAD unaffected...";

                IProgress<(int Completed, int Total, string Status)> bgProgress =
                    new Progress<(int Completed, int Total, string Status)>(rep =>
                    {
                        if (rep.Total > 0 && rep.Completed > 0)
                        {
                            PbExport.IsIndeterminate = false;
                            PbExport.Value = Math.Clamp((int)Math.Round(10.0 + 75.0 * rep.Completed / rep.Total), 10, 85);
                        }
                        else
                        {
                            PbExport.IsIndeterminate = true;
                        }
                        TxtProgressStatus.Text = rep.Status;
                    });

                BackgroundDwgBatchResult batch = await BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync(
                    batchReq,
                    bgProgress,
                    cts.Token);

                if (batch.WasCancelled)
                {
                    PbExport.IsIndeterminate = false;
                    PbExport.Value = 0;
                    TxtProgressStatus.Text = "Background DWG addition cancelled.";
                    return;
                }

                if (!batch.Ok)
                {
                    PbExport.IsIndeterminate = false;
                    PbExport.Value = 0;
                    TxtProgressStatus.Text = "Failed to add DWGs: " + batch.Message;
                    MessageBox.Show(this,
                        batch.Message,
                        "Plant3DtoHTML — Edit DWGs",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                addedLayers = batch.Layers;
                fallbackOrigin = batch.WorldOriginCad;
                fallbackUnit = batch.Unit;
                if (batch.FailedDwgCount > 0 && batch.FailedDwgs.Count > 0)
                    partialFailedDwgs = batch.FailedDwgs;
            }
            else
            {
                PbExport.IsIndeterminate = false;
                PbExport.Value = 80;
                TxtProgressStatus.Text = $"Removing {keysToRemove.Count} layer{(keysToRemove.Count == 1 ? "" : "s")} from {selected.DisplayTargetName}...";
            }

            PbExport.IsIndeterminate = false;
            PbExport.Value = 90;
            TxtProgressStatus.Text = $"Applying layer updates to {selected.DisplayTargetName} (preserving Reviews & WorldOriginCad)...";

            DwgRefreshResult commitRes = await Task.Run(
                () => DwgRefreshService.CommitLayerMutations(
                    selected.Entry,
                    addedLayers,
                    keysToRemove,
                    password,
                    includeXrefsOverride: hasAdditions ? dlg.IncludeXrefsForNewDwgs : null,
                    fallbackOrigin: fallbackOrigin,
                    fallbackUnit: fallbackUnit),
                cts.Token);

            if (!commitRes.Ok)
            {
                PbExport.Value = 0;
                TxtProgressStatus.Text = "Failed to update model layers: " + commitRes.Message;
                MessageBox.Show(this,
                    commitRes.Message,
                    "Plant3DtoHTML — Edit DWGs Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            updatedTargetPath = commitRes.TargetOutputPath;
            PbExport.Value = 100;
            TxtProgressStatus.Text = commitRes.Message;
            try
            {
                _doc?.Editor.WriteMessage($"\n[Plant3DtoHTML] {commitRes.Message} -> '{commitRes.TargetOutputPath}'\n");
            }
            catch { /* ignore */ }

            if (partialFailedDwgs is { Count: > 0 })
            {
                MessageBox.Show(this,
                    $"Model layers updated, but {partialFailedDwgs.Count} newly added DWG(s) failed to extract:\n\n" +
                    string.Join("\n", partialFailedDwgs.Take(10)),
                    "Plant3DtoHTML — Partial DWG Addition Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            PbExport.IsIndeterminate = false;
            PbExport.Value = 0;
            TxtProgressStatus.Text = "Edit DWGs cancelled.";
        }
        catch (System.Exception ex)
        {
            PbExport.IsIndeterminate = false;
            PbExport.Value = 0;
            TxtProgressStatus.Text = "Edit DWGs failed: " + ex.Message;
            MessageBox.Show(this,
                $"Edit DWGs failed:\n{ex.Message}",
                "Plant3DtoHTML — Edit DWGs Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _refreshCts = null;
            PbExport.IsIndeterminate = false;
            SetBusyUiState(false, showCancelRefresh: false);
            ReloadLinkedModels(updatedTargetPath);
        }
    }

    private async void BtnRefreshAllOutdated_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        var outdated = LinkedModelItems.Where(i => i.CheckResult.HasModifications).ToList();
        if (outdated.Count == 0)
        {
            TxtProgressStatus.Text = "All linked models are already up to date.";
            return;
        }

        await ExecuteLinkedRefreshBatchAsync(outdated);
    }

    private async Task ExecuteLinkedRefreshBatchAsync(IReadOnlyList<LinkedModelRowItem> targets)
    {
        if (targets.Count == 0)
            return;

        AcCoreConsoleInstallation? acCoreInstall = AcCoreConsoleLocator.FindBest(DwgRefreshService.GetAcadYearString());

        // Warn if active drawing has unsaved DBMOD != 0 edits when refreshing out-of-process from disk
        if (acCoreInstall != null &&
            DwgRefreshService.HasUnsavedActiveEditsForTargets(_doc, targets.Select(t => t.Entry), out string? dirtyName))
        {
            MessageBoxResult warnConfirm = MessageBox.Show(
                this,
                $"The active drawing '{dirtyName}' has unsaved edits (DBMOD != 0).\n\n" +
                "Background Refresh reads the last saved (Ctrl+S) DWG files from disk so AutoCAD stays responsive.\n\n" +
                "Continue refreshing from the last saved files on disk?",
                "Unsaved Drawing Edits",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (warnConfirm != MessageBoxResult.Yes)
                return;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        SetBusyUiState(true, showCancelRefresh: acCoreInstall != null);

        int succeeded = 0;
        int upToDateCount = 0;
        int failed = 0;
        bool cancelled = false;
        string? lastTarget = null;
        string? singleResultMsg = null;
        var failures = new List<string>();

        try
        {
            var uiPaintSw = Stopwatch.StartNew();
            for (int idx = 0; idx < targets.Count; idx++)
            {
                if (cts.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                LinkedModelRowItem item = targets[idx];
                lastTarget = item.TargetOutputPath;
                string batchPrefix = targets.Count > 1 ? $"[{idx + 1}/{targets.Count}] " : "";

                DwgRefreshResult result;
                if (acCoreInstall != null)
                {
                    result = await RefreshSingleTargetWithBackgroundRunnerAsync(
                        item,
                        acCoreInstall,
                        batchPrefix,
                        cts.Token);
                }
                else if (IsPureFederatedSourceLink(item.Entry.SourceLink))
                {
                    result = new DwgRefreshResult
                    {
                        Ok = false,
                        TargetOutputPath = item.TargetOutputPath,
                        Message = "AutoCAD Core Console (accoreconsole.exe) is required to refresh federated multi-DWG models."
                    };
                }
                else
                {
                    // Fallback to in-process refresh only when accoreconsole.exe is not installed
                    UpdateProgressAndPump(4, $"{batchPrefix}Refreshing {item.DisplayTargetName}...");
                    var progress = new DirectProgress<(int Percent, string Status)>(rep =>
                    {
                        PbExport.Value = rep.Percent;
                        TxtProgressStatus.Text = batchPrefix + rep.Status;
                        if (uiPaintSw.ElapsedMilliseconds >= 35 || rep.Percent >= 85)
                        {
                            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                            uiPaintSw.Restart();
                        }
                    });

                    result = await DwgRefreshService.RefreshLinkEntryAsync(
                        item.Entry,
                        PromptEncryptedRefreshPassword,
                        progress,
                        indeterminate => PbExport.IsIndeterminate = indeterminate,
                        cts.Token);
                }

                if (result.Ok)
                {
                    if (result.ElapsedMs == 0 && result.TotalComponents == 0 &&
                        result.Message.Contains("up to date", StringComparison.OrdinalIgnoreCase))
                    {
                        upToDateCount++;
                    }
                    else
                    {
                        succeeded++;
                    }
                    lastTarget = result.TargetOutputPath;
                    singleResultMsg = result.Message;
                    try
                    {
                        _doc?.Editor.WriteMessage($"\n[Plant3DtoHTML] {result.Message} -> '{result.TargetOutputPath}'\n");
                    }
                    catch { /* ignore */ }
                }
                else if (result.WasCancelled)
                {
                    cancelled = true;
                    break;
                }
                else
                {
                    failed++;
                    failures.Add($"{item.DisplayTargetName}: {result.Message}");
                }
            }

            PbExport.IsIndeterminate = false;
            PbExport.Value = (succeeded > 0 || upToDateCount > 0) && failed == 0 && !cancelled ? 100 : 0;

            if (cancelled)
            {
                TxtProgressStatus.Text = succeeded > 0
                    ? $"Refreshed {succeeded} model(s); remaining refresh cancelled."
                    : "Background refresh cancelled.";
            }
            else if (failed == 0)
            {
                if (targets.Count == 1 && !string.IsNullOrWhiteSpace(singleResultMsg))
                {
                    TxtProgressStatus.Text = singleResultMsg;
                }
                else if (succeeded == 0 && upToDateCount > 0)
                {
                    TxtProgressStatus.Text = "All selected linked models are already up to date.";
                }
                else
                {
                    TxtProgressStatus.Text = $"Refresh complete: updated {succeeded} of {targets.Count} linked model(s).";
                }
            }
            else
            {
                string errSummary = string.Join("\n", failures);
                TxtProgressStatus.Text = $"Refreshed {succeeded} model(s); {failed} failed.";
                MessageBox.Show(this,
                    $"Some linked models could not be refreshed:\n\n{errSummary}",
                    "Plant3DtoHTML — Refresh Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            PbExport.IsIndeterminate = false;
            PbExport.Value = 0;
            TxtProgressStatus.Text = "Background refresh cancelled.";
        }
        catch (System.Exception ex)
        {
            PbExport.IsIndeterminate = false;
            TxtProgressStatus.Text = "Refresh failed: " + ex.Message;
            MessageBox.Show(this,
                $"Refresh failed:\n{ex.Message}",
                "Plant3DtoHTML — Refresh Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _refreshCts = null;
            PbExport.IsIndeterminate = false;
            SetBusyUiState(false, showCancelRefresh: false);
            ReloadLinkedModels(lastTarget);
        }
    }

    private async Task<DwgRefreshResult> RefreshSingleTargetWithBackgroundRunnerAsync(
        LinkedModelRowItem item,
        AcCoreConsoleInstallation install,
        string batchPrefix,
        CancellationToken ct)
    {
        var (existingState, password, pwdCancelled, inspectErr) =
            DwgRefreshService.InspectAndUnlockExistingModel(item.TargetOutputPath, PromptEncryptedRefreshPassword);

        if (pwdCancelled)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                WasCancelled = true,
                TargetOutputPath = item.TargetOutputPath,
                Message = "Refresh cancelled."
            };
        }

        if (existingState == null)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = item.TargetOutputPath,
                Message = string.IsNullOrWhiteSpace(inspectErr) ? "Failed to inspect target model." : inspectErr
            };
        }

        OutputMode mode = existingState.Exists
            ? existingState.Mode
            : (item.Entry.SourceLink?.ExportProfile?.Mode ?? OutputMode.DesktopPackage);

        // Appendable .p3dweb AreaPackages are strictly single-chunk payloads; use fallback path
        if (mode == OutputMode.AreaPackage)
        {
            return await DwgRefreshService.RefreshLinkEntryAsync(
                item.Entry,
                PromptEncryptedRefreshPassword,
                new DirectProgress<(int Percent, string Status)>(rep =>
                {
                    PbExport.Value = rep.Percent;
                    TxtProgressStatus.Text = batchPrefix + rep.Status;
                }),
                indeterminate => PbExport.IsIndeterminate = indeterminate,
                ct);
        }

        DwgSourceLinkMetadata? effectiveLink = existingState.SourceLink ?? item.Entry.SourceLink;
        IReadOnlyList<P3dViewSourceLayer>? existingLayers = existingState.Exists ? existingState.SourceLayers : null;

        // If a pure federated output file is missing on disk, regenerate it cleanly from its tracked DWG list
        if (!existingState.Exists &&
            IsPureFederatedSourceLink(effectiveLink) &&
            effectiveLink?.Xrefs is { Count: > 0 })
        {
            return await RegenerateMissingFederatedModelAsync(item, effectiveLink, mode, install, batchPrefix, ct);
        }

        IncrementalRefreshPlan plan = IncrementalRefreshPlanner.PlanRefresh(existingLayers, effectiveLink);

        if (plan.Kind == IncrementalRefreshPlanKind.UpToDate)
        {
            return new DwgRefreshResult
            {
                Ok = true,
                TargetOutputPath = item.TargetOutputPath,
                Message = $"{item.DisplayTargetName} is already up to date.",
                ElapsedMs = 0
            };
        }

        double[]? lockedOrigin = existingState.WorldOriginCad is { } wo
            ? new[] { wo.X, wo.Y, wo.Z }
            : item.Entry.WorldOriginCad;

        var bgRequest = new BackgroundRefreshRequest
        {
            Plan = plan,
            SourceLink = effectiveLink,
            ExistingLayers = existingLayers,
            ExportProfile = effectiveLink?.ExportProfile,
            FixedWorldOriginCad = lockedOrigin,
            PreferredAcadVersion = DwgRefreshService.GetAcadYearString(),
            InstallationOverride = install
        };

        PbExport.IsIndeterminate = true;
        TxtProgressStatus.Text = batchPrefix + (string.IsNullOrWhiteSpace(plan.SummaryText)
            ? $"Refreshing {item.DisplayTargetName} in background..."
            : $"{plan.SummaryText}...");

        IProgress<(int Completed, int Total, string Status)> bgProgress =
            new Progress<(int Completed, int Total, string Status)>(rep =>
            {
                if (rep.Total > 0 && rep.Completed > 0)
                {
                    PbExport.IsIndeterminate = false;
                    PbExport.Value = Math.Clamp((int)Math.Round(10.0 + 75.0 * rep.Completed / rep.Total), 10, 85);
                }
                else
                {
                    PbExport.IsIndeterminate = true;
                }
                TxtProgressStatus.Text = batchPrefix + rep.Status;
            });

        BackgroundRefreshRunResult bgResult = await BackgroundAcCoreRefreshRunner.RunAsync(bgRequest, bgProgress, ct);

        if (bgResult.WasCancelled)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                WasCancelled = true,
                TargetOutputPath = item.TargetOutputPath,
                Message = "Background refresh cancelled.",
                ElapsedMs = bgResult.ElapsedMs
            };
        }

        if (!bgResult.Ok)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = item.TargetOutputPath,
                Message = bgResult.Message,
                ElapsedMs = bgResult.ElapsedMs
            };
        }

        if (bgResult.WasUpToDate)
        {
            return new DwgRefreshResult
            {
                Ok = true,
                TargetOutputPath = item.TargetOutputPath,
                Message = $"{item.DisplayTargetName} is already up to date.",
                ElapsedMs = 0
            };
        }

        PbExport.IsIndeterminate = false;
        PbExport.Value = 90;
        TxtProgressStatus.Text = $"{batchPrefix}Splicing refreshed layer(s) into {item.DisplayTargetName}...";

        return await Task.Run(
            () => DwgRefreshService.CommitBackgroundRefreshResult(item.Entry, bgResult, existingState, password),
            ct);
    }

    private async Task<DwgRefreshResult> RegenerateMissingFederatedModelAsync(
        LinkedModelRowItem item,
        DwgSourceLinkMetadata effectiveLink,
        OutputMode mode,
        AcCoreConsoleInstallation install,
        string batchPrefix,
        CancellationToken ct)
    {
        List<string> dwgPaths = effectiveLink.Xrefs
            .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Path))
            .Select(x => x.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dwgPaths.Count == 0)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = item.TargetOutputPath,
                Message = "No federated source DWG paths are recorded for this model."
            };
        }

        bool includeXrefs = effectiveLink.ExportProfile?.IncludeXrefs ?? false;
        DwgExportProfileSnapshot profile = effectiveLink.ExportProfile?.Clone() ?? new DwgExportProfileSnapshot
        {
            Mode = mode,
            IncludeXrefs = includeXrefs,
            ModelTitle = Path.GetFileNameWithoutExtension(item.TargetOutputPath)
        };
        profile.Mode = mode;
        profile.IncludeXrefs = includeXrefs;
        profile.SelectedXrefNames = null;

        var batchReq = new BackgroundDwgBatchRequest
        {
            DwgPaths = dwgPaths,
            IncludeXrefsInsideDwgs = includeXrefs,
            ExportProfile = profile,
            FixedWorldOriginCad = item.Entry.WorldOriginCad,
            ModelTitle = profile.ModelTitle,
            PreferredAcadVersion = DwgRefreshService.GetAcadYearString(),
            InstallationOverride = install
        };

        PbExport.IsIndeterminate = true;
        TxtProgressStatus.Text = $"{batchPrefix}Regenerating federated model ({dwgPaths.Count} DWGs) in background...";

        IProgress<(int Completed, int Total, string Status)> bgProgress =
            new Progress<(int Completed, int Total, string Status)>(rep =>
            {
                if (rep.Total > 0 && rep.Completed > 0)
                {
                    PbExport.IsIndeterminate = false;
                    PbExport.Value = Math.Clamp((int)Math.Round(10.0 + 75.0 * rep.Completed / rep.Total), 10, 85);
                }
                else
                {
                    PbExport.IsIndeterminate = true;
                }
                TxtProgressStatus.Text = batchPrefix + rep.Status;
            });

        BackgroundDwgBatchResult batch = await BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync(batchReq, bgProgress, ct);
        if (batch.WasCancelled)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                WasCancelled = true,
                TargetOutputPath = item.TargetOutputPath,
                Message = "Background refresh cancelled.",
                ElapsedMs = batch.ElapsedMs
            };
        }
        if (!batch.Ok)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = item.TargetOutputPath,
                Message = batch.Message,
                ElapsedMs = batch.ElapsedMs
            };
        }

        ExportOptions exportOpts = profile.ToExportOptions(item.TargetOutputPath);
        exportOpts.Scope = ExportScope.ProjectMultiDwg;
        exportOpts.Mode = mode;
        exportOpts.IncludeXrefs = includeXrefs;
        exportOpts.IncludeXrefsInMultiDwg = includeXrefs;
        exportOpts.LinkToSourceDwg = true;
        exportOpts.OpenAfterExport = false;
        if (item.Entry.WorldOriginCad is { Length: 3 } wo &&
            double.IsFinite(wo[0]) && double.IsFinite(wo[1]) && double.IsFinite(wo[2]))
        {
            exportOpts.FixedWorldOriginCad = new Vec3d(wo[0], wo[1], wo[2]);
        }

        DwgSourceLinkMetadata? regLink = batch.SourceLink != null
            ? new DwgSourceLinkMetadata
            {
                MasterDwg = null,
                IsFederated = true,
                Xrefs = batch.SourceLink.Xrefs,
                ExportProfile = profile.Clone(),
                LastExportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
            }
            : null;
        exportOpts.SourceLink = regLink;

        PbExport.IsIndeterminate = false;
        PbExport.Value = 90;
        TxtProgressStatus.Text = $"{batchPrefix}Packaging regenerated federated model...";

        ExportResult res = await Task.Run(() => HtmlPackager.ExportFederatedLayers(batch, exportOpts), ct);
        if (regLink != null)
            DwgRefreshService.RegisterExportedLink(res.MainOutputPath, regLink, res.WorldOriginCad);

        return new DwgRefreshResult
        {
            Ok = true,
            Message = $"Regenerated {batch.SucceededDwgCount} federated DWG(s): {res.TotalComponents:N0} components ({res.TotalTriangles:N0} triangles) in {(batch.ElapsedMs + res.ElapsedMs) / 1000.0:F2}s",
            TargetOutputPath = res.MainOutputPath,
            NewExportId = res.ExportId,
            NewSourceLink = regLink,
            TotalComponents = res.TotalComponents,
            TotalTriangles = res.TotalTriangles,
            ElapsedMs = batch.ElapsedMs + res.ElapsedMs
        };
    }

    private string? PromptEncryptedRefreshPassword(string targetModelPath, string? errorMessage)
    {
        var dlg = new RefreshPasswordDialog(targetModelPath, errorMessage)
        {
            Owner = this
        };
        return dlg.ShowDialog() == true ? dlg.EnteredPassword : null;
    }

    private void BtnOpenLinkedViewer_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        if (LvLinkedModels.SelectedItem is not LinkedModelRowItem selected)
            return;

        string target = selected.TargetOutputPath;
        if (Directory.Exists(target))
        {
            string idx = Path.Combine(target, "index.html");
            if (File.Exists(idx)) target = idx;
        }

        if (!File.Exists(target))
        {
            MessageBox.Show(this,
                $"The exported model file was not found on disk:\n{target}\n\nClick 'Refresh Selected' to regenerate it from the source DWG.",
                "Model File Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            OpenModelInViewer(target);
        }
        catch (System.Exception ex)
        {
            MessageBox.Show(this,
                $"Could not open viewer for '{target}':\n{ex.Message}",
                "Viewer Launch Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void BtnUnlinkModel_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        if (LvLinkedModels.SelectedItem is not LinkedModelRowItem selected)
            return;

        MessageBoxResult confirm = MessageBox.Show(this,
            $"Remove '{selected.DisplayTargetName}' from the Linked Models list?\n\nNo exported model files or DWG drawings will be deleted.",
            "Unlink Model",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        new DwgLinkRegistry().RemoveLink(selected.TargetOutputPath);
        ReloadLinkedModels();
        TxtProgressStatus.Text = $"Unlinked '{selected.DisplayTargetName}' from local registry.";
    }

    private static void OpenModelInViewer(string targetPath)
    {
        if (targetPath.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase))
        {
            LaunchDesktopViewer(targetPath);
        }
        else if (targetPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                 targetPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true
            });
        }
        else
        {
            string? folder = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });
            }
        }
    }

    private static string FormatTargetDisplayName(string path, bool exists)
    {
        string fileName = Path.GetFileName(path);
        if (fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        {
            string parentName = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            if (!string.IsNullOrWhiteSpace(parentName))
                fileName = $"{parentName}\\index.html";
        }
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = path;
        return exists ? fileName : $"{fileName} [Missing]";
    }

    private static string FormatIsoUtcToLocal(string? isoUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc))
            return "-";
        if (DateTime.TryParse(isoUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
            return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return isoUtc;
    }

    private static string FormatUtcToLocal(DateTime utc)
    {
        if (utc == default)
            return "-";
        DateTime normalized = utc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(utc, DateTimeKind.Utc)
            : utc.ToUniversalTime();
        return normalized.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string? TryResolveDesktopViewerExe()
    {
        try
        {
            string? assemblyLocation = typeof(ExportDialog).Assembly.Location;
            if (!string.IsNullOrWhiteSpace(assemblyLocation))
            {
                string? pluginDir = Path.GetDirectoryName(assemblyLocation);
                if (!string.IsNullOrWhiteSpace(pluginDir))
                {
                    string bundleCandidate = Path.GetFullPath(
                        Path.Combine(pluginDir, "..", "ViewerApp", "Plant3DViewer.exe"));
                    if (File.Exists(bundleCandidate))
                        return bundleCandidate;
                }
            }
        }
        catch
        {
            // Ignore path resolution errors and fall through to LocalAppData lookup
        }

        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string installedCandidate = Path.Combine(localAppData, "Plant3DViewer", "Plant3DViewer.exe");
                if (File.Exists(installedCandidate))
                    return installedCandidate;
            }
        }
        catch
        {
            // Ignore environment lookup errors
        }

        return null;
    }

    internal static void LaunchDesktopViewer(string p3dViewPath)
    {
        string? viewerExe = TryResolveDesktopViewerExe();
        if (!string.IsNullOrWhiteSpace(viewerExe))
        {
            var psi = new ProcessStartInfo
            {
                FileName = viewerExe,
                WorkingDirectory = Path.GetDirectoryName(viewerExe) ?? string.Empty,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(p3dViewPath);
            Process.Start(psi);
            return;
        }

        // Fallback to registered .p3dview file association (never launches a web browser)
        Process.Start(new ProcessStartInfo
        {
            FileName = p3dViewPath,
            UseShellExecute = true
        });
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        Close();
    }
}
