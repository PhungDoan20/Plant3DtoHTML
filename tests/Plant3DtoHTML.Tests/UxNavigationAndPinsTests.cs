using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Xunit;

namespace Plant3DtoHTML.Tests;

public sealed class UxNavigationAndPinsTests : IDisposable
{
    private readonly string _tempDir;

    public UxNavigationAndPinsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "P3D_UxNavPins_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient headless browser profile cleanup locks
        }
    }

    private static string? FindHeadlessBrowser() =>
        new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

    private static RawSceneData BuildPlantTestScene()
    {
        double mpu = CoordinateConverter.GetMetersPerUnit(DrawingUnit.Millimeters);
        var raw = new RawSceneData
        {
            ModelTitle = "Unit200 Nav & Pins Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = mpu
        };

        var pipe1 = new ComponentRecord
        {
            CompId = 1,
            SourceModel = "Master_Piping.dwg",
            Category = "Piping",
            LineNumber = "200-P-101",
            Size = "250",
            Spec = "CS150",
            Service = "Process",
            PartType = "Pipe",
            Tag = "P-2001",
            ColorRgb = 0x3b82f6
        };
        pipe1.Properties["Handle"] = "A10F";
        raw.Components.Add(pipe1);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(-4000, 0, 2000),
            EndCad = new Vec3d(4000, 0, 2000),
            OuterRadiusCad = 220,
            InsulationRadiusCad = 270
        });

        var pipe2 = new ComponentRecord
        {
            CompId = 2,
            SourceModel = "Master_Piping.dwg",
            Category = "Piping",
            LineNumber = "200-P-102",
            Size = "200",
            Spec = "SS300",
            Service = "Steam",
            PartType = "Pipe",
            Tag = "P-2002",
            ColorRgb = 0x10b981
        };
        pipe2.Properties["Handle"] = "B20E";
        raw.Components.Add(pipe2);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 2,
            StartCad = new Vec3d(-3000, 2400, 3200),
            EndCad = new Vec3d(3000, 2400, 3200),
            OuterRadiusCad = 180
        });

        var pipe3 = new ComponentRecord
        {
            CompId = 3,
            SourceModel = "Master_Piping.dwg",
            Category = "Piping",
            LineNumber = "200-P-103",
            Size = "200",
            Spec = "CS150",
            Service = "Cooling",
            PartType = "Pipe",
            Tag = "P-2003",
            ColorRgb = 0xf59e0b
        };
        pipe3.Properties["Handle"] = "C30D";
        raw.Components.Add(pipe3);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 3,
            StartCad = new Vec3d(0, -2400, 1200),
            EndCad = new Vec3d(0, 2400, 1200),
            OuterRadiusCad = 160
        });

        return raw;
    }

    private string ExportTestHtmlWithScript(string fileName, string testScriptBody)
    {
        string htmlPath = Path.Combine(_tempDir, fileName);
        HtmlPackager.Export(BuildPlantTestScene(), new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlPath,
            ModelTitle = "Unit200 Nav & Pins Test"
        });

        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
        string injected = $$"""
<script>
(function() {
  const bootErrors = [];
  window.addEventListener("error", (ev) => {
    bootErrors.push("ERR:" + (ev.message || ev));
    document.title = "UX_E2E_ERR:" + (ev.message || ev);
  });
  window.addEventListener("unhandledrejection", (ev) => {
    const msg = ev.reason && ev.reason.message ? ev.reason.message : String(ev.reason);
    bootErrors.push("REJ:" + msg);
    document.title = "UX_E2E_REJ:" + msg;
  });

  function sleep(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
  }

  async function waitForReady() {
    for (let tick = 0; tick < 250; tick++) {
      await sleep(15);
      const app = window.P3D && window.P3D.app;
      const overlay = document.getElementById("loading-overlay");
      if (app && app.store && app.store.components.length >= 4 && overlay && overlay.style.display === "none") {
        return app;
      }
    }
    throw new Error("Timed out waiting for viewer boot");
  }

  function renderNow(app) {
    app.cameraCtrl.update(0.016);
    if (app.sectionGizmo) app.sectionGizmo.updateScaleForCamera();
    app.sceneMgr.render();
    app.ui._update3DOverlayPositions();
  }

  function pipeMidGl(store, compId) {
    const p = store.pipes.find((x) => x.compId === compId);
    if (!p) throw new Error("Pipe not found for compId " + compId);
    return new THREE.Vector3(
      0.5 * (p.start[0] + p.end[0]),
      0.5 * (p.start[1] + p.end[1]),
      0.5 * (p.start[2] + p.end[2])
    );
  }

  function projectToClient(app, worldPt) {
    const rect = app.sceneMgr.canvas.getBoundingClientRect();
    const cam = app.sceneMgr.camera;
    cam.updateMatrixWorld();
    const ndc = worldPt.clone().project(cam);
    return {
      x: rect.left + (ndc.x * 0.5 + 0.5) * rect.width,
      y: rect.top + (-ndc.y * 0.5 + 0.5) * rect.height,
      ndc,
      rect
    };
  }

  async function runHarness() {
    const out = { ok: false, checks: {}, errors: [] };
    function assert(name, cond, detail) {
      out.checks[name] = !!cond;
      if (!cond) {
        out.errors.push(name + (detail !== undefined ? ": " + JSON.stringify(detail) : ""));
      }
    }
    try {
      const app = await waitForReady();
      app.ui._settleCameraTransitionIfActive();
      renderNow(app);
      {{testScriptBody}}
      if (bootErrors.length > 0) {
        out.errors.push("BOOT_ERRORS: " + JSON.stringify(bootErrors));
      }
      out.ok = out.errors.length === 0;
    } catch (err) {
      out.errors.push("EXCEPTION: " + (err && err.stack ? err.stack : String(err)));
      out.ok = false;
    }
    const el = document.createElement("pre");
    el.id = "ux-e2e-result";
    el.textContent = JSON.stringify(out);
    document.body.appendChild(el);
    document.title = out.ok ? "UX_E2E_PASS" : "UX_E2E_FAIL";
  }

  runHarness();
})();
</script>
""";

        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        Assert.True(bodyEnd > 0, "Expected </body> in packaged viewer HTML");
        html = html.Insert(bodyEnd, injected);
        File.WriteAllText(htmlPath, html, Encoding.UTF8);
        return htmlPath;
    }

    private async Task<JsonDocument> RunHeadlessWebGl2TestAsync(string htmlPath, string profileName, int width = 1440, int height = 900)
    {
        string? browserExe = FindHeadlessBrowser();
        Assert.NotNull(browserExe);

        string profileDir = Path.Combine(_tempDir, profileName);
        Directory.CreateDirectory(profileDir);

        var psi = new ProcessStartInfo
        {
            FileName = browserExe!,
            Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size={width},{height} --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=18000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);

        Task<string> outTask = proc!.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw new TimeoutException($"Headless browser timed out for {Path.GetFileName(htmlPath)}");
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }
        }

        string domOut = await outTask;
        string errOut = await errTask;

        const string markerStart = "<pre id=\"ux-e2e-result\">";
        int idxStart = domOut.IndexOf(markerStart, StringComparison.OrdinalIgnoreCase);
        int tStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
        int tEnd = tStart >= 0 ? domOut.IndexOf("</title>", tStart, StringComparison.OrdinalIgnoreCase) : -1;
        string pageTitle = (tStart >= 0 && tEnd > tStart) ? domOut[tStart..(tEnd + 8)] : "NO_TITLE";
        Assert.True(idxStart >= 0, $"Missing #ux-e2e-result in DOM (title={pageTitle}, domLen={domOut.Length}, stderr={errOut})");
        int jsonStart = idxStart + markerStart.Length;
        int idxEnd = domOut.IndexOf("</pre>", jsonStart, StringComparison.OrdinalIgnoreCase);
        Assert.True(idxEnd > jsonStart, "Malformed #ux-e2e-result block");

        string encodedJson = domOut[jsonStart..idxEnd];
        string json = System.Net.WebUtility.HtmlDecode(encodedJson);
        return JsonDocument.Parse(json);
    }

    private static void AssertHarnessPassed(JsonDocument resultDoc)
    {
        JsonElement root = resultDoc.RootElement;
        bool ok = root.TryGetProperty("ok", out JsonElement okProp) && okProp.GetBoolean();
        if (!ok)
        {
            string pretty = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            Assert.Fail("Headless WebGL2 E2E test failed:\n" + pretty);
        }
    }

    [Fact]
    public async Task CursorPivotOrbit_HeadlessWebGL2_ZeroJump_DistanceInvariant_DotLifecycle_ClickCost_AndEmptyBgFallback()
    {
        if (FindHeadlessBrowser() == null)
            return;

        string script = """
      const { store, sceneMgr, cameraCtrl, picker, ui } = app;
      const canvas = sceneMgr.canvas;

      // Read Pipe #1 actual WebGL centerline midpoint (accounts for auto-centered worldOriginCad)
      const p1Mid = pipeMidGl(store, 1);
      const pipePickTarget = p1Mid.clone().add(new THREE.Vector3(0.5, 0, 0));

      // Frame Pipe #1 cleanly in Perspective Orbit mode
      cameraCtrl.setProjectionMode("perspective");
      cameraCtrl.setMode("orbit");
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(5.5, 2.2, 6.8));
      cameraCtrl.target.copy(p1Mid);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      const pipeProj = projectToClient(app, pipePickTarget);
      const pickedId = picker.pickComponentIdAt(pipeProj.x, pipeProj.y);
      assert("pipe_gpu_pick_valid", pickedId === 1, { pickedId, pipeProj: [pipeProj.x, pipeProj.y], pipePickTarget: pipePickTarget.toArray() });

      // Wrap onPickOrbitPivot to count exact pivot pick invocations
      let pivotPickCalls = 0;
      const origPickPivot = cameraCtrl.onPickOrbitPivot;
      cameraCtrl.onPickOrbitPivot = (cx, cy) => {
        pivotPickCalls++;
        return origPickPivot(cx, cy);
      };

      const dotEl = document.getElementById("orbit-pivot-dot");
      assert("pivot_dot_exists", !!dotEl);
      assert("pivot_dot_hidden_initially", getComputedStyle(dotEl).display === "none");

      // 1. Pure click (< 2.5px jitter) must incur 0 pivot picks
      canvas.dispatchEvent(new MouseEvent("mousedown", { button: 0, clientX: pipeProj.x, clientY: pipeProj.y, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mousemove", { button: 0, clientX: pipeProj.x + 1, clientY: pipeProj.y + 1, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mouseup", { button: 0, clientX: pipeProj.x + 1, clientY: pipeProj.y + 1, bubbles: true }));
      assert("pure_click_zero_pivot_picks", pivotPickCalls === 0, { pivotPickCalls });
      assert("pure_click_dot_stays_hidden", dotEl.style.display === "none" || getComputedStyle(dotEl).display === "none");

      // 2. Orbit drag over rendered pipe: zero jump, distance-to-pivot invariant < 1e-4, #orbit-pivot-dot visible during drag & hidden on mouseup
      const camPos0 = cameraCtrl.camera.position.clone();
      const target0 = cameraCtrl.target.clone();
      canvas.dispatchEvent(new MouseEvent("mousedown", { button: 0, clientX: pipeProj.x, clientY: pipeProj.y, bubbles: true }));

      // First step crosses 2.5px threshold smoothly
      window.dispatchEvent(new MouseEvent("mousemove", { button: 0, clientX: pipeProj.x + 4, clientY: pipeProj.y, bubbles: true }));
      renderNow(app);

      assert("drag_picked_pivot_once", pivotPickCalls === 1, { pivotPickCalls });
      const pivot = ui._orbitPivotGl ? ui._orbitPivotGl.clone() : null;
      assert("pivot_captured_on_pipe", !!pivot && Math.abs(pivot.y - p1Mid.y) < 0.35 && Math.abs(pivot.z - p1Mid.z) < 0.35, { pivot: pivot ? pivot.toArray() : null, p1Mid: p1Mid.toArray() });

      const expectedCamDist = camPos0.distanceTo(pivot);
      const expectedTgtDist = target0.distanceTo(pivot);
      const firstStepCamMove = cameraCtrl.camera.position.distanceTo(camPos0);
      const expectedFirstArc = expectedCamDist * (4 * 0.0065);
      assert("zero_initial_jump", firstStepCamMove > 0 && firstStepCamMove <= expectedFirstArc * 1.25 + 1e-3, { firstStepCamMove, expectedFirstArc });

      // Verify #orbit-pivot-dot is visible during drag and tracks projected pivot
      assert("pivot_dot_visible_during_drag", dotEl.style.display === "block", { display: dotEl.style.display, left: dotEl.style.left, top: dotEl.style.top });
      const dotLeftPx = parseFloat(dotEl.style.left);
      const dotTopPx = parseFloat(dotEl.style.top);
      assert("pivot_dot_finite_coords", Number.isFinite(dotLeftPx) && Number.isFinite(dotTopPx), { dotLeftPx, dotTopPx });

      // Continue dragging across multiple steps and verify distance-to-pivot invariant at every step
      let maxCamDistErr = Math.abs(cameraCtrl.camera.position.distanceTo(pivot) - expectedCamDist);
      let maxTgtDistErr = Math.abs(cameraCtrl.target.distanceTo(pivot) - expectedTgtDist);
      const dragSteps = [
        [pipeProj.x + 18, pipeProj.y - 6],
        [pipeProj.x + 36, pipeProj.y - 14],
        [pipeProj.x + 54, pipeProj.y - 22],
        [pipeProj.x + 70, pipeProj.y - 12]
      ];
      for (const [mx, my] of dragSteps) {
        window.dispatchEvent(new MouseEvent("mousemove", { button: 0, clientX: mx, clientY: my, bubbles: true }));
        renderNow(app);
        maxCamDistErr = Math.max(maxCamDistErr, Math.abs(cameraCtrl.camera.position.distanceTo(pivot) - expectedCamDist));
        maxTgtDistErr = Math.max(maxTgtDistErr, Math.abs(cameraCtrl.target.distanceTo(pivot) - expectedTgtDist));
      }
      assert("distance_to_pivot_cam_invariant", maxCamDistErr < 1e-4, { maxCamDistErr });
      assert("distance_to_pivot_target_invariant", maxTgtDistErr < 1e-4, { maxTgtDistErr });
      assert("camera_actually_orbited", cameraCtrl.camera.position.distanceTo(camPos0) > 0.5, { moved: cameraCtrl.camera.position.distanceTo(camPos0) });
      assert("still_only_one_pivot_pick", pivotPickCalls === 1, { pivotPickCalls });

      // Release drag -> #orbit-pivot-dot must hide cleanly
      window.dispatchEvent(new MouseEvent("mouseup", { button: 0, clientX: pipeProj.x + 70, clientY: pipeProj.y - 12, bubbles: true }));
      renderNow(app);
      assert("pivot_dot_hidden_on_mouseup", dotEl.style.display === "none", { display: dotEl.style.display });
      assert("pivot_state_cleared_on_mouseup", ui._orbitPivotGl === null && cameraCtrl._orbitPivotState === null);

      // 3. Empty-background fallback: orbits around existing target with 0 pivot indicator
      const rect = canvas.getBoundingClientRect();
      let bgX = rect.left + 12;
      let bgY = rect.top + 12;
      if (picker.pickComponentIdAt(bgX, bgY) !== 0) {
        bgX = rect.right - 12;
        bgY = rect.bottom - 12;
      }
      assert("bg_point_is_empty", picker.pickComponentIdAt(bgX, bgY) === 0);

      const bgCamBefore = cameraCtrl.camera.position.clone();
      const bgTgtBefore = cameraCtrl.target.clone();
      const bgRadiusBefore = bgCamBefore.distanceTo(bgTgtBefore);
      const picksBeforeBg = pivotPickCalls;

      canvas.dispatchEvent(new MouseEvent("mousedown", { button: 0, clientX: bgX, clientY: bgY, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mousemove", { button: 0, clientX: bgX + 40, clientY: bgY + 18, bubbles: true }));
      renderNow(app);
      assert("bg_fallback_dot_remains_hidden", dotEl.style.display === "none");
      assert("bg_fallback_pivot_state_null", cameraCtrl._orbitPivotState === null);
      window.dispatchEvent(new MouseEvent("mouseup", { button: 0, clientX: bgX + 40, clientY: bgY + 18, bubbles: true }));

      assert("bg_fallback_checked_pick_once", pivotPickCalls === picksBeforeBg + 1, { pivotPickCalls, picksBeforeBg });
      assert("bg_fallback_target_unchanged", cameraCtrl.target.distanceTo(bgTgtBefore) < 1e-5, { drift: cameraCtrl.target.distanceTo(bgTgtBefore) });
      assert("bg_fallback_camera_orbited_target",
        cameraCtrl.camera.position.distanceTo(bgCamBefore) > 0.25 &&
        Math.abs(cameraCtrl.camera.position.distanceTo(bgTgtBefore) - bgRadiusBefore) < 1e-4,
        { moved: cameraCtrl.camera.position.distanceTo(bgCamBefore), radErr: Math.abs(cameraCtrl.camera.position.distanceTo(bgTgtBefore) - bgRadiusBefore) });
""";

        string htmlPath = ExportTestHtmlWithScript("cursor_pivot_e2e.html", script);
        using JsonDocument res = await RunHeadlessWebGl2TestAsync(htmlPath, "prof_cursor_pivot");
        AssertHarnessPassed(res);
    }

    [Fact]
    public async Task OrthographicProjection_HeadlessWebGL2_Toggle_Parity_PanZoomPickGizmo_WalkAutoSwitch_ViewpointAndSync()
    {
        if (FindHeadlessBrowser() == null)
            return;

        string script = """
      const { store, sceneMgr, cameraCtrl, picker, sectionGizmo, ui } = app;
      const canvas = sceneMgr.canvas;
      const p1Mid = pipeMidGl(store, 1);
      const projBtn = document.getElementById("btn-cam-projection");
      assert("proj_btn_exists", !!projBtn);
      assert("initial_persp_state", sceneMgr.projectionMode === "perspective" && projBtn.textContent.trim() === "Persp" && !projBtn.classList.contains("ortho"));

      // Position camera cleanly looking at Pipe #1
      cameraCtrl.setMode("orbit");
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(6.0, 3.0, 8.0));
      cameraCtrl.target.copy(p1Mid);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      const perspDist0 = cameraCtrl.camera.position.distanceTo(cameraCtrl.target);
      const expectedHalfH = perspDist0 * Math.tan((sceneMgr.perspectiveCamera.fov * Math.PI) / 360);

      // 1. Toggle Persp -> Ortho via #btn-cam-projection click
      projBtn.click();
      renderNow(app);
      assert("ortho_active_after_click", sceneMgr.projectionMode === "orthographic" && sceneMgr.camera.isOrthographicCamera === true);
      assert("dynamic_camera_getters_synced", cameraCtrl.camera === sceneMgr.orthoCamera && sectionGizmo.camera === sceneMgr.orthoCamera);
      assert("proj_btn_shows_ortho", projBtn.textContent.trim() === "Ortho" && projBtn.classList.contains("ortho") && projBtn.getAttribute("aria-pressed") === "true");
      assert("ortho_half_height_1to1_parity", Math.abs(sceneMgr.orthoHalfHeight - expectedHalfH) < 1e-4, { actual: sceneMgr.orthoHalfHeight, expected: expectedHalfH });
      assert("ortho_frustum_top_bottom_parity", Math.abs((sceneMgr.orthoCamera.top - sceneMgr.orthoCamera.bottom) * 0.5 - expectedHalfH) < 1e-4);
      assert("ortho_negative_near_plane", sceneMgr.orthoCamera.near < -100, { near: sceneMgr.orthoCamera.near });

      // 2. Toggle Ortho -> Persp via shortcut 'P' (and verify visible text input / select / Ctrl+P ignore it)
      const searchEl = document.getElementById("filter-search-input");
      searchEl.focus();
      assert("search_input_actually_focused", document.activeElement === searchEl);
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "p", code: "KeyP", bubbles: true }));
      assert("shortcut_p_ignored_in_input", sceneMgr.projectionMode === "orthographic");
      searchEl.blur();

      const colorSel = document.getElementById("select-color-by");
      colorSel.focus();
      assert("select_actually_focused", document.activeElement === colorSel);
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "p", code: "KeyP", bubbles: true }));
      assert("shortcut_p_ignored_in_select", sceneMgr.projectionMode === "orthographic");
      colorSel.blur();

      window.dispatchEvent(new KeyboardEvent("keydown", { key: "p", code: "KeyP", ctrlKey: true, bubbles: true }));
      assert("shortcut_ctrl_p_ignored", sceneMgr.projectionMode === "orthographic");

      window.dispatchEvent(new KeyboardEvent("keydown", { key: "p", code: "KeyP", bubbles: true }));
      renderNow(app);
      assert("shortcut_p_switches_to_persp", sceneMgr.projectionMode === "perspective" && sceneMgr.camera.isPerspectiveCamera === true && projBtn.textContent.trim() === "Persp" && !projBtn.classList.contains("ortho"));
      const restoredDist = sceneMgr.perspectiveCamera.position.distanceTo(cameraCtrl.target);
      assert("persp_restore_1to1_distance", Math.abs(restoredDist - perspDist0) < 1e-3, { restoredDist, perspDist0 });

      // Press 'P' again to return to Ortho
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "p", code: "KeyP", bubbles: true }));
      renderNow(app);
      assert("shortcut_p_switches_back_to_ortho", sceneMgr.projectionMode === "orthographic");

      // 3. Ortho Pan (1:1 pixel-locked)
      const rect = canvas.getBoundingClientRect();
      const targetBeforePan = cameraCtrl.target.clone();
      const camBeforePan = cameraCtrl.camera.position.clone();
      const panDx = 80;
      const panDy = -50;
      const rightVec = new THREE.Vector3(1, 0, 0).applyQuaternion(cameraCtrl.camera.quaternion);
      const upVec = new THREE.Vector3(0, 1, 0).applyQuaternion(cameraCtrl.camera.quaternion);
      const panScale = (sceneMgr.orthoHalfHeight * 2) / Math.max(100, rect.height);
      const expectedPanDelta = rightVec.clone().multiplyScalar(-panDx * panScale).addScaledVector(upVec, panDy * panScale);

      canvas.dispatchEvent(new MouseEvent("mousedown", { button: 2, clientX: rect.left + 300, clientY: rect.top + 300, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mousemove", { button: 2, clientX: rect.left + 300 + panDx, clientY: rect.top + 300 + panDy, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mouseup", { button: 2, clientX: rect.left + 300 + panDx, clientY: rect.top + 300 + panDy, bubbles: true }));
      renderNow(app);
      const actualPanDelta = cameraCtrl.target.clone().sub(targetBeforePan);
      const actualCamPanDelta = cameraCtrl.camera.position.clone().sub(camBeforePan);
      assert("ortho_pan_target_1to1", actualPanDelta.distanceTo(expectedPanDelta) < 1e-3, { err: actualPanDelta.distanceTo(expectedPanDelta) });
      assert("ortho_pan_camera_1to1", actualCamPanDelta.distanceTo(expectedPanDelta) < 1e-3, { err: actualCamPanDelta.distanceTo(expectedPanDelta) });

      // 4. Ortho Cursor-Pinned Wheel Zoom
      const halfHBeforeZoom = sceneMgr.orthoHalfHeight;
      const zoomClientX = rect.left + rect.width * 0.68;
      const zoomClientY = rect.top + rect.height * 0.34;
      const ndcX = ((zoomClientX - rect.left) / rect.width) * 2 - 1;
      const ndcY = -((zoomClientY - rect.top) / rect.height) * 2 + 1;
      const aspect = sceneMgr.perspectiveCamera.aspect;
      const pinnedWorldPt = cameraCtrl.target.clone()
        .addScaledVector(rightVec, ndcX * halfHBeforeZoom * aspect)
        .addScaledVector(upVec, ndcY * halfHBeforeZoom);

      canvas.dispatchEvent(new WheelEvent("wheel", { deltaY: -120, clientX: zoomClientX, clientY: zoomClientY, bubbles: true, cancelable: true }));
      renderNow(app);
      const halfHAfterZoom = sceneMgr.orthoHalfHeight;
      assert("ortho_wheel_zoom_factor", Math.abs(halfHAfterZoom - halfHBeforeZoom * 0.86) < 1e-4, { halfHBeforeZoom, halfHAfterZoom });
      const reProj = projectToClient(app, pinnedWorldPt);
      const pinErrPx = Math.hypot(reProj.x - zoomClientX, reProj.y - zoomClientY);
      assert("ortho_wheel_zoom_cursor_pinned", pinErrPx < 0.75, { pinErrPx, zoomClientX, zoomClientY, reProjX: reProj.x, reProjY: reProj.y });

      // 5. Ortho GPU Picking (pickComponentIdAt + pick3DPoint), including behind-camera negative near plane!
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(0.0, 0.0, 6.0));
      cameraCtrl.target.copy(p1Mid);
      sceneMgr.updateOrthoFrustum(4.0);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      const p1Proj = projectToClient(app, p1Mid);
      const orthoPickId = picker.pickComponentIdAt(p1Proj.x, p1Proj.y);
      const orthoPick3D = picker.pick3DPoint(p1Proj.x, p1Proj.y, false);
      assert("ortho_pick_component_id", orthoPickId === 1, { orthoPickId });
      assert("ortho_pick_3d_point", !!orthoPick3D && orthoPick3D.compId === 1 && Number.isFinite(orthoPick3D.pointGl.x) && Math.abs(orthoPick3D.pointGl.y - p1Mid.y) < 0.35, orthoPick3D ? orthoPick3D.pointGl.toArray() : null);

      // Move orthoCamera PAST the pipe along its view direction (pipe sits behind camera.position, inside negative near!)
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(0.0, 0.0, -3.0));
      cameraCtrl.target.copy(p1Mid).add(new THREE.Vector3(0.0, 0.0, -8.0));
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);
      const behindProj = projectToClient(app, p1Mid);
      const behindPickId = picker.pickComponentIdAt(behindProj.x, behindProj.y);
      const behindPick3D = picker.pick3DPoint(behindProj.x, behindProj.y, false);
      assert("ortho_negative_near_pick_id", behindPickId === 1, { behindPickId });
      assert("ortho_negative_near_pick_3d", !!behindPick3D && behindPick3D.compId === 1 && Math.abs(behindPick3D.pointGl.z - p1Mid.z) < 0.35, behindPick3D ? behindPick3D.pointGl.toArray() : null);

      // 6. Section Gizmo in Ortho: NaN-free scaling + handle drag + Fit-to-View half-height awareness
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(6.0, 3.0, 8.0));
      cameraCtrl.target.copy(p1Mid);
      sceneMgr.updateOrthoFrustum(5.0);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();

      sceneMgr.sectionEnabled = true;
      sceneMgr.sectionMode = "box";
      sceneMgr.sectionShowGizmo = true;
      sectionGizmo.setGizmoMode("move");
      sceneMgr.updateClippingPlanes();
      sectionGizmo.syncFromScene();
      sectionGizmo.updateScaleForCamera();
      renderNow(app);

      const gScale = sectionGizmo.boxMoveGroup.scale;
      assert("ortho_gizmo_scale_nan_free",
        Number.isFinite(gScale.x) && gScale.x > 0 &&
        Number.isFinite(gScale.y) && gScale.y > 0 &&
        Number.isFinite(gScale.z) && gScale.z > 0,
        gScale.toArray());

      // Hit-test and drag the Red X move arrow in Ortho
      const xHandlePt = sectionGizmo.boxMoveGroup.position.clone().add(new THREE.Vector3(gScale.x * 0.65, 0, 0));
      const xHandleEndPt = sectionGizmo.boxMoveGroup.position.clone().add(new THREE.Vector3(gScale.x * 0.65 + 1.5, 0, 0));
      const hStart = projectToClient(app, xHandlePt);
      const hEnd = projectToClient(app, xHandleEndPt);
      const hitHandle = sectionGizmo.hitTest(hStart.x, hStart.y);
      assert("ortho_gizmo_hittest_move_x", !!hitHandle && hitHandle.id === "move-x", hitHandle ? hitHandle.id : null);

      const boxCenterXBefore = sceneMgr.sectionBoxCenter.x;
      const camPosBeforeGizmoDrag = cameraCtrl.camera.position.clone();
      canvas.dispatchEvent(new MouseEvent("mousedown", { button: 0, clientX: hStart.x, clientY: hStart.y, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mousemove", { button: 0, clientX: hEnd.x, clientY: hEnd.y, bubbles: true }));
      window.dispatchEvent(new MouseEvent("mouseup", { button: 0, clientX: hEnd.x, clientY: hEnd.y, bubbles: true }));
      renderNow(app);
      const boxDeltaX = sceneMgr.sectionBoxCenter.x - boxCenterXBefore;
      assert("ortho_gizmo_drag_moves_box_nan_free", Number.isFinite(boxDeltaX) && Math.abs(boxDeltaX - 1.5) < 0.25, { boxDeltaX });
      assert("ortho_gizmo_drag_does_not_orbit_camera", cameraCtrl.camera.position.distanceTo(camPosBeforeGizmoDrag) < 1e-6);

      // Fit to View in Ortho must use orthoHalfHeight (not NaN from camera.fov -> hardcoded 5.0 fallback)
      sceneMgr.updateOrthoFrustum(2.4);
      renderNow(app);
      document.getElementById("btn-sec-fit-view").click();
      renderNow(app);
      const expectedFitHalf = Math.max(1.5, 2.4 * 0.65); // 1.56 vs hardcoded fallback 3.25!
      assert("ortho_sec_fit_to_view_uses_ortho_half_height",
        Number.isFinite(sceneMgr.sectionBoxHalfSize.x) && Math.abs(sceneMgr.sectionBoxHalfSize.x - expectedFitHalf) < 0.1,
        { actualHalf: sceneMgr.sectionBoxHalfSize.x, expectedFitHalf });

      sceneMgr.sectionEnabled = false;
      sceneMgr.updateClippingPlanes();

      // 7. Walk Mode auto-switch Ortho -> Persp (and Walk HUD must not overlap expanded ViewCube presets bar)
      assert("ortho_before_walk", sceneMgr.projectionMode === "orthographic");
      document.getElementById("btn-mode-walk").click();
      renderNow(app);
      const walkHudRect = document.getElementById("walk-hud").getBoundingClientRect();
      const viewCubeRect = document.querySelector(".viewcube-box").getBoundingClientRect();
      const vpPresetBtns = Array.from(document.querySelectorAll(".view-presets button"));
      const vpSingleRow = vpPresetBtns.every((b) => Math.abs(b.getBoundingClientRect().top - vpPresetBtns[0].getBoundingClientRect().top) <= 2);
      assert("view_presets_single_row_with_proj_btn", vpSingleRow);
      assert("walk_hud_clears_viewcube_box",
        walkHudRect.right <= viewCubeRect.left - 2,
        { walkHudRight: Math.round(walkHudRect.right), viewCubeLeft: Math.round(viewCubeRect.left) });
      assert("walk_auto_switches_ortho_to_persp",
        cameraCtrl.mode === "walk" &&
        sceneMgr.projectionMode === "perspective" &&
        sceneMgr.camera.isPerspectiveCamera === true &&
        projBtn.textContent.trim() === "Persp" &&
        !projBtn.classList.contains("ortho") &&
        document.getElementById("walk-hud").classList.contains("visible"));

      cameraCtrl.setProjectionMode("orthographic");
      renderNow(app);
      assert("ortho_auto_exits_walk_to_orbit",
        cameraCtrl.mode === "orbit" &&
        sceneMgr.projectionMode === "orthographic" &&
        !document.getElementById("walk-hud").classList.contains("visible"));

      // 8. Viewpoint restoration of Ortho projection & orthoHalfHeight
      sceneMgr.updateOrthoFrustum(6.25);
      cameraCtrl.camera.position.set(3.0, 9.0, 4.0);
      cameraCtrl.target.set(0.5, 2.0, 0.2);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      document.getElementById("input-viewpoint-name").value = "Ortho Plan Check";
      document.getElementById("btn-save-viewpoint").click();
      const savedVp = ui.viewpoints[ui.viewpoints.length - 1];
      assert("vp_saved_ortho_state", !!savedVp && savedVp.camera.projection === "orthographic" && Math.abs(savedVp.camera.orthoHalfHeight - 6.25) < 1e-4, savedVp ? savedVp.camera : null);

      cameraCtrl.setProjectionMode("perspective");
      cameraCtrl.camera.position.set(15.0, 12.0, 15.0);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      ui.activateViewpoint(savedVp.id);
      ui._settleCameraTransitionIfActive();
      renderNow(app);
      assert("vp_restored_ortho_projection",
        sceneMgr.projectionMode === "orthographic" &&
        sceneMgr.camera.isOrthographicCamera === true &&
        Math.abs(sceneMgr.orthoHalfHeight - 6.25) < 1e-3 &&
        projBtn.textContent.trim() === "Ortho" &&
        projBtn.classList.contains("ortho"),
        { mode: sceneMgr.projectionMode, halfH: sceneMgr.orthoHalfHeight, btn: projBtn.textContent });

      // 9. Sync snapshot restoration of Ortho projection & orthoHalfHeight
      sceneMgr.updateOrthoFrustum(7.75);
      renderNow(app);
      const syncSnap = ui._buildSyncViewSnapshot();
      assert("sync_snap_has_ortho", syncSnap.projection === "orthographic" && Math.abs(syncSnap.orthoHalfHeight - 7.75) < 1e-4 && syncSnap.camera.projection === "orthographic", { projection: syncSnap.projection, orthoHalfHeight: syncSnap.orthoHalfHeight });

      sessionStorage.setItem(ui._getSyncViewStorageKey(), JSON.stringify(syncSnap));
      cameraCtrl.setProjectionMode("perspective");
      cameraCtrl.camera.position.set(22.0, 18.0, 22.0);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      const restoredSync = ui._restoreSyncViewStateIfPresent();
      renderNow(app);
      assert("sync_restored_ortho",
        restoredSync === true &&
        sceneMgr.projectionMode === "orthographic" &&
        sceneMgr.camera.isOrthographicCamera === true &&
        Math.abs(sceneMgr.orthoHalfHeight - 7.75) < 1e-3 &&
        projBtn.textContent.trim() === "Ortho",
        { restoredSync, mode: sceneMgr.projectionMode, halfH: sceneMgr.orthoHalfHeight });
""";

        string htmlPath = ExportTestHtmlWithScript("ortho_projection_e2e.html", script);
        using JsonDocument res = await RunHeadlessWebGl2TestAsync(htmlPath, "prof_ortho_proj");
        AssertHarnessPassed(res);
    }

    [Fact]
    public async Task ReviewPins_HeadlessWebGL2_InPlaceEdit_Status_Filter_HideResolved3D_LegacyImport_Xss_AndCleanBootSanitization()
    {
        if (FindHeadlessBrowser() == null)
            return;

        string script = """
      const { store, sceneMgr, cameraCtrl, ui } = app;
      ui._openRightTab("tab-viewpoints");
      const p1Mid = pipeMidGl(store, 1);
      const p2Mid = pipeMidGl(store, 2);

      // Position camera so both Pipe #1 and Pipe #2 are clearly inside the view frustum
      cameraCtrl.camera.position.copy(p1Mid).add(new THREE.Vector3(6.0, 3.5, 9.0));
      cameraCtrl.target.copy(p1Mid);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      renderNow(app);

      // 1. Create 2 Review Pins (Pin #1 Clash/Open on Comp #1 with handle A10F + attached Redline; Pin #2 Warning/Open on Comp #2)
      document.getElementById("pin-title-input").value = "Flange Interference";
      document.getElementById("pin-severity-select").value = "Clash";
      document.getElementById("pin-author-input").value = "Alice";
      document.getElementById("pin-note-input").value = "Clearance < 25mm";
      const pin1 = ui._createReviewPinAt({ compId: 1, pointGl: p1Mid.clone() });

      // Attach a 2D Redline shape to Pin #1 to verify edit preserves redlines[] verbatim
      pin1.redlines.push({
        id: 777,
        type: "cloud",
        color: "#ef4444",
        thickness: "medium",
        x1: 0.25,
        y1: 0.25,
        x2: 0.55,
        y2: 0.55
      });
      ui._syncPinMarkerVisual(pin1);
      ui._renderPinsList();

      document.getElementById("pin-title-input").value = "Valve Access";
      document.getElementById("pin-severity-select").value = "Warning";
      document.getElementById("pin-author-input").value = "Bob";
      document.getElementById("pin-note-input").value = "Add maintenance platform";
      const pin2 = ui._createReviewPinAt({ compId: 2, pointGl: p2Mid.clone() });

      ui._markReviewClean();
      assert("clean_before_edit", ui._isReviewDirty === false);
      assert("pin1_initial_fields", pin1.id === 1 && pin1.status === "open" && pin1.cadHandle === "A10F" && pin1.compId === 1 && pin1.redlines.length === 1);

      const origId = pin1.id;
      const origPt = [pin1.pointGl.x, pin1.pointGl.y, pin1.pointGl.z];
      const origCompId = pin1.compId;
      const origHandle = pin1.cadHandle;
      const origSourceModel = pin1.sourceModel;
      const origCamJson = JSON.stringify(pin1.cameraState);
      const origSecJson = JSON.stringify(pin1.sectionState);
      const origRedlinesJson = JSON.stringify(pin1.redlines);

      // 2. Open In-Place Edit form on Pin #1, update title/severity/status/author/note (with XSS payloads!), and Save
      const editBtn = document.querySelector('#pins-list [data-pin-id="1"] [data-act="edit"]');
      assert("edit_btn_exists", !!editBtn);
      editBtn.click();

      const form = document.querySelector('#pins-list [data-pin-id="1"] .pin-edit-form');
      assert("edit_form_opened", !!form);
      const fTitle = form.querySelector('[data-edit-field="title"]');
      const fSev = form.querySelector('[data-edit-field="severity"]');
      const fStatus = form.querySelector('[data-edit-field="status"]');
      const fAuthor = form.querySelector('[data-edit-field="author"]');
      const fNote = form.querySelector('[data-edit-field="note"]');

      assert("edit_form_prefilled", fTitle.value === "Flange Interference" && fSev.value === "Clash" && fStatus.value === "open" && fAuthor.value === "Alice" && fNote.value === "Clearance < 25mm");

      const xssTitle = 'Spool Reroute <img src=x onerror="window.__p3dXss=1">';
      const xssAuthor = 'Charlie <scr' + 'ipt>window.__p3dXss=2</scr' + 'ipt>';
      const updatedNote = "Shifted spool 150mm & verified";

      fTitle.value = xssTitle;
      fSev.value = "Info";
      fStatus.value = "resolved";
      fAuthor.value = xssAuthor;
      fNote.value = updatedNote;

      form.querySelector('[data-act="save-edit"]').click();
      renderNow(app);

      assert("xss_never_executed", window.__p3dXss === undefined);
      assert("xss_no_raw_img_or_script_in_pins_list", document.querySelectorAll("#pins-list img, #pins-list script").length === 0);

      assert("pin1_updated_fields",
        pin1.title === xssTitle &&
        pin1.severity === "Info" &&
        pin1.status === "resolved" &&
        pin1.author === xssAuthor &&
        pin1.note === updatedNote);

      assert("pin1_preserved_immutable_fields",
        pin1.id === origId &&
        pin1.pointGl.x === origPt[0] && pin1.pointGl.y === origPt[1] && pin1.pointGl.z === origPt[2] &&
        pin1.compId === origCompId &&
        pin1.cadHandle === origHandle &&
        pin1.sourceModel === origSourceModel &&
        JSON.stringify(pin1.cameraState) === origCamJson &&
        JSON.stringify(pin1.sectionState) === origSecJson &&
        JSON.stringify(pin1.redlines) === origRedlinesJson);

      assert("dirty_flag_set_after_edit", ui._isReviewDirty === true && document.getElementById("btn-save-topbar").classList.contains("dirty"));

      const payload = ui._buildReviewSessionPayload();
      const p1Payload = payload.reviewPins.find((x) => x.id === 1);
      assert("payload_reflects_edit",
        !!p1Payload &&
        p1Payload.title === xssTitle &&
        p1Payload.severity === "Info" &&
        p1Payload.status === "resolved" &&
        p1Payload.author === xssAuthor &&
        p1Payload.note === updatedNote &&
        p1Payload.cadHandle === "A10F" &&
        Array.isArray(p1Payload.redlines) && p1Payload.redlines.length === 1);

      // 3. 3D Marker visual for Resolved pin with Redline
      assert("pin1_marker_resolved_visual",
        pin1.markerEl.classList.contains("severity-Info") &&
        pin1.markerEl.classList.contains("resolved") &&
        pin1.markerEl.textContent === "#1 ✓ ✎",
        { cls: pin1.markerEl.className, txt: pin1.markerEl.textContent });

      // 4. 1-click Open / Resolved toggle on card
      const card1Toggle = document.querySelector('#pins-list [data-pin-id="1"] [data-act="toggle-status"]');
      assert("card1_toggle_shows_reopen", !!card1Toggle && card1Toggle.textContent.trim() === "Reopen");
      card1Toggle.click();
      assert("pin1_reopened",
        pin1.status === "open" &&
        !pin1.markerEl.classList.contains("resolved") &&
        pin1.markerEl.textContent === "#1 ✎" &&
        !document.querySelector('#pins-list [data-pin-id="1"]').classList.contains("pin-card-resolved"));

      document.querySelector('#pins-list [data-pin-id="1"] [data-act="toggle-status"]').click();
      assert("pin1_resolved_again",
        pin1.status === "resolved" &&
        pin1.markerEl.classList.contains("resolved") &&
        pin1.markerEl.textContent === "#1 ✓ ✎" &&
        document.querySelector('#pins-list [data-pin-id="1"]').classList.contains("pin-card-resolved"));

      // 5. Severity, Status, Search Filtering + #pins-filter-summary
      const summaryEl = document.getElementById("pins-filter-summary");
      const sevSel = document.getElementById("pin-filter-severity");
      const statusSel = document.getElementById("pin-filter-status");
      const searchInp = document.getElementById("pin-filter-search");

      assert("summary_unfiltered", summaryEl.textContent === "Showing 2 / 2 • 1 Open, 1 Resolved", summaryEl.textContent);
      assert("cards_unfiltered", document.querySelectorAll("#pins-list > .info-card").length === 2);

      sevSel.value = "Warning";
      sevSel.dispatchEvent(new Event("change", { bubbles: true }));
      assert("filter_by_severity",
        document.querySelectorAll("#pins-list > .info-card").length === 1 &&
        document.querySelector('#pins-list [data-pin-id="2"]') !== null &&
        summaryEl.textContent === "Showing 1 / 2 • 1 Open, 1 Resolved");

      sevSel.value = "all";
      sevSel.dispatchEvent(new Event("change", { bubbles: true }));
      statusSel.value = "resolved";
      statusSel.dispatchEvent(new Event("change", { bubbles: true }));
      assert("filter_by_status_resolved",
        document.querySelectorAll("#pins-list > .info-card").length === 1 &&
        document.querySelector('#pins-list [data-pin-id="1"]') !== null);

      statusSel.value = "open";
      statusSel.dispatchEvent(new Event("change", { bubbles: true }));
      assert("filter_by_status_open",
        document.querySelectorAll("#pins-list > .info-card").length === 1 &&
        document.querySelector('#pins-list [data-pin-id="2"]') !== null);

      statusSel.value = "all";
      statusSel.dispatchEvent(new Event("change", { bubbles: true }));
      searchInp.value = "spool 150mm";
      searchInp.dispatchEvent(new Event("input", { bubbles: true }));
      assert("filter_by_search_note",
        document.querySelectorAll("#pins-list > .info-card").length === 1 &&
        document.querySelector('#pins-list [data-pin-id="1"]') !== null);

      searchInp.value = "no_match_zzz";
      searchInp.dispatchEvent(new Event("input", { bubbles: true }));
      assert("filter_empty_summary",
        document.querySelectorAll("#pins-list > .info-card").length === 0 &&
        summaryEl.textContent === "No matching pins");

      searchInp.value = "";
      searchInp.dispatchEvent(new Event("input", { bubbles: true }));

      // 6. Hide resolved in 3D toggle (must stay hidden across _update3DOverlayPositions!)
      renderNow(app);
      assert("both_markers_visible_initially", pin1.markerEl.style.display === "block" && pin2.markerEl.style.display === "block", { p1: pin1.markerEl.style.display, p2: pin2.markerEl.style.display });

      const hideCb = document.getElementById("cb-hide-resolved-pins-3d");
      hideCb.checked = true;
      hideCb.dispatchEvent(new Event("change", { bubbles: true }));
      assert("resolved_marker_hidden_in_3d", pin1.markerEl.style.display === "none" && pin2.markerEl.style.display === "block");

      // Simulate camera orbit frame update -> resolved pin MUST stay hidden
      ui._update3DOverlayPositions();
      assert("resolved_marker_stays_hidden_after_overlay_update", pin1.markerEl.style.display === "none" && pin2.markerEl.style.display === "block");

      hideCb.checked = false;
      hideCb.dispatchEvent(new Event("change", { bubbles: true }));
      assert("resolved_marker_restored_in_3d", pin1.markerEl.style.display === "block" && pin2.markerEl.style.display === "block");

      // 7. Backward-compatible import of legacy pin without 'status' -> defaults to "open"
      const legacyPayload = {
        version: 2,
        updatedAt: Date.now(),
        viewpoints: [],
        reviewPins: [
          {
            id: 10,
            title: "Legacy Clash Without Status",
            severity: "Clash",
            author: "LegacyUser",
            note: "Imported from v1",
            compId: 1,
            cadHandle: "A10F",
            sourceModel: "Master_Piping.dwg",
            pointGl: [0.5, 2.0, 0.0],
            cameraState: { position: [6, 5.5, 9], target: [0, 2.2, -1], fov: 45 },
            redlines: []
          }
        ]
      };
      const sigLegacyRaw = ui._signatureFromPayload(legacyPayload);
      ui.importReviewSessionData(legacyPayload, { persist: false });
      const sigImported = ui._signatureFromPayload(ui._buildReviewSessionPayload());
      assert("legacy_pin_defaults_open",
        ui.reviewPins.length === 1 &&
        ui.reviewPins[0].status === "open" &&
        !ui.reviewPins[0].markerEl.classList.contains("resolved") &&
        ui.reviewPins[0].markerEl.classList.contains("severity-Clash"));
      assert("legacy_signature_matches_cleanly", sigLegacyRaw === sigImported);

      // 8. Clean-boot sanitization via _buildCleanSaveableHtml -> sanitizeHtmlDomTreeForCleanBoot(clone, true)
      cameraCtrl.setProjectionMode("orthographic");
      sevSel.value = "Clash";
      statusSel.value = "resolved";
      searchInp.value = "dirty search";
      hideCb.checked = true;
      ui._ensureOrbitPivotEl();

      const savedHtml = ui._buildCleanSaveableHtml(ui._buildReviewSessionPayload());
      const parsedDoc = new DOMParser().parseFromString(savedHtml, "text/html");
      const sProjBtn = parsedDoc.getElementById("btn-cam-projection");
      const sSev = parsedDoc.getElementById("pin-filter-severity");
      const sStatus = parsedDoc.getElementById("pin-filter-status");
      const sSearch = parsedDoc.getElementById("pin-filter-search");
      const sHide = parsedDoc.getElementById("cb-hide-resolved-pins-3d");
      const sSummary = parsedDoc.getElementById("pins-filter-summary");
      const sPivotDot = parsedDoc.getElementById("orbit-pivot-dot");

      assert("sanitize_resets_proj_btn", !!sProjBtn && sProjBtn.textContent.trim() === "Persp" && !sProjBtn.classList.contains("ortho"));
      assert("sanitize_resets_pin_filters", sSev.value === "all" && sStatus.value === "all" && sSearch.value === "");
      assert("sanitize_resets_hide_resolved_cb", sHide.checked === false && !sHide.hasAttribute("checked"));
      assert("sanitize_clears_summary_and_pivot_dot", sSummary.innerHTML === "" && sPivotDot === null);
""";

        string htmlPath = ExportTestHtmlWithScript("review_pins_e2e.html", script);
        using JsonDocument res = await RunHeadlessWebGl2TestAsync(htmlPath, "prof_review_pins");
        AssertHarnessPassed(res);
    }
}
