using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Plugin.Extraction;
using Plant3DtoHTML.Plugin.Links;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using WpfVisibility = System.Windows.Visibility;

namespace Plant3DtoHTML.Plugin.UI;

internal sealed class ManagedLayerRowItem : INotifyPropertyChanged
{
    private static readonly SolidColorBrush NormalNameBrush = CreateFrozenBrush(0x1E, 0x1E, 0x1E);
    private static readonly SolidColorBrush AddedNameBrush = CreateFrozenBrush(0x15, 0x65, 0x34);
    private static readonly SolidColorBrush RemovedNameBrush = CreateFrozenBrush(0x88, 0x88, 0x88);
    private static readonly SolidColorBrush ExistingRoleBrush = CreateFrozenBrush(0x37, 0x41, 0x51);
    private static readonly SolidColorBrush NewRoleBrush = CreateFrozenBrush(0x15, 0x65, 0x34);
    private static readonly SolidColorBrush RemoveRoleBrush = CreateFrozenBrush(0xB4, 0x23, 0x18);

    private bool _markedForRemoval;

    public bool IsExisting { get; init; }
    public string LayerKey { get; init; } = string.Empty;
    public string BaseRoleLabel { get; init; } = "DWG";
    public string DisplayName { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public string DetailText { get; init; } = string.Empty;
    public int ChunkCount { get; init; }
    public bool CountsAsExistingGeometry { get; init; }

    public bool MarkedForRemoval
    {
        get => _markedForRemoval;
        set
        {
            if (_markedForRemoval != value)
            {
                _markedForRemoval = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MarkedForRemoval)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RoleLabel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RoleBrush)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NameBrush)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NameDecorations)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionButtonText)));
            }
        }
    }

    public string RoleLabel => !IsExisting
        ? "+ New"
        : (MarkedForRemoval ? "Remove" : BaseRoleLabel);

    public Brush RoleBrush => !IsExisting
        ? NewRoleBrush
        : (MarkedForRemoval ? RemoveRoleBrush : ExistingRoleBrush);

    public Brush NameBrush => !IsExisting
        ? AddedNameBrush
        : (MarkedForRemoval ? RemovedNameBrush : NormalNameBrush);

    public TextDecorationCollection? NameDecorations =>
        IsExisting && MarkedForRemoval ? TextDecorations.Strikethrough : null;

    public string FullPathDisplay => string.IsNullOrWhiteSpace(FullPath) ? "(Embedded geometry)" : FullPath;

    public string ActionButtonText => IsExisting
        ? (MarkedForRemoval ? "Undo" : "Remove")
        : "Remove";

    public event PropertyChangedEventHandler? PropertyChanged;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

internal sealed class ProjectPickerDwgItem : INotifyPropertyChanged
{
    private static readonly SolidColorBrush NormalBrush = CreateFrozenBrush(0x1E, 0x1E, 0x1E);
    private static readonly SolidColorBrush DisabledBrush = CreateFrozenBrush(0x88, 0x88, 0x88);

    private bool _isSelected;
    private bool _isAlreadyInModel;

    public required DiscoveredProjectDwg Source { get; init; }
    public string FullPath => Source.FullPath;
    public string RelativeDisplayPath => Source.RelativeDisplayPath;
    public string FormattedSize => PlantProjectDwgDiscoverer.FormatFileSize(Source.FileSizeBytes);

    public bool IsAlreadyInModel
    {
        get => _isAlreadyInModel;
        set
        {
            if (_isAlreadyInModel != value)
            {
                _isAlreadyInModel = value;
                if (value) _isSelected = false;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAlreadyInModel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelect)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayBrush)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusSuffix)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public bool CanSelect => !IsAlreadyInModel;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!CanSelect) value = false;
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public Brush DisplayBrush => CanSelect ? NormalBrush : DisabledBrush;

    public string StatusSuffix
    {
        get
        {
            if (IsAlreadyInModel) return "(Already in model)";
            return Source.IsActiveDrawing ? "(Active)" : string.Empty;
        }
    }

    public string ToolTipText => Source.IsFromProject
        ? $"{Source.FullPath}\nPlant 3D Project Drawing • {FormattedSize}"
        : $"{Source.FullPath}\n{FormattedSize}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public partial class ManageLinkedDwgsDialog : Window
{
    private readonly string? _activeDwgPath;
    private readonly List<ProjectPickerDwgItem> _allPickerItems = new();
    private bool _pickerDiscovered;

    private ObservableCollection<ManagedLayerRowItem> LayerRows { get; } = new();
    private ObservableCollection<ProjectPickerDwgItem> FilteredPickerItems { get; } = new();

    public IReadOnlyList<string> LayerKeysToRemove { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> NewDwgPathsToAdd { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> RemainingExistingDwgPaths { get; private set; } = Array.Empty<string>();
    public bool IncludeXrefsForNewDwgs { get; private set; }

    internal ManageLinkedDwgsDialog(
        string targetModelPath,
        DwgRefreshService.ModelLayerInspection inspection,
        string? activeDwgPath)
    {
        InitializeComponent();
        ArgumentNullException.ThrowIfNull(inspection);

        _activeDwgPath = activeDwgPath;
        LvModelLayers.ItemsSource = LayerRows;
        ListPickerDwgs.ItemsSource = FilteredPickerItems;

        string targetName = Path.GetFileName(targetModelPath);
        if (string.IsNullOrWhiteSpace(targetName))
            targetName = inspection.ModelTitle;
        TxtTargetModelName.Text = targetName;
        TxtTargetModelName.ToolTip = targetModelPath;

        CbIncludeXrefsNewDwgs.IsChecked = inspection.SourceLink?.ExportProfile?.IncludeXrefs ?? false;

        PopulateExistingLayers(inspection);
        UpdateValidationAndSummary();
    }

    private void PopulateExistingLayers(DwgRefreshService.ModelLayerInspection inspection)
    {
        LayerRows.Clear();

        if (!inspection.IsLegacySingleBlob && inspection.SourceLayers.Count > 0)
        {
            foreach (P3dViewSourceLayer layer in inspection.SourceLayers)
            {
                if (layer == null) continue;
                string role = ResolveLayerRoleLabel(layer, inspection.SourceLink);
                string displayName = !string.IsNullOrWhiteSpace(layer.SourceName)
                    ? layer.SourceName
                    : (!string.IsNullOrWhiteSpace(layer.SourceDwgPath)
                        ? Path.GetFileName(layer.SourceDwgPath)
                        : layer.LayerKey);

                string detail = layer.ComponentCount > 0
                    ? $"{layer.ComponentCount:N0} part{(layer.ComponentCount == 1 ? "" : "s")}"
                    : (layer.ChunkCount > 0 ? $"{layer.ChunkCount} chunk{(layer.ChunkCount == 1 ? "" : "s")}" : "(0 parts)");

                LayerRows.Add(new ManagedLayerRowItem
                {
                    IsExisting = true,
                    LayerKey = layer.LayerKey,
                    BaseRoleLabel = role,
                    DisplayName = displayName,
                    FullPath = layer.SourceDwgPath ?? string.Empty,
                    DetailText = detail,
                    ChunkCount = layer.ChunkCount,
                    CountsAsExistingGeometry = layer.ChunkCount > 0
                });
            }
        }
        else
        {
            bool hasMaster = inspection.SourceLink?.MasterDwg != null &&
                             !string.IsNullOrWhiteSpace(inspection.SourceLink.MasterDwg.Path);
            string baseKey = hasMaster ? IncrementalRefreshPlanner.HostLayerKey : P3dViewContainer.LegacyBaseLayerKey;
            string basePath = hasMaster ? inspection.SourceLink!.MasterDwg!.Path : string.Empty;
            string baseName = hasMaster
                ? (!string.IsNullOrWhiteSpace(inspection.SourceLink!.MasterDwg!.Name)
                    ? inspection.SourceLink.MasterDwg.Name
                    : Path.GetFileName(basePath))
                : (string.IsNullOrWhiteSpace(inspection.ModelTitle) ? "Base Model" : inspection.ModelTitle);

            LayerRows.Add(new ManagedLayerRowItem
            {
                IsExisting = true,
                LayerKey = baseKey,
                BaseRoleLabel = hasMaster ? "Master" : "Base",
                DisplayName = baseName,
                FullPath = basePath,
                DetailText = inspection.TotalComponents > 0
                    ? $"{inspection.TotalComponents:N0} parts"
                    : "Base geometry",
                ChunkCount = 1,
                CountsAsExistingGeometry = true
            });
        }
    }

    private static string ResolveLayerRoleLabel(P3dViewSourceLayer layer, DwgSourceLinkMetadata? sourceLink)
    {
        if (IncrementalRefreshPlanner.IsHostLayer(layer))
            return "Master";
        if (IncrementalRefreshPlanner.IsFederatedLayer(layer))
            return "DWG";
        if (string.Equals(layer.LayerKey, P3dViewContainer.LegacyBaseLayerKey, StringComparison.OrdinalIgnoreCase))
            return "Base";
        if (sourceLink?.IsFederated == true &&
            (sourceLink.MasterDwg == null || string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path)))
        {
            return "DWG";
        }
        return "XREF";
    }

    private void BtnToggleRemoveLayer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ManagedLayerRowItem row)
            return;

        if (!row.IsExisting)
        {
            LayerRows.Remove(row);
        }
        else
        {
            row.MarkedForRemoval = !row.MarkedForRemoval;
        }

        UpdateValidationAndSummary();
    }

    private void BtnAddExternalDwg_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Select DWG File(s) to Add to Linked Model",
            Filter = "AutoCAD Drawing (*.dwg)|*.dwg",
            Multiselect = true,
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(_activeDwgPath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(_activeDwgPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    ofd.InitialDirectory = dir;
            }
            catch { /* ignore */ }
        }

        if (ofd.ShowDialog(this) != true || ofd.FileNames == null || ofd.FileNames.Length == 0)
            return;

        foreach (string file in ofd.FileNames)
        {
            DiscoveredProjectDwg? item = PlantProjectDwgDiscoverer.CreateFromFilePath(file, _activeDwgPath);
            if (item != null)
                AddOrRestoreDwgPath(item.FullPath, item.RelativeDisplayPath, item.FileSizeBytes);
        }

        UpdateValidationAndSummary();
    }

    private void BtnAddFromProject_Click(object sender, RoutedEventArgs e)
    {
        if (!_pickerDiscovered)
        {
            _pickerDiscovered = true;
            List<DiscoveredProjectDwg> discovered = PlantProjectDwgDiscoverer.DiscoverProjectDwgs(
                _activeDwgPath,
                out string? projectName,
                out bool isFromProject);

            _allPickerItems.Clear();
            foreach (DiscoveredProjectDwg dwg in discovered)
            {
                var item = new ProjectPickerDwgItem { Source = dwg };
                item.PropertyChanged += OnPickerItemPropertyChanged;
                _allPickerItems.Add(item);
            }

            TxtPickerSourceInfo.Text = isFromProject
                ? (!string.IsNullOrWhiteSpace(projectName) ? $"Project: {projectName}" : "Plant 3D Project")
                : "Active Folder";
        }

        if (_allPickerItems.Count == 0)
        {
            MessageBox.Show(this,
                "No .dwg drawings were discovered in the active Plant 3D project or folder.\nUse '+ Add DWG...' to browse for files directly.",
                "No Project DWGs Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        RefreshPickerAvailability();
        ApplyPickerFilter();
        PanelMainLayers.Visibility = WpfVisibility.Collapsed;
        PanelProjectPicker.Visibility = WpfVisibility.Visible;
        BtnApply.IsEnabled = false;
        TxtPickerFilter.Focus();
    }

    private void RefreshPickerAvailability()
    {
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ManagedLayerRowItem row in LayerRows)
        {
            if (row.IsExisting && row.MarkedForRemoval)
                continue;
            if (!string.IsNullOrWhiteSpace(row.FullPath))
                activePaths.Add(DrawingTraverser.NormalizePathKey(row.FullPath));
        }

        foreach (ProjectPickerDwgItem item in _allPickerItems)
        {
            string norm = DrawingTraverser.NormalizePathKey(item.FullPath);
            item.IsAlreadyInModel = activePaths.Contains(norm);
            item.IsSelected = false;
        }

        UpdatePickerSelectionCount();
    }

    private void ApplyPickerFilter()
    {
        string query = TxtPickerFilter.Text?.Trim() ?? string.Empty;
        TxtPickerFilterHint.Visibility = string.IsNullOrEmpty(query) ? WpfVisibility.Visible : WpfVisibility.Collapsed;

        FilteredPickerItems.Clear();
        foreach (ProjectPickerDwgItem item in _allPickerItems)
        {
            if (string.IsNullOrEmpty(query) ||
                item.RelativeDisplayPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPickerItems.Add(item);
            }
        }

        TxtPickerEmpty.Visibility = FilteredPickerItems.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
    }

    private void OnPickerItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectPickerDwgItem.IsSelected))
            UpdatePickerSelectionCount();
    }

    private void UpdatePickerSelectionCount()
    {
        int selected = _allPickerItems.Count(i => i.IsSelected && i.CanSelect);
        TxtPickerSelectionCount.Text = selected == 1
            ? "1 DWG selected to add"
            : $"{selected} DWGs selected to add";
        BtnPickerAddSelected.IsEnabled = selected > 0;
    }

    private void TxtPickerFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyPickerFilter();
    }

    private void BtnPickerAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (ProjectPickerDwgItem item in FilteredPickerItems)
        {
            if (item.CanSelect)
                item.IsSelected = true;
        }
        UpdatePickerSelectionCount();
    }

    private void BtnPickerNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (ProjectPickerDwgItem item in FilteredPickerItems)
        {
            if (item.CanSelect)
                item.IsSelected = false;
        }
        UpdatePickerSelectionCount();
    }

    private void BtnPickerAddSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (ProjectPickerDwgItem item in _allPickerItems)
        {
            if (item.IsSelected && item.CanSelect)
            {
                AddOrRestoreDwgPath(item.FullPath, item.RelativeDisplayPath, item.Source.FileSizeBytes);
            }
        }

        CloseProjectPicker();
        UpdateValidationAndSummary();
    }

    private void BtnPickerBack_Click(object sender, RoutedEventArgs e)
    {
        CloseProjectPicker();
        UpdateValidationAndSummary();
    }

    private void CloseProjectPicker()
    {
        PanelProjectPicker.Visibility = WpfVisibility.Collapsed;
        PanelMainLayers.Visibility = WpfVisibility.Visible;
    }

    private void AddOrRestoreDwgPath(string fullPath, string displayName, long fileSizeBytes)
    {
        string norm = DrawingTraverser.NormalizePathKey(fullPath);

        // If it matches an existing layer, unmark removal if removed; otherwise ignore duplicate
        foreach (ManagedLayerRowItem row in LayerRows)
        {
            if (string.IsNullOrWhiteSpace(row.FullPath))
                continue;
            if (string.Equals(DrawingTraverser.NormalizePathKey(row.FullPath), norm, StringComparison.OrdinalIgnoreCase))
            {
                if (row.IsExisting && row.MarkedForRemoval)
                    row.MarkedForRemoval = false;
                return;
            }
        }

        LayerRows.Add(new ManagedLayerRowItem
        {
            IsExisting = false,
            LayerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(fullPath),
            BaseRoleLabel = "DWG",
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(fullPath) : displayName,
            FullPath = fullPath,
            DetailText = PlantProjectDwgDiscoverer.FormatFileSize(fileSizeBytes),
            ChunkCount = 0,
            CountsAsExistingGeometry = false
        });
    }

    private void UpdateValidationAndSummary()
    {
        int existingTotal = 0;
        int removedCount = 0;
        int remainingExistingGeomCount = 0;
        int addedCount = 0;

        foreach (ManagedLayerRowItem row in LayerRows)
        {
            if (row.IsExisting)
            {
                existingTotal++;
                if (row.MarkedForRemoval)
                    removedCount++;
                else if (row.CountsAsExistingGeometry)
                    remainingExistingGeomCount++;
            }
            else
            {
                addedCount++;
            }
        }

        int finalCount = (existingTotal - removedCount) + addedCount;
        TxtLayerCountSummary.Text = $"{finalCount} layer{(finalCount == 1 ? "" : "s")} ({addedCount} added, {removedCount} removed)";

        bool hasRemainingGeometry = (remainingExistingGeomCount + addedCount) > 0;
        bool hasChanges = removedCount > 0 || addedCount > 0;

        BannerValidationError.Visibility = hasRemainingGeometry ? WpfVisibility.Collapsed : WpfVisibility.Visible;

        if (!hasRemainingGeometry)
        {
            TxtPendingActionSummary.Text = "At least one geometry layer must remain in the model.";
        }
        else if (!hasChanges)
        {
            TxtPendingActionSummary.Text = "No changes pending.";
        }
        else if (addedCount == 0)
        {
            TxtPendingActionSummary.Text =
                $"Will splice out {removedCount} layer{(removedCount == 1 ? "" : "s")} immediately (< 10 ms, 0 AutoCAD calls).";
        }
        else if (removedCount == 0)
        {
            TxtPendingActionSummary.Text =
                $"Will extract {addedCount} newly added DWG{(addedCount == 1 ? "" : "s")} in background and splice into model.";
        }
        else
        {
            TxtPendingActionSummary.Text =
                $"Will extract {addedCount} newly added DWG{(addedCount == 1 ? "" : "s")} in background and remove {removedCount} existing layer{(removedCount == 1 ? "" : "s")}.";
        }

        bool pickerOpen = PanelProjectPicker.Visibility == WpfVisibility.Visible;
        BtnApply.IsEnabled = !pickerOpen && hasChanges && hasRemainingGeometry;
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        var keysToRemove = new List<string>();
        var newPaths = new List<string>();
        var remainingPaths = new List<string>();
        int remainingExistingGeomCount = 0;

        foreach (ManagedLayerRowItem row in LayerRows)
        {
            if (row.IsExisting)
            {
                if (row.MarkedForRemoval)
                {
                    if (!string.IsNullOrWhiteSpace(row.LayerKey))
                        keysToRemove.Add(row.LayerKey);
                }
                else
                {
                    if (row.CountsAsExistingGeometry)
                        remainingExistingGeomCount++;
                    if (!string.IsNullOrWhiteSpace(row.FullPath))
                        remainingPaths.Add(row.FullPath);
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(row.FullPath))
                    newPaths.Add(row.FullPath);
            }
        }

        if (remainingExistingGeomCount + newPaths.Count == 0)
        {
            BannerValidationError.Visibility = WpfVisibility.Visible;
            return;
        }

        LayerKeysToRemove = keysToRemove;
        NewDwgPathsToAdd = newPaths;
        RemainingExistingDwgPaths = remainingPaths;
        IncludeXrefsForNewDwgs = CbIncludeXrefsNewDwgs.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
