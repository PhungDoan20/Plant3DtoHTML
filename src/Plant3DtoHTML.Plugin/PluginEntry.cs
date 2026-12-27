using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Windows;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Plugin.Extraction;
using Plant3DtoHTML.Plugin.Links;
using Plant3DtoHTML.Plugin.UI;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCoreApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(Plant3DtoHTML.Plugin.PluginEntry))]
[assembly: CommandClass(typeof(Plant3DtoHTML.Plugin.PluginEntry))]

namespace Plant3DtoHTML.Plugin;

public sealed class PluginEntry : IExtensionApplication
{
    private const string RibbonTabId = "P3D_TO_HTML_TAB";

    private static class GuiHostState
    {
        internal static readonly object PipeServerLock = new();
        internal static DwgRefreshPipeServer? PipeServer;
    }

    public void Initialize()
    {
        // Headless accoreconsole.exe must never load acmgd.dll, AdWindows, WPF, or start a pipe server.
        if (IsHeadlessCoreConsole())
            return;

        InitializeInteractiveGui();
    }

    public void Terminate()
    {
        if (IsHeadlessCoreConsole())
            return;

        TerminateInteractiveGui();
    }

    private static bool IsHeadlessCoreConsole()
    {
        try
        {
            string? procName = Process.GetCurrentProcess().ProcessName;
            if (!string.IsNullOrWhiteSpace(procName) &&
                procName.Contains("accoreconsole", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Ignore process name inspection errors
        }

        try
        {
            return AcCoreApp.MainWindow is null || AcCoreApp.MainWindow.Handle == IntPtr.Zero;
        }
        catch
        {
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializeInteractiveGui()
    {
        // Start per-PID IPC server first so DocumentManager/Ribbon startup quirks can never block it.
        EnsurePipeServerStarted();

        try
        {
            AcApp.DocumentManager?.MdiActiveDocument?.Editor?.WriteMessage(
                "\n[Plant3DtoHTML] Mega-Scale 3D HTML Exporter loaded. Commands: P3D2HTML, P3D2HTMLSEL, P3D2HTMLAREA, P3D2HTMLQUICK, P3D2HTMLREFRESH.\n");
        }
        catch
        {
            // Ignore command-line banner failures during early AutoCAD startup
        }

        try
        {
            if (ComponentManager.Ribbon != null)
            {
                BuildRibbonTab();
            }
            else
            {
                ComponentManager.ItemInitialized += OnComponentManagerItemInitialized;
                AcApp.Idle += OnApplicationIdle;
            }
        }
        catch
        {
            // Never prevent AutoCAD startup if Ribbon initialization is deferred
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TerminateInteractiveGui()
    {
        ComponentManager.ItemInitialized -= OnComponentManagerItemInitialized;
        AcApp.Idle -= OnApplicationIdle;

        lock (GuiHostState.PipeServerLock)
        {
            try { GuiHostState.PipeServer?.Dispose(); } catch { /* ignore */ }
            GuiHostState.PipeServer = null;
        }

        DwgRefreshService.ClearSessionSecrets();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void EnsurePipeServerStarted()
    {
        lock (GuiHostState.PipeServerLock)
        {
            if (GuiHostState.PipeServer is { IsRunning: true })
            {
                GuiHostState.PipeServer.CaptureMainThreadDispatcher();
                return;
            }

            try { GuiHostState.PipeServer?.Dispose(); } catch { /* ignore */ }
            GuiHostState.PipeServer = null;

            try
            {
                var server = new DwgRefreshPipeServer();
                server.Start();
                if (server.IsRunning)
                    GuiHostState.PipeServer = server;
                else
                    server.Dispose();
            }
            catch
            {
                // Gracefully ignore IPC startup errors; never disrupt AutoCAD startup
            }
        }
    }

    private void OnComponentManagerItemInitialized(object? sender, RibbonItemEventArgs e)
    {
        EnsurePipeServerStarted();
        if (ComponentManager.Ribbon != null)
        {
            ComponentManager.ItemInitialized -= OnComponentManagerItemInitialized;
            BuildRibbonTab();
        }
    }

    private void OnApplicationIdle(object? sender, EventArgs e)
    {
        EnsurePipeServerStarted();
        if (ComponentManager.Ribbon != null)
        {
            AcApp.Idle -= OnApplicationIdle;
            BuildRibbonTab();
        }
    }

    private static void BuildRibbonTab()
    {
        try
        {
            RibbonControl? ribbon = ComponentManager.Ribbon;
            if (ribbon == null) return;

            foreach (RibbonTab existing in ribbon.Tabs)
            {
                if (string.Equals(existing.Id, RibbonTabId, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            var tab = new RibbonTab
            {
                Title = "P3D HTML",
                Id = RibbonTabId
            };
            ribbon.Tabs.Add(tab);

            var panelSource = new RibbonPanelSource
            {
                Title = "3D HTML Viewer Export"
            };
            var panel = new RibbonPanel
            {
                Source = panelSource
            };
            tab.Panels.Add(panel);

            panelSource.Items.Add(CreateRibbonButton(
                "Export 3D\nModel",
                "P3D2HTML ",
                "Open the Plant 3D Viewer Export Dialog (supports Offline Secure Desktop .p3dview with optional AES-256 encryption, Single HTML, Chunked Folder, and XREFs)."));

            panelSource.Items.Add(new RibbonSeparator());

            panelSource.Items.Add(CreateRibbonButton(
                "Export\nSelection",
                "P3D2HTMLSEL ",
                "Select specific 3D objects or lines and export them to an Offline Secure Desktop (.p3dview) or HTML 3D Viewer."));

            panelSource.Items.Add(CreateRibbonButton(
                "Export Area\n(.p3dweb)",
                "P3D2HTMLAREA ",
                "Export current drawing or discipline as a compact .p3dweb package that can be appended into Plant3DViewer.exe or any HTML Viewer (Navisworks Append)."));

            panelSource.Items.Add(CreateRibbonButton(
                "One-Click\nQuick .p3dview",
                "P3D2HTMLQUICK ",
                "Immediately export the entire drawing (including XREFs) to an Offline Secure Desktop Model (.p3dview) and launch Plant3DViewer.exe."));

            panelSource.Items.Add(new RibbonSeparator());

            panelSource.Items.Add(CreateRibbonButton(
                "Refresh\nLinked",
                "P3D2HTMLREFRESH ",
                "Inspect linked source DWG/XREF changes and refresh exported 3D models while preserving 3D Pins, Viewpoints, Redlines, and Appended packages."));
        }
        catch
        {
            // Ignore Ribbon layout exceptions in headless/accoreconsole runs
        }
    }

    private static RibbonButton CreateRibbonButton(string text, string commandMacro, string tooltip)
    {
        return new RibbonButton
        {
            Text = text,
            ShowText = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            CommandParameter = commandMacro,
            CommandHandler = new RibbonMacroCommandHandler(),
            ToolTip = tooltip
        };
    }

    [CommandMethod("P3D2HTML", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public static void CommandExportDialog()
    {
        EnsurePipeServerStarted();
        Document? doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        ObjectId[]? pickSet = TryGetImpliedSelection(doc.Editor);
        var dlg = new ExportDialog(doc, pickSet, OutputMode.DesktopPackage);
        AcApp.ShowModalWindow(dlg);
    }

    [CommandMethod("P3D2HTMLSEL", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public static void CommandExportSelection()
    {
        EnsurePipeServerStarted();
        Document? doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        ObjectId[]? sel = TryGetImpliedSelection(doc.Editor);
        if (sel == null || sel.Length == 0)
        {
            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\nSelect Plant 3D / 3D CAD objects to export: "
            };
            PromptSelectionResult psr = doc.Editor.GetSelection(pso);
            if (psr.Status == PromptStatus.OK && psr.Value != null)
            {
                sel = psr.Value.GetObjectIds();
            }
        }

        var dlg = new ExportDialog(doc, sel, OutputMode.DesktopPackage);
        AcApp.ShowModalWindow(dlg);
    }

    [CommandMethod("P3D2HTMLAREA", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public static void CommandExportAreaPackage()
    {
        EnsurePipeServerStarted();
        Document? doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        ObjectId[]? pickSet = TryGetImpliedSelection(doc.Editor);
        var dlg = new ExportDialog(doc, pickSet, OutputMode.AreaPackage);
        AcApp.ShowModalWindow(dlg);
    }

    [CommandMethod("P3D2HTMLREFRESH", CommandFlags.Session)]
    public static void CommandRefreshLinked()
    {
        EnsurePipeServerStarted();
        Document? doc = AcApp.DocumentManager.MdiActiveDocument;
        var dlg = new ExportDialog(doc, null, OutputMode.DesktopPackage, openLinkedTab: true);
        AcApp.ShowModalWindow(dlg);
    }

    /// <summary>
    /// Dialog-free instant export command (can also be scripted or invoked via MCP / batch scripts!).
    /// </summary>
    [CommandMethod("P3D2HTMLQUICK", CommandFlags.Modal)]
    public static void CommandQuickExport()
    {
        EnsurePipeServerStarted();
        Document? doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;

        string stem = Path.GetFileNameWithoutExtension(doc.Name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "Plant3D_Model";
        string dir = Path.GetDirectoryName(doc.Name) ?? "";
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        string outPath = Path.Combine(dir, stem + "_3DViewer.p3dview");
        var options = new ExportOptions
        {
            Scope = ExportScope.FullDrawing,
            Mode = OutputMode.DesktopPackage,
            Quality = QualityPreset.Balanced,
            IncludeXrefs = true,
            EnableInstancing = true,
            IncludeInsulation = true,
            IncludeFasteners = false,
            IncludeGenericAndProxy = true,
            ModelTitle = stem,
            OutputPath = outPath,
            LinkToSourceDwg = true,
            OpenAfterExport = true
        };

        try
        {
            doc.Editor.WriteMessage($"\n[Plant3DtoHTML] Extracting 3D model from '{doc.Name}'...");
            LayeredExtractionResult layered = DrawingTraverser.ExtractLayeredScenes(
                doc, options, null, null, null, null, null, CancellationToken.None);
            if (layered.TotalExtractedComponents == 0)
            {
                doc.Editor.WriteMessage("\n[Plant3DtoHTML] No visible 3D components found.\n");
                return;
            }

            ExportResult res = HtmlPackager.ExportLayered(layered.ExtractedLayers, layered.SourceLink, options);
            DwgRefreshService.RegisterExportedLink(res.MainOutputPath, layered.SourceLink, res.WorldOriginCad);
            doc.Editor.WriteMessage(
                $"\n[Plant3DtoHTML] Exported {res.TotalComponents:N0} components ({res.TotalTriangles:N0} triangles, " +
                $"{layered.ExtractedLayers.Count} layer{(layered.ExtractedLayers.Count == 1 ? "" : "s")}) " +
                $"to '{res.MainOutputPath}' ({res.OutputBytes / 1024.0:F1} KB) in {res.ElapsedMs} ms.\n");

            if (File.Exists(res.MainOutputPath))
            {
                try
                {
                    ExportDialog.LaunchDesktopViewer(res.MainOutputPath);
                }
                catch (System.Exception launchEx)
                {
                    doc.Editor.WriteMessage($"\n[Plant3DtoHTML] Warning: Export succeeded, but could not launch Plant3DViewer.exe: {launchEx.Message}\n");
                }
            }
        }
        catch (System.Exception ex)
        {
            doc.Editor.WriteMessage($"\n[Plant3DtoHTML] Error: {ex.Message}\n");
        }
    }

    private static ObjectId[]? TryGetImpliedSelection(Editor ed)
    {
        try
        {
            PromptSelectionResult implied = ed.SelectImplied();
            if (implied.Status == PromptStatus.OK && implied.Value != null && implied.Value.Count > 0)
            {
                return implied.Value.GetObjectIds();
            }
        }
        catch { /* ignore */ }
        return null;
    }
}

internal sealed class RibbonMacroCommandHandler : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
        if (parameter is RibbonButton btn && btn.CommandParameter is string cmd && !string.IsNullOrWhiteSpace(cmd))
        {
            Document? doc = AcApp.DocumentManager.MdiActiveDocument;
            doc?.SendStringToExecute(cmd, true, false, true);
        }
    }
}
