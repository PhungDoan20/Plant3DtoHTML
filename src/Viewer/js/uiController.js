(function () {
  "use strict";

  const RAD2DEG = 180 / Math.PI;
  const DEG2RAD = Math.PI / 180;
  const LEFT_PANEL_DEFAULT_WIDTH = 315;
  const RIGHT_PANEL_DEFAULT_WIDTH = 345;
  const EMBEDDED_REVIEW_SCRIPT_ID = "p3d-embedded-review-data";
  const ALLOWED_COLOR_MODES = new Set(["original", "line", "service", "spec", "category", "sourceModel", "size"]);
  const ALLOWED_PIN_SEVERITIES = new Set(["Info", "Warning", "Clash"]);

  function normalizePinStatus(status) {
    return String(status || "").trim().toLowerCase() === "resolved" ? "resolved" : "open";
  }
  // shortcut: inline chunked-to-standalone save caps cached chunks + appended packages at 30M chars (~22MB binary); lift when streaming zip/FS write is needed
  const MAX_INLINE_CHUNKED_SAVE_CHARS = 30 * 1024 * 1024;

  function uint8ArrayToBase64(bytes) {
    // 30,720 bytes (multiple of 3) encodes per-chunk with zero mid-stream '=' padding and lower peak RAM
    const chunkSize = 30720;
    const parts = [];
    for (let i = 0; i < bytes.length; i += chunkSize) {
      const slice = bytes.subarray(i, Math.min(i + chunkSize, bytes.length));
      parts.push(btoa(String.fromCharCode.apply(null, slice)));
    }
    return parts.join("");
  }

  function serializeJsonForScriptTag(obj) {
    return JSON.stringify(obj)
      .replace(/</g, "\\u003c")
      .replace(/>/g, "\\u003e")
      .replace(/&/g, "\\u0026")
      .replace(/\u2028/g, "\\u2028")
      .replace(/\u2029/g, "\\u2029");
  }

  function fnv1a32(str, seed = 2166136261) {
    let h = seed >>> 0;
    for (let i = 0; i < str.length; i++) {
      h ^= str.charCodeAt(i);
      h = Math.imul(h, 16777619) >>> 0;
    }
    return h.toString(16).padStart(8, "0");
  }

  function sanitizeHtmlDomTreeForCleanBoot(rootDoc, isClone = false) {
    const byId = (id) => (rootDoc === document ? document.getElementById(id) : rootDoc.querySelector(`#${id}`));

    // Always normalize saved & booted HTML to AutoCAD CUI Classic (Dark Mode is session-only)
    const htmlEl = rootDoc === document ? document.documentElement : rootDoc;
    if (htmlEl && typeof htmlEl.setAttribute === "function") {
      htmlEl.setAttribute("data-theme", "classic");
      if (isClone && htmlEl.classList) htmlEl.classList.remove("desktop-host");
    }

    // Clear all dynamically generated runtime lists/overlays so Ctrl+S snapshots never duplicate pins or stale UI
    const clearIds = [
      "overlay-container",
      "viewpoints-list",
      "pins-list",
      "measure-history-list",
      "facets-container",
      "tree-container",
      "models-container",
      "bom-tbody",
      "insp-props-tbody",
      "sec-planes-list",
      "color-legend-box",
      "section-gizmo-hud",
      "pins-filter-summary"
    ];
    for (const id of clearIds) {
      const el = byId(id);
      if (el) el.innerHTML = "";
    }
    byId("orbit-pivot-dot")?.remove();

    const loading = byId("loading-overlay");
    if (loading) loading.style.display = isClone ? "" : "flex";
    const progressFill = byId("progress-fill");
    if (progressFill) progressFill.style.width = "";
    const progressText = byId("progress-text");
    if (progressText) progressText.textContent = "Initializing 3D engine...";

    const hideIds = [
      "drop-overlay",
      "snap-indicator",
      "redline-inline-editor-wrap",
      "redline-active-badge",
      "active-redline-target-badge",
      "section-status-text",
      "section-gizmo-hud",
      "inspector-content"
    ];
    for (const id of hideIds) {
      const el = byId(id);
      if (el) el.style.display = "none";
    }

    const inspEmpty = byId("inspector-empty");
    if (inspEmpty) inspEmpty.style.display = "";
    const metricCoords = byId("metric-coords");
    if (metricCoords) metricCoords.textContent = "";

    const rlTextarea = byId("redline-inline-textarea");
    if (rlTextarea) {
      rlTextarea.value = "";
      rlTextarea.textContent = "";
    }

    byId("color-legend-box")?.classList.remove("visible");
    byId("walk-hud")?.classList.remove("visible");
    byId("sel-color-popover")?.classList.remove("open");

    const snapEl = byId("snap-indicator");
    if (snapEl) snapEl.className = "";

    const rlCanvas = byId("redline-canvas");
    if (rlCanvas) {
      rlCanvas.className = "redline-canvas";
      if (isClone) {
        rlCanvas.removeAttribute("width");
        rlCanvas.removeAttribute("height");
      }
    }

    const glCanvas = byId("webgl-canvas");
    if (glCanvas) {
      glCanvas.removeAttribute("style");
      if (isClone) {
        glCanvas.removeAttribute("width");
        glCanvas.removeAttribute("height");
      }
    }

    const bodyEl = rootDoc === document ? document.body : rootDoc.querySelector("body");
    bodyEl?.classList.remove("is-resizing-panels");

    const leftPanel = byId("left-panel");
    const rightPanel = byId("right-panel");
    const resizerLeft = byId("resizer-left");
    const resizerRight = byId("resizer-right");
    leftPanel?.classList.remove("resizing");
    rightPanel?.classList.remove("resizing");
    resizerLeft?.classList.remove("dragging");
    resizerRight?.classList.remove("dragging");

    if (isClone) {
      leftPanel?.classList.remove("collapsed");
      rightPanel?.classList.remove("collapsed");
      leftPanel?.removeAttribute("style");
      rightPanel?.removeAttribute("style");
      resizerLeft?.classList.remove("hidden");
      resizerRight?.classList.remove("hidden");
    } else {
      if (leftPanel && resizerLeft) resizerLeft.classList.toggle("hidden", leftPanel.classList.contains("collapsed"));
      if (rightPanel && resizerRight) resizerRight.classList.toggle("hidden", rightPanel.classList.contains("collapsed"));
    }

    byId("btn-mode-orbit")?.classList.add("active");
    byId("btn-mode-walk")?.classList.remove("active");
    byId("btn-ghost-toggle")?.classList.add("active");
    [
      "btn-tool-section",
      "btn-tool-measure",
      "btn-tool-pins",
      "btn-meas-pt",
      "btn-meas-obj",
      "btn-start-place-pin",
      "btn-sec-align-surface",
      "btn-sec-align-line",
      "btn-sec-place-gizmo"
    ].forEach((id) => {
      byId(id)?.classList.remove("active");
    });
    rootDoc.querySelectorAll("[data-redline-tool]").forEach((btn) => btn.classList.remove("active"));

    // Reset Section UI controls so active Planes/Gizmo state never leaks into saved HTML
    byId("btn-sec-mode-box")?.classList.add("active");
    byId("btn-sec-mode-planes")?.classList.remove("active");
    byId("btn-sec-gizmo-move")?.classList.add("active");
    byId("btn-sec-gizmo-rotate")?.classList.remove("active");
    const gizmoScaleBtn = byId("btn-sec-gizmo-scale");
    if (gizmoScaleBtn) {
      gizmoScaleBtn.classList.remove("active");
      gizmoScaleBtn.style.display = "";
    }
    const gizmoFacesBtn = byId("btn-sec-gizmo-faces");
    if (gizmoFacesBtn) {
      gizmoFacesBtn.classList.remove("active");
      gizmoFacesBtn.style.display = "";
    }
    const secBoxCtrl = byId("sec-box-controls");
    if (secBoxCtrl) secBoxCtrl.style.display = "";
    const secPlanesCtrl = byId("sec-planes-controls");
    if (secPlanesCtrl) secPlanesCtrl.style.display = "none";

    const resetCheckbox = (id, checked) => {
      const cb = byId(id);
      if (!cb) return;
      cb.checked = !!checked;
      if (isClone) {
        if (checked) cb.setAttribute("checked", "");
        else cb.removeAttribute("checked");
      }
    };
    resetCheckbox("cb-section-enabled", false);
    resetCheckbox("cb-section-gizmo", true);
    resetCheckbox("cb-section-cut-tint", true);
    resetCheckbox("cb-sec-follow-view", true);
    resetCheckbox("cb-sec-link-planes", false);
    resetCheckbox("cb-hide-resolved-pins-3d", false);

    const projBtn = byId("btn-cam-projection");
    if (projBtn) {
      projBtn.textContent = "Persp";
      projBtn.classList.remove("ortho");
      projBtn.removeAttribute("aria-pressed");
      projBtn.title = "Toggle Perspective / Orthographic Projection (P)";
    }

    const gizmoOpacitySlider = byId("slider-gizmo-opacity");
    if (gizmoOpacitySlider) {
      gizmoOpacitySlider.value = "85";
      if (isClone) gizmoOpacitySlider.setAttribute("value", "85");
    }
    const gizmoOpacityVal = byId("val-gizmo-opacity");
    if (gizmoOpacityVal) gizmoOpacityVal.textContent = "85%";

    const resetSelectValue = (selId, targetVal) => {
      const sel = byId(selId);
      if (!sel) return;
      sel.value = targetVal;
      if (isClone) {
        sel.querySelectorAll("option").forEach((opt) => {
          if (opt.value === targetVal) opt.setAttribute("selected", "");
          else opt.removeAttribute("selected");
        });
      }
    };
    resetSelectValue("select-color-by", "original");
    resetSelectValue("select-units", "");
    resetSelectValue("pin-filter-severity", "all");
    resetSelectValue("pin-filter-status", "all");

    // Clear search inputs on both live Ctrl+S boot and saved clones so input text matches fresh JS state
    ["filter-search-input", "prop-search-input", "pin-filter-search"].forEach((id) => {
      const inp = byId(id);
      if (inp) {
        inp.value = "";
        inp.removeAttribute("value");
      }
    });

    const topSyncBtn = byId("btn-sync-topbar");
    if (topSyncBtn) {
      topSyncBtn.textContent = "Sync";
      topSyncBtn.classList.remove("synced");
      topSyncBtn.disabled = false;
      topSyncBtn.removeAttribute("disabled");
      topSyncBtn.title = "Sync latest comments, markups, and model changes from this HTML file while keeping your current view";
    }

    const topSaveBtn = byId("btn-save-topbar");
    if (topSaveBtn) {
      topSaveBtn.textContent = "Save";
      topSaveBtn.classList.remove("dirty");
      topSaveBtn.disabled = false;
      topSaveBtn.removeAttribute("disabled");
      topSaveBtn.title = "Save markups directly to this HTML file (Ctrl+S) | Save As copy (Ctrl+Shift+S)";
    }

    if (isClone) {
      ["pin-title-input", "pin-note-input", "pin-author-input", "input-viewpoint-name"].forEach((id) => {
        const inp = byId(id);
        if (inp) {
          inp.value = "";
          inp.removeAttribute("value");
        }
      });
      ["bom-total-parts", "bom-total-length", "bom-total-lines"].forEach((id) => {
        const el = byId(id);
        if (el) el.textContent = "0";
      });
      const vpTabBtn = rootDoc.querySelector('.tab-btn[data-target="tab-viewpoints"]');
      if (vpTabBtn) vpTabBtn.textContent = "Views/Pins";

      rootDoc.querySelectorAll('.tab-btn[data-group="left"]').forEach((b) =>
        b.classList.toggle("active", b.dataset.target === "tab-filters"));
      rootDoc.querySelectorAll('.tab-pane[data-group="left"]').forEach((p) =>
        p.classList.toggle("active", p.id === "tab-filters"));
      rootDoc.querySelectorAll('.tab-btn[data-group="right"]').forEach((b) =>
        b.classList.toggle("active", b.dataset.target === "tab-props"));
      rootDoc.querySelectorAll('.tab-pane[data-group="right"]').forEach((p) =>
        p.classList.toggle("active", p.id === "tab-props"));
    }
  }

  function safeStorageGet(key) {
    try {
      return window.localStorage ? window.localStorage.getItem(key) : null;
    } catch {
      return null;
    }
  }

  function safeStorageSet(key, val) {
    try {
      if (window.localStorage) window.localStorage.setItem(key, String(val));
    } catch {
      // Ignore storage restrictions on file:// or private mode
    }
  }

  function safeStorageRemove(key) {
    try {
      if (window.localStorage) window.localStorage.removeItem(key);
    } catch {
      // Ignore storage restrictions on file:// or private mode
    }
  }

  function safeSessionGet(key) {
    try {
      return window.sessionStorage ? window.sessionStorage.getItem(key) : null;
    } catch {
      return null;
    }
  }

  function safeSessionSet(key, val) {
    try {
      if (window.sessionStorage) window.sessionStorage.setItem(key, String(val));
    } catch {
      // Ignore storage restrictions on file:// or private mode
    }
  }

  function safeSessionRemove(key) {
    try {
      if (window.sessionStorage) window.sessionStorage.removeItem(key);
    } catch {
      // Ignore storage restrictions on file:// or private mode
    }
  }

  const HANDLE_DB_NAME = "p3d_viewer_handles_v1";
  const HANDLE_STORE_NAME = "handles";

  function openHandleDb() {
    if (typeof window.indexedDB === "undefined") return Promise.resolve(null);
    return new Promise((resolve) => {
      try {
        const req = window.indexedDB.open(HANDLE_DB_NAME, 1);
        req.onupgradeneeded = () => {
          const db = req.result;
          if (!db.objectStoreNames.contains(HANDLE_STORE_NAME)) {
            db.createObjectStore(HANDLE_STORE_NAME);
          }
        };
        req.onsuccess = () => resolve(req.result);
        req.onerror = () => resolve(null);
      } catch {
        resolve(null);
      }
    });
  }

  async function idbLoadHandle(key) {
    const db = await openHandleDb();
    if (!db) return null;
    return new Promise((resolve) => {
      let settled = false;
      const done = (val) => { if (!settled) { settled = true; resolve(val); } };
      try {
        const tx = db.transaction(HANDLE_STORE_NAME, "readonly");
        const req = tx.objectStore(HANDLE_STORE_NAME).get(key);
        req.onsuccess = () => done(req.result || null);
        req.onerror = () => done(null);
        tx.oncomplete = () => { try { db.close(); } catch { /* ignore */ } done(null); };
        tx.onerror = () => { try { db.close(); } catch { /* ignore */ } done(null); };
        tx.onabort = () => { try { db.close(); } catch { /* ignore */ } done(null); };
      } catch {
        try { db.close(); } catch { /* ignore */ }
        done(null);
      }
    });
  }

  async function idbSaveHandle(key, handle) {
    if (!handle) return false;
    const db = await openHandleDb();
    if (!db) return false;
    return new Promise((resolve) => {
      try {
        const tx = db.transaction(HANDLE_STORE_NAME, "readwrite");
        tx.objectStore(HANDLE_STORE_NAME).put(handle, key);
        tx.oncomplete = () => { try { db.close(); } catch { /* ignore */ } resolve(true); };
        tx.onerror = () => { try { db.close(); } catch { /* ignore */ } resolve(false); };
        tx.onabort = () => { try { db.close(); } catch { /* ignore */ } resolve(false); };
      } catch {
        try { db.close(); } catch { /* ignore */ }
        resolve(false);
      }
    });
  }

  async function idbDeleteHandle(key) {
    const db = await openHandleDb();
    if (!db) return;
    return new Promise((resolve) => {
      try {
        const tx = db.transaction(HANDLE_STORE_NAME, "readwrite");
        tx.objectStore(HANDLE_STORE_NAME).delete(key);
        tx.oncomplete = () => { try { db.close(); } catch { /* ignore */ } resolve(); };
        tx.onerror = () => { try { db.close(); } catch { /* ignore */ } resolve(); };
        tx.onabort = () => { try { db.close(); } catch { /* ignore */ } resolve(); };
      } catch {
        try { db.close(); } catch { /* ignore */ }
        resolve();
      }
    });
  }

  class DesktopHostBridge {
    constructor() {
      this._seq = 0;
      this._pending = new Map();
      this._commandHandlers = [];
      this._listenerAttached = false;
      this._boundOnMessage = (ev) => this._onHostMessage(ev);
      this.ensureListener();
    }

    isActive() {
      return window.__P3D_BOOT__?.mode === "desktop";
    }

    hasNativeMessaging() {
      return !!(window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === "function");
    }

    ensureListener() {
      if (this._listenerAttached) return;
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.addEventListener === "function") {
        window.chrome.webview.addEventListener("message", this._boundOnMessage);
        this._listenerAttached = true;
      }
    }

    onCommand(handler) {
      if (typeof handler === "function") {
        this._commandHandlers.push(handler);
      }
    }

    _onHostMessage(ev) {
      let msg = ev && ev.data !== undefined ? ev.data : ev;
      if (typeof msg === "string") {
        try {
          msg = JSON.parse(msg);
        } catch {
          return;
        }
      }
      if (!msg || typeof msg !== "object") return;

      if (msg.reqId && this._pending.has(msg.reqId)) {
        const entry = this._pending.get(msg.reqId);
        this._pending.delete(msg.reqId);
        clearTimeout(entry.timer);
        entry.resolve(msg);
        return;
      }

      if (msg.type === "cmd") {
        for (const fn of this._commandHandlers) {
          try {
            fn(msg);
          } catch (err) {
            console.error("Desktop host command error:", err);
          }
        }
      }
    }

    request(payload, timeoutMs = 60000) {
      this.ensureListener();
      if (!this.hasNativeMessaging()) {
        return Promise.reject(new Error("Desktop WebView2 native bridge is not available."));
      }
      const reqId = `p3d_${++this._seq}_${Date.now()}`;
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          this._pending.delete(reqId);
          reject(new Error(`Desktop host timed out waiting for response to ${payload.type || "request"}.`));
        }, timeoutMs);
        this._pending.set(reqId, { resolve, reject, timer });
        try {
          window.chrome.webview.postMessage({ ...payload, reqId });
        } catch (err) {
          clearTimeout(timer);
          this._pending.delete(reqId);
          reject(err);
        }
      });
    }

    async fetchChunk(index) {
      const resp = await fetch(`https://p3d.local/model/chunk/${index}`, { cache: "no-store" });
      if (!resp.ok) {
        throw new Error(`Failed to fetch desktop model chunk ${index} (HTTP ${resp.status})`);
      }
      return await resp.arrayBuffer();
    }

    async fetchAppended(index) {
      const resp = await fetch(`https://p3d.local/model/appended/${index}`, { cache: "no-store" });
      if (!resp.ok) {
        throw new Error(`Failed to fetch desktop appended package ${index} (HTTP ${resp.status})`);
      }
      const hdrTitle = resp.headers && typeof resp.headers.get === "function"
        ? (resp.headers.get("X-P3D-Title") || "")
        : "";
      const bootTitles = window.__P3D_BOOT__?.appendedTitles;
      const bootTitle = Array.isArray(bootTitles) && bootTitles[index] ? String(bootTitles[index]) : "";
      return {
        arrayBuffer: await resp.arrayBuffer(),
        title: hdrTitle || bootTitle || `Appended ${index + 1}`
      };
    }

    async fetchReview() {
      const resp = await fetch("https://p3d.local/model/review.json", { cache: "no-store" });
      if (resp.status === 404 || resp.status === 204 || !resp.ok) {
        return null;
      }
      const raw = (await resp.text()).trim();
      if (!raw || raw === "{}") return null;
      try {
        const parsed = JSON.parse(raw);
        if (parsed && typeof parsed === "object" && (Array.isArray(parsed.viewpoints) || Array.isArray(parsed.reviewPins))) {
          return parsed;
        }
      } catch {
        // Ignore malformed initial review payload
      }
      return null;
    }

    save({ saveAs = false, forceOverwrite = false, payload, appendedPackages = [] }) {
      const req = {
        type: "save",
        saveAs: !!saveAs,
        payload,
        appendedPackages: Array.isArray(appendedPackages) ? appendedPackages : []
      };
      if (forceOverwrite) req.forceOverwrite = true;
      return this.request(req, 120000);
    }

    sync() {
      return this.request({ type: "sync" }, 60000);
    }
  }

  class UIController {
    constructor(store, sceneMgr, picker, cameraCtrl, sectionGizmo, desktopBridge = null) {
      this.store = store;
      this.sceneMgr = sceneMgr;
      this.picker = picker;
      this.cameraCtrl = cameraCtrl;
      this.sectionGizmo = sectionGizmo || null;
      this.desktopBridge = desktopBridge || null;

      this.displayUnit = ""; // "" = auto sourceUnit
      this.useGhostOnIsolate = true;

      // Active tool state: "select" | "measure-pt" | "measure-obj" | "place-pin" | "section-align-surface" | "section-align-line" | "section-place-gizmo"
      this.activeTool = "select";
      this._alignLinePt1 = null;
      this._alignLinePreviewGroup = null;
      this._planeOffsetSliderActive = false;
      this._secStatusToastTimer = 0;
      this._gizmoHudToastTimer = 0;
      this.enableSnap = true;
      this.showMeasureGuides = true;
      this.measureAxisLock = "none"; // "none" | "X" | "Y" | "Z"
      this._measurePendingPt = null;
      this._measurePendingCompId = 0;
      this._measurePreview = null; // { pA, pB, group, labelEl, dotAEl, dotBEl }
      this._measureLastCursor = null; // { rawHit, clientX, clientY }
      this._measurePreviewRawPt = null;
      this._nextMeasurementId = 1;
      this.measurements = []; // { id, title, pA, pB, midGl, distMeters, centerDistMeters, axisLock, labelEl, dotAEl, dotBEl, obj3d, guideGroup }

      this.viewpoints = []; // { id, name, camera, colorMode, sectionState, redlines: [] }
      this.reviewPins = []; // { id, title, severity, status, author, note, compId, cadHandle, sourceModel, pointGl, cameraState, markerEl, redlines: [] }
      this._editingPinId = null;
      this._pinFilterSeverity = "all";
      this._pinFilterStatus = "all";
      this._pinFilterSearch = "";
      this._hideResolvedPinsIn3D = false;
      this._orbitPivotGl = null;
      this._orbitPivotEl = null;
      this._handleLookupCache = null; // { compCount, byModelAndHandle, byUniqueHandle, sourceModels }
      this._reviewStorageKey = null;
      this._reviewStoragePrefix = null;
      this._reviewUpdatedAt = 0;
      this._loadedDiskReviewUpdatedAt = 0;
      this._lastDiskReviewUpdatedAt = 0;
      this._lastVerifyCancelReason = "";
      this._syncBtnResetTimer = 0;
      this._isReviewDirty = false;
      this._lastSavedSignature = '{"v":[],"p":[]}';
      this._saveFileHandle = null;
      this._saveFileHandleFromIdb = false;
      this._isSavingHtml = false;
      this._baseEmbeddedChars = 0;
      this._appendedPackages = []; // { title, b64, charLen, byteLength, embedded }

      // Navisworks Redline Markups State
      this.redlineColor = "#ef4444";
      this.redlineThickness = "medium"; // "thin" | "medium" | "thick"
      this.redlineFontSize = "medium";  // "small" | "medium" | "large"
      this.activeRedlineOwner = null;   // { kind: "viewpoint" | "pin", id: number } | null
      this.redlineOverlayVisible = false;
      this._redlineDrag = null;         // active drag gesture state
      this._redlinePendingText = null;  // pending inline text/callout editor state
      this._redlineHoveredShapeId = null;
      this._nextRedlineShapeId = 1;

      // Facet filter selections: field -> Set of selected values
      this.activeFacets = {
        sourceModel: new Set(),
        category: new Set(),
        lineNumber: new Set(),
        size: new Set(),
        spec: new Set(),
        service: new Set(),
        partType: new Set(),
        layer: new Set()
      };
      this.searchText = "";

      // Target FPS: 0 = Auto (VSync), 15 / 30 / 60 = FPS Lock (defaults to 15 FPS)
      this.targetFps = 15;
      this._fpsFrames = 0;
      this._fpsLastTime = performance.now();
      this._lastActiveFrameTime = performance.now();
      this._frameCostAccMs = 0;
      this._allBackToBackInWindow = false;
      this._lastHoverPickTime = 0;

      this._initUIEvents();
    }

    setFpsCap(fps, persist = false) {
      const valid = (fps === 0 || fps === 15 || fps === 30 || fps === 60) ? fps : 15;
      this.targetFps = valid;
      const sel = document.getElementById("select-fps-cap");
      if (sel && parseInt(sel.value, 10) !== valid) {
        sel.value = String(valid);
      }
      if (persist) {
        safeStorageSet("p3d_fps_cap", valid);
      }
      this._fpsFrames = 0;
      this._frameCostAccMs = 0;
      this._fpsLastTime = performance.now();
      this._lastActiveFrameTime = this._fpsLastTime;
      this._allBackToBackInWindow = false;
      this.sceneMgr.requestRender();
    }

    getEffectiveUnit() {
      return this.displayUnit || this.store.baseSourceUnit || "mm";
    }

    getNumericUnit() {
      const u = this.getEffectiveUnit();
      return u === "ft-in" ? "ft" : u;
    }

    onModelDataUpdated(fitCamera) {
      this._handleLookupCache = null;
      this.picker.invalidateCaches();
      this._updateHeaderTitle();
      this._buildFilterFacets();
      this._buildModelTree();
      this._buildModelsList();
      this._syncSectionUIFromScene(false);
      this._updateColorLegend();
      this._refreshQuickBom();

      let remappedAny = false;
      for (const p of this.reviewPins) {
        if (p.cadHandle && p.compId === 0) {
          const resolved = this._resolveCompIdByHandle(p.sourceModel || "", p.cadHandle);
          if (resolved > 0) {
            p.compId = resolved;
            remappedAny = true;
          }
        }
      }
      if (remappedAny) this._renderPinsList();

      if (fitCamera) {
        this.cameraCtrl.fitToBounds(
          this.sceneMgr.sceneBoundsGl.min,
          this.sceneMgr.sceneBoundsGl.max,
          "ISO"
        );
      }
    }

    updateFrame(frameCostMs, wasBackToBack = false) {
      // Adaptive Performance Governor (idle-aware & event-cadence-safe so waking from sleep
      // or scrolling the wheel slowly in On-Demand mode never triggers false DPR downscaling)
      const now = performance.now();
      if (now - this._lastActiveFrameTime > 400) {
        this._fpsFrames = 0;
        this._frameCostAccMs = 0;
        this._fpsLastTime = now;
        this._allBackToBackInWindow = true;
      } else if (!wasBackToBack) {
        this._allBackToBackInWindow = false;
      }
      this._lastActiveFrameTime = now;

      this._fpsFrames++;
      this._frameCostAccMs += (frameCostMs || 0);
      const elapsed = now - this._fpsLastTime;
      if (elapsed >= 500 && this._fpsFrames >= 3) {
        const avgCpuCost = this._frameCostAccMs / Math.max(1, this._fpsFrames);
        const actualFrameInterval = elapsed / Math.max(1, this._fpsFrames);
        const targetInterval = this.targetFps > 0 ? (1000.0 / this.targetFps) : 16.67;
        const isInteracting = this.cameraCtrl.isInteracting
          ? this.cameraCtrl.isInteracting()
          : !!(this.cameraCtrl._isDragging || this.cameraCtrl._anim || this.cameraCtrl.keysPressed.size > 0);
        // Only treat wall-clock frame interval as GPU-bound when all frames in the window were back-to-back
        const effectiveCost = (this._allBackToBackInWindow && actualFrameInterval > targetInterval * 1.15)
          ? Math.max(avgCpuCost, actualFrameInterval)
          : avgCpuCost;
        this.sceneMgr.adjustAdaptiveQuality(effectiveCost, targetInterval, isInteracting);

        this._fpsFrames = 0;
        this._frameCostAccMs = 0;
        this._fpsLastTime = now;
        this._allBackToBackInWindow = true;
      }

      // Project 3D measurement labels, live rubber-band preview, endpoint dots, review pins, and orbit pivot onto 2D screen overlay
      if (this.measurements.length > 0 || this.reviewPins.length > 0 || this._measurePreview || this._orbitPivotGl) {
        this._update3DOverlayPositions();
      }
    }

    _ensureOrbitPivotEl() {
      const overlay = document.getElementById("overlay-container");
      if (!overlay) return null;
      if (this._orbitPivotEl && this._orbitPivotEl.isConnected && this._orbitPivotEl.parentElement === overlay) {
        return this._orbitPivotEl;
      }
      let el = document.getElementById("orbit-pivot-dot");
      if (!el) {
        el = document.createElement("div");
        el.id = "orbit-pivot-dot";
      }
      if (el.parentElement !== overlay) {
        overlay.appendChild(el);
      }
      this._orbitPivotEl = el;
      return el;
    }

    _syncProjectionUI(mode) {
      const isOrtho = (mode || this.sceneMgr.projectionMode) === "orthographic";
      const btn = document.getElementById("btn-cam-projection");
      if (btn) {
        btn.textContent = isOrtho ? "Ortho" : "Persp";
        btn.classList.toggle("ortho", isOrtho);
        btn.setAttribute("aria-pressed", isOrtho ? "true" : "false");
        btn.title = isOrtho
          ? "Orthographic Projection active — click or press P for Perspective"
          : "Toggle Perspective / Orthographic Projection (P)";
      }
    }

    _updateHeaderTitle() {
      const titleEl = document.getElementById("header-model-title");
      if (titleEl && this.store.models.length > 0) {
        titleEl.textContent = this.store.models.map((m) => m.title).join(" + ");
      }
    }

    _syncNavModeUI(mode) {
      const orbitBtn = document.getElementById("btn-mode-orbit");
      const walkBtn = document.getElementById("btn-mode-walk");
      const walkHud = document.getElementById("walk-hud");
      const isWalk = mode === "walk";
      orbitBtn?.classList.toggle("active", !isWalk);
      walkBtn?.classList.toggle("active", isWalk);
      walkHud?.classList.toggle("visible", isWalk);
    }

    _syncWalkSpeedInput(speed) {
      const input = document.getElementById("walk-speed-input");
      if (input && document.activeElement !== input) {
        input.value = String(Number(speed.toFixed(2)));
      }
    }

    _initUIEvents() {
      // Keep Walk/Orbit UI, Walk Speed input, Projection toggle, and Cursor-Pivot indicator synced with CameraController
      this.cameraCtrl.onModeChange = (mode) => this._syncNavModeUI(mode);
      this.cameraCtrl.onWalkSpeedChange = (speed) => this._syncWalkSpeedInput(speed);
      this.cameraCtrl.onProjectionChange = (mode) => {
        this._syncProjectionUI(mode);
        this._update3DOverlayPositions();
      };
      this.cameraCtrl.onPickOrbitPivot = (clientX, clientY) => {
        if (this.activeTool !== "select") return null;
        if (this.sectionGizmo && typeof this.sectionGizmo.isDragging === "function" && this.sectionGizmo.isDragging()) {
          return null;
        }
        return this.picker.pick3DPoint(clientX, clientY, false)?.pointGl || null;
      };
      this.cameraCtrl.onOrbitPivotChange = (pt) => {
        this._orbitPivotGl = pt
          ? (typeof pt.clone === "function" ? pt.clone() : new THREE.Vector3(pt.x, pt.y, pt.z))
          : null;
        this._update3DOverlayPositions();
      };
      this._ensureOrbitPivotEl();
      this._syncProjectionUI(this.sceneMgr.projectionMode);
      this.sceneMgr.onResize = () => {
        this._update3DOverlayPositions();
        this._resizeRedlineCanvas();
        this.sectionGizmo?.updateScaleForCamera();
      };
      this.cameraCtrl.onBeforePointerDown = (e) => {
        if (this._isRedlineTool(this.activeTool)) return true;
        if (this.activeTool !== "select") return false;
        return this.sectionGizmo ? this.sectionGizmo.onPointerDown(e) : false;
      };
      this.cameraCtrl.onUserCameraManipulate = () => {
        this._onUserCameraMovedAwayFromRedline();
      };
      if (this.sectionGizmo) {
        this.sectionGizmo.isInteractionAllowed = () => this.activeTool === "select";
        this.sectionGizmo.onChanged = () => this._syncSectionUIFromScene(true);
        this.sectionGizmo.onPlaneSelected = () => this._syncSectionUIFromScene(false);
        this.sectionGizmo.onDragHud = (info) => this._updateSectionDragHud(info);
      }

      if (this.desktopBridge) {
        this.desktopBridge.onCommand((cmd) => this._handleDesktopHostCommand(cmd));
      }

      // Global focus hygiene: blur selects, checkboxes, ranges, and color pickers after interaction
      // so Walk mode WASD keys NEVER get trapped by side-panel or topbar controls!
      document.addEventListener("change", (e) => {
        const el = e.target;
        if (!el) return;
        if (el.closest && el.closest(".pin-edit-form")) return;
        const tag = el.tagName;
        if (tag === "SELECT") {
          el.blur();
        } else if (tag === "INPUT") {
          const t = (el.type || "").toLowerCase();
          if (t === "checkbox" || t === "radio" || t === "range" || t === "color") {
            el.blur();
          }
        }
      });

      // Allow pressing Escape inside any text input/textarea to release focus back to the 3D viewport (Walk WASD)
      document.addEventListener("keydown", (e) => {
        if (e.key !== "Escape" || e.defaultPrevented) return;
        const el = document.activeElement;
        if (el && (el.tagName === "INPUT" || el.tagName === "TEXTAREA" || el.tagName === "SELECT")) {
          e.preventDefault();
          e.stopPropagation();
          el.blur();
        }
      });

      // Panel collapse toggles + Resizable left/right panels
      this._initPanelResizers();

      // Tab buttons
      document.querySelectorAll(".tab-btn").forEach((btn) => {
        btn.addEventListener("click", () => {
          const group = btn.dataset.group;
          const target = btn.dataset.target;
          document.querySelectorAll(`.tab-btn[data-group="${group}"]`).forEach((b) => b.classList.remove("active"));
          document.querySelectorAll(`.tab-pane[data-group="${group}"]`).forEach((p) => p.classList.remove("active"));
          btn.classList.add("active");
          document.getElementById(target)?.classList.add("active");
          if (target === "tab-bom") this._refreshQuickBom();
          if (target === "tab-section") this._syncSectionUIFromScene(false);
          btn.blur();
        });
      });

      // Theme toggle (AutoCAD CUI Classic <-> Dark Mode, session-only)
      document.getElementById("btn-theme-toggle")?.addEventListener("click", (e) => {
        const html = document.documentElement;
        const next = html.getAttribute("data-theme") === "dark" ? "classic" : "dark";
        html.setAttribute("data-theme", next);
        this.sceneMgr.requestRender();
        e.currentTarget.blur();
      });

      // Target FPS selector: Auto (VSync) or 15 / 30 / 60 FPS Lock
      const fpsSelect = document.getElementById("select-fps-cap");
      if (fpsSelect) {
        const savedFpsRaw = safeStorageGet("p3d_fps_cap");
        const savedFps = savedFpsRaw !== null ? parseInt(savedFpsRaw, 10) : NaN;
        const initialFps = Number.isFinite(savedFps) ? savedFps : parseInt(fpsSelect.value, 10);
        this.setFpsCap(Number.isFinite(initialFps) ? initialFps : 15, false);
        fpsSelect.addEventListener("change", (e) => {
          const parsed = parseInt(e.target.value, 10);
          this.setFpsCap(Number.isFinite(parsed) ? parsed : 15, true);
        });
      }

      // Color-by dropdown
      document.getElementById("select-color-by")?.addEventListener("change", (e) => {
        this.sceneMgr.applyColorMode(e.target.value);
        this._updateColorLegend();
      });

      // Selection Highlight Color Picker + Quick Swatch Presets
      this._initSelectionColorControl();

      // Unit switcher
      document.getElementById("select-units")?.addEventListener("change", (e) => {
        this.displayUnit = e.target.value;
        this._refreshInspector();
        this._syncSectionUIFromScene(false);
        this._refreshMeasurementLabels();
        this._refreshPreviewLabel();
        this._refreshQuickBom();
      });

      // 3-Mode Insulation Control (Off / Translucent + Opacity Slider / Solid Cladding)
      this._initInsulationControls();

      // Topbar Sync (reload latest HTML from disk/shared folder while keeping current view)
      document.getElementById("btn-sync-topbar")?.addEventListener("click", (e) => {
        e.currentTarget.blur();
        this._syncFromDiskFile();
      });

      // Topbar Save (in-place overwrite via File System Access API)
      document.getElementById("btn-save-topbar")?.addEventListener("click", (e) => {
        this._saveHtmlWithMarkups({ saveAs: false });
        e.currentTarget.blur();
      });

      // Append .p3dweb model (button + drag & drop)
      const fileInput = document.getElementById("file-append-input");
      document.getElementById("btn-append-model")?.addEventListener("click", (e) => {
        fileInput?.click();
        e.currentTarget.blur();
      });
      fileInput?.addEventListener("change", async (e) => {
        if (e.target.files?.length) {
          await this._appendFiles(e.target.files);
          fileInput.value = "";
        }
      });

      const dropOverlay = document.getElementById("drop-overlay");
      window.addEventListener("dragover", (e) => {
        e.preventDefault();
        if (dropOverlay) dropOverlay.style.display = "flex";
      });
      window.addEventListener("dragleave", (e) => {
        if (e.target === dropOverlay && dropOverlay) {
          dropOverlay.style.display = "none";
        }
      });
      window.addEventListener("drop", async (e) => {
        e.preventDefault();
        if (dropOverlay) dropOverlay.style.display = "none";
        if (e.dataTransfer?.files?.length) {
          await this._appendFiles(e.dataTransfer.files);
        }
      });

      // View preset buttons under ViewCube
      document.querySelectorAll("[data-view-preset]").forEach((btn) => {
        btn.addEventListener("click", () => {
          this._onUserCameraMovedAwayFromRedline();
          const preset = btn.dataset.viewPreset;
          if (preset === "FIT") {
            this.cameraCtrl.fitToBounds();
          } else {
            this.cameraCtrl.setPresetOrientation(preset);
          }
          btn.blur();
        });
      });

      // Perspective / Orthographic projection toggle button under ViewCube
      document.getElementById("btn-cam-projection")?.addEventListener("click", (e) => {
        this._onUserCameraMovedAwayFromRedline();
        if (typeof this.cameraCtrl.toggleProjectionMode === "function") {
          this.cameraCtrl.toggleProjectionMode();
        }
        this._syncProjectionUI(this.sceneMgr.projectionMode);
        e.currentTarget.blur();
      });

      // Bottom Navisworks Toolbar
      const orbitBtn = document.getElementById("btn-mode-orbit");
      const walkBtn = document.getElementById("btn-mode-walk");

      orbitBtn?.addEventListener("click", () => {
        this.cameraCtrl.setMode("orbit");
        orbitBtn.blur();
      });

      walkBtn?.addEventListener("click", () => {
        this.cameraCtrl.setMode("walk");
        walkBtn.blur();
      });

      // Numeric Walk Speed input (replaces range slider)
      const walkSpeedInput = document.getElementById("walk-speed-input");
      if (walkSpeedInput) {
        this._syncWalkSpeedInput(this.cameraCtrl.walkSpeed);
        let speedBeforeEdit = this.cameraCtrl.walkSpeed;
        let cancelledEdit = false;

        walkSpeedInput.addEventListener("focus", () => {
          speedBeforeEdit = this.cameraCtrl.walkSpeed;
          cancelledEdit = false;
        });
        walkSpeedInput.addEventListener("input", () => {
          const parsed = parseFloat(walkSpeedInput.value);
          if (Number.isFinite(parsed) && parsed > 0) {
            this.cameraCtrl.setWalkSpeed(parsed);
          }
        });
        const commitWalkSpeed = () => {
          if (cancelledEdit) return;
          const parsed = parseFloat(walkSpeedInput.value);
          if (Number.isFinite(parsed) && parsed > 0) {
            this.cameraCtrl.setWalkSpeed(parsed);
          }
          walkSpeedInput.value = String(Number(this.cameraCtrl.walkSpeed.toFixed(2)));
        };
        walkSpeedInput.addEventListener("change", commitWalkSpeed);
        walkSpeedInput.addEventListener("blur", () => {
          if (cancelledEdit) {
            cancelledEdit = false;
            return;
          }
          commitWalkSpeed();
        });
        const walkResumeCodes = new Set(["KeyW", "KeyA", "KeyS", "KeyD", "KeyQ", "KeyE"]);
        const walkResumeKeys = new Set(["w", "a", "s", "d", "q", "e"]);
        walkSpeedInput.addEventListener("keydown", (e) => {
          if (!e.ctrlKey && !e.metaKey && !e.altKey &&
              (walkResumeCodes.has(e.code) || walkResumeKeys.has((e.key || "").toLowerCase()))) {
            // None of W/A/S/D/Q/E are valid speed digits: commit speed, release focus, and let CameraController move immediately
            e.preventDefault();
            commitWalkSpeed();
            walkSpeedInput.blur();
            return;
          }
          if (e.key === "+" || e.key === "-") {
            e.preventDefault();
            return;
          }
          if (e.key === "Enter") {
            e.preventDefault();
            commitWalkSpeed();
            walkSpeedInput.blur();
          } else if (e.key === "Escape") {
            e.preventDefault();
            e.stopPropagation();
            cancelledEdit = true;
            this.cameraCtrl.setWalkSpeed(speedBeforeEdit);
            walkSpeedInput.value = String(Number(this.cameraCtrl.walkSpeed.toFixed(2)));
            walkSpeedInput.blur();
          }
        });

        // Allow mouse-wheel speed adjustments even when cursor is over the Walk HUD banner
        document.getElementById("walk-hud")?.addEventListener("wheel", (e) => {
          if (this.cameraCtrl.mode !== "walk") return;
          e.preventDefault();
          this.cameraCtrl.adjustWalkSpeedByWheel(e.deltaY);
          if (document.activeElement === walkSpeedInput) {
            walkSpeedInput.value = String(Number(this.cameraCtrl.walkSpeed.toFixed(2)));
          }
        }, { passive: false });
      }

      document.getElementById("btn-fit-all")?.addEventListener("click", (e) => {
        this._onUserCameraMovedAwayFromRedline();
        this.cameraCtrl.fitToBounds();
        e.currentTarget.blur();
      });

      document.getElementById("btn-zoom-selected")?.addEventListener("click", (e) => {
        this._onUserCameraMovedAwayFromRedline();
        this.zoomToSelected();
        e.currentTarget.blur();
      });

      document.getElementById("btn-isolate-sel")?.addEventListener("click", (e) => {
        if (this.sceneMgr.selectedCompIds.size > 0) {
          this.sceneMgr.isolateComponents(new Set(this.sceneMgr.selectedCompIds), this.useGhostOnIsolate);
          this._refreshQuickBom();
        }
        e.currentTarget.blur();
      });

      const ghostBtn = document.getElementById("btn-ghost-toggle");
      ghostBtn?.addEventListener("click", () => {
        this.useGhostOnIsolate = !this.useGhostOnIsolate;
        ghostBtn.classList.toggle("active", this.useGhostOnIsolate);
        this.sceneMgr.toggleGhostRestForActiveIsolation();
        this._refreshQuickBom();
        ghostBtn.blur();
      });

      document.getElementById("btn-hide-sel")?.addEventListener("click", (e) => {
        if (this.sceneMgr.selectedCompIds.size > 0) {
          this.sceneMgr.hideComponents(new Set(this.sceneMgr.selectedCompIds));
          this._refreshInspector();
          this._refreshQuickBom();
        }
        e.currentTarget.blur();
      });

      document.getElementById("btn-show-all")?.addEventListener("click", (e) => {
        this.sceneMgr.showAllComponents();
        this._refreshQuickBom();
        e.currentTarget.blur();
      });

      // Quick jump buttons on bottom toolbar for right-panel tools
      document.getElementById("btn-tool-section")?.addEventListener("click", (e) => {
        this._openRightTab("tab-section");
        if (!this.sceneMgr.sectionEnabled) {
          this.sceneMgr.sectionEnabled = true;
          this.sceneMgr.updateClippingPlanes();
          this._syncSectionUIFromScene(false);
        }
        e.currentTarget.blur();
      });

      document.getElementById("btn-tool-measure")?.addEventListener("click", (e) => {
        this._openRightTab("tab-measure");
        this._setActiveTool(this.activeTool === "measure-pt" ? "select" : "measure-pt");
        e.currentTarget.blur();
      });

      document.getElementById("btn-tool-pins")?.addEventListener("click", (e) => {
        this._openRightTab("tab-viewpoints");
        e.currentTarget.blur();
      });

      document.getElementById("btn-tool-bom")?.addEventListener("click", (e) => {
        this._openRightTab("tab-bom");
        e.currentTarget.blur();
      });

      // Left Panel Filter Search & Actions
      const searchInput = document.getElementById("filter-search-input");
      searchInput?.addEventListener("input", () => {
        this.searchText = searchInput.value.trim().toLowerCase();
        this._buildModelTree();
      });
      searchInput?.addEventListener("keydown", (e) => {
        if (e.key === "Enter") searchInput.blur();
      });

      document.getElementById("btn-filter-isolate")?.addEventListener("click", (e) => {
        const matched = this._getFilteredComponentSet();
        this.sceneMgr.isolateComponents(matched, this.useGhostOnIsolate);
        this._refreshQuickBom();
        e.currentTarget.blur();
      });

      document.getElementById("btn-filter-select")?.addEventListener("click", (e) => {
        const matched = this._getFilteredComponentSet();
        this.sceneMgr.setSelection(Array.from(matched));
        this._refreshInspector();
        this._refreshQuickBom();
        e.currentTarget.blur();
      });

      document.getElementById("btn-filter-reset")?.addEventListener("click", (e) => {
        for (const set of Object.values(this.activeFacets)) set.clear();
        if (searchInput) searchInput.value = "";
        this.searchText = "";
        document.querySelectorAll(".facet-checkbox").forEach((cb) => { cb.checked = false; });
        this.sceneMgr.showAllComponents();
        this.sceneMgr.setSelection([]);
        this._buildModelTree();
        this._refreshInspector();
        this._refreshQuickBom();
        e.currentTarget.blur();
      });

      // Navisworks Section Controls
      this._bindSectionControls();

      // Navisworks Measure Controls
      this._bindMeasureControls();

      // Viewpoints & Review Pins Controls
      this._bindViewpointsAndPinsControls();

      // Quick BOM Controls
      document.getElementById("select-bom-scope")?.addEventListener("change", () => this._refreshQuickBom());
      document.getElementById("btn-export-bom-csv")?.addEventListener("click", (e) => {
        this._exportBomCsv();
        e.currentTarget.blur();
      });

      // Property search filter
      const propSearchInput = document.getElementById("prop-search-input");
      propSearchInput?.addEventListener("input", () => this._refreshInspector());
      propSearchInput?.addEventListener("keydown", (e) => {
        if (e.key === "Enter") propSearchInput.blur();
      });

      // Keyboard shortcuts for active tools (Measure Axis Lock X/Y/Z, Esc cancel)
      window.addEventListener("keydown", (e) => this._onToolKeyDown(e));

      // 3D Viewport Click / Hover / Double-Click
      const canvas = this.sceneMgr.canvas;
      canvas.addEventListener("mousemove", (e) => this._onCanvasMouseMove(e));
      canvas.addEventListener("mouseleave", () => {
        this.sceneMgr.setHoveredCompId(0);
        const snapEl = document.getElementById("snap-indicator");
        if (snapEl) snapEl.style.display = "none";
      });
      canvas.addEventListener("click", (e) => this._onCanvasClick(e));
      canvas.addEventListener("dblclick", (e) => this._onCanvasDblClick(e));
    }

    /* ==================== RESIZABLE LEFT & RIGHT PANELS ==================== */

    _initPanelResizers() {
      const leftPanel = document.getElementById("left-panel");
      const rightPanel = document.getElementById("right-panel");
      const resizerLeft = document.getElementById("resizer-left");
      const resizerRight = document.getElementById("resizer-right");
      const workspace = document.querySelector(".workspace");

      const clampPanelWidth = (side, desired) => {
        const wsW = workspace ? workspace.getBoundingClientRect().width : window.innerWidth;
        const otherPanel = side === "left" ? rightPanel : leftPanel;
        const otherW = (otherPanel && !otherPanel.classList.contains("collapsed"))
          ? otherPanel.getBoundingClientRect().width
          : 0;
        const maxW = Math.min(720, Math.max(220, wsW - otherW - 260));
        return Math.round(Math.max(220, Math.min(maxW, desired)));
      };

      // Restore persisted widths if valid and sync WebGL canvas aspect ratio immediately
      const savedLeft = parseInt(safeStorageGet("p3d_left_panel_width") || "", 10);
      if (leftPanel && Number.isFinite(savedLeft) && savedLeft >= 220) {
        leftPanel.style.width = `${clampPanelWidth("left", savedLeft)}px`;
      }
      const savedRight = parseInt(safeStorageGet("p3d_right_panel_width") || "", 10);
      if (rightPanel && Number.isFinite(savedRight) && savedRight >= 220) {
        rightPanel.style.width = `${clampPanelWidth("right", savedRight)}px`;
      }
      this.sceneMgr.resize();

      const setupResizer = (resizer, panel, side, defaultWidth, storageKey) => {
        if (!resizer || !panel) return;
        let drag = null;

        resizer.addEventListener("pointerdown", (e) => {
          if ((e.pointerType === "mouse" && e.button !== 0) || panel.classList.contains("collapsed")) return;
          e.preventDefault();
          const activeEl = document.activeElement;
          if (activeEl && activeEl !== document.body && typeof activeEl.blur === "function") {
            activeEl.blur();
          }
          drag = {
            pointerId: e.pointerId,
            startX: e.clientX,
            startWidth: panel.getBoundingClientRect().width
          };
          if (typeof resizer.setPointerCapture === "function") {
            try { resizer.setPointerCapture(e.pointerId); } catch { /* ignore */ }
          }
          panel.classList.add("resizing");
          resizer.classList.add("dragging");
          document.body.classList.add("is-resizing-panels");
        });

        window.addEventListener("pointermove", (e) => {
          if (!drag || e.pointerId !== drag.pointerId) return;
          const dx = e.clientX - drag.startX;
          const rawW = side === "left" ? (drag.startWidth + dx) : (drag.startWidth - dx);
          const nextW = clampPanelWidth(side, rawW);
          panel.style.width = `${nextW}px`;
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        });

        const endResize = (e) => {
          if (!drag) return;
          if (e && typeof e.pointerId === "number" && e.pointerId !== drag.pointerId) return;
          const pid = drag.pointerId;
          drag = null;
          if (typeof resizer.releasePointerCapture === "function") {
            try { resizer.releasePointerCapture(pid); } catch { /* ignore */ }
          }
          panel.classList.remove("resizing");
          resizer.classList.remove("dragging");
          document.body.classList.remove("is-resizing-panels");
          const finalW = Math.round(panel.getBoundingClientRect().width);
          safeStorageSet(storageKey, finalW);
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        };

        window.addEventListener("pointerup", endResize);
        window.addEventListener("pointercancel", endResize);
        window.addEventListener("blur", () => endResize(null));

        resizer.addEventListener("dblclick", () => {
          if (panel.classList.contains("collapsed")) return;
          const resetW = clampPanelWidth(side, defaultWidth);
          panel.classList.add("resizing");
          panel.style.width = `${resetW}px`;
          void panel.offsetWidth;
          panel.classList.remove("resizing");
          safeStorageSet(storageKey, resetW);
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        });
      };

      setupResizer(resizerLeft, leftPanel, "left", LEFT_PANEL_DEFAULT_WIDTH, "p3d_left_panel_width");
      setupResizer(resizerRight, rightPanel, "right", RIGHT_PANEL_DEFAULT_WIDTH, "p3d_right_panel_width");

      // Collapse/expand toggles stay in sync with resizers
      document.getElementById("btn-toggle-left")?.addEventListener("click", (e) => {
        const collapsed = leftPanel.classList.toggle("collapsed");
        resizerLeft?.classList.toggle("hidden", collapsed);
        setTimeout(() => {
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        }, 160);
        e.currentTarget.blur();
      });

      document.getElementById("btn-toggle-right")?.addEventListener("click", (e) => {
        const collapsed = rightPanel.classList.toggle("collapsed");
        resizerRight?.classList.toggle("hidden", collapsed);
        setTimeout(() => {
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        }, 160);
        e.currentTarget.blur();
      });

      // Protect minimum viewport width if browser window shrinks (including default-width panels)
      window.addEventListener("resize", () => {
        if (leftPanel && !leftPanel.classList.contains("collapsed")) {
          const curLeft = parseFloat(leftPanel.style.width) || leftPanel.getBoundingClientRect().width;
          const clampedLeft = clampPanelWidth("left", curLeft);
          if (clampedLeft < curLeft || leftPanel.style.width) {
            leftPanel.style.width = `${clampedLeft}px`;
          }
        }
        if (rightPanel && !rightPanel.classList.contains("collapsed")) {
          const curRight = parseFloat(rightPanel.style.width) || rightPanel.getBoundingClientRect().width;
          const clampedRight = clampPanelWidth("right", curRight);
          if (clampedRight < curRight || rightPanel.style.width) {
            rightPanel.style.width = `${clampedRight}px`;
          }
        }
        this.sceneMgr.resize();
        this._update3DOverlayPositions();
      });
    }

    /* ==================== SELECTION HIGHLIGHT COLOR ==================== */

    _initSelectionColorControl() {
      const colorInput = document.getElementById("input-selection-color");
      const presetsBtn = document.getElementById("btn-sel-color-presets");
      const popover = document.getElementById("sel-color-popover");
      const swatches = document.querySelectorAll(".sel-swatch");

      const applyColor = (hex) => {
        if (!hex || !/^#[0-9a-f]{6}$/i.test(hex)) return;
        const norm = hex.toLowerCase();
        this.sceneMgr.setSelectionColor(norm);
        if (colorInput && colorInput.value.toLowerCase() !== norm) {
          colorInput.value = norm;
        }
        swatches.forEach((sw) => {
          sw.classList.toggle("active", (sw.dataset.selColor || "").toLowerCase() === norm);
        });
        safeStorageSet("p3d_selection_color", norm);
      };

      const saved = safeStorageGet("p3d_selection_color");
      applyColor(saved || this.sceneMgr.selectionColorHex || "#26c7ff");

      colorInput?.addEventListener("input", (e) => applyColor(e.target.value));
      colorInput?.addEventListener("change", (e) => applyColor(e.target.value));

      presetsBtn?.addEventListener("click", (e) => {
        e.stopPropagation();
        popover?.classList.toggle("open");
        presetsBtn.blur();
      });

      swatches.forEach((sw) => {
        sw.addEventListener("click", (e) => {
          e.stopPropagation();
          applyColor(sw.dataset.selColor);
          popover?.classList.remove("open");
          sw.blur();
        });
      });

      document.addEventListener("click", (e) => {
        if (popover && popover.classList.contains("open") && !e.target.closest(".sel-color-ctrl")) {
          popover.classList.remove("open");
        }
      });
    }

    /* ==================== 3-MODE INSULATION CONTROL ==================== */

    _initInsulationControls() {
      const modeSelect = document.getElementById("select-insulation-mode");
      const opacityWrap = document.getElementById("insul-opacity-wrap");
      const opacitySlider = document.getElementById("slider-insulation-opacity");
      const opacityVal = document.getElementById("insul-opacity-val");

      const applyMode = (mode, persist) => {
        const norm = (mode === "off" || mode === "solid") ? mode : "translucent";
        this.sceneMgr.setInsulationMode(norm);
        if (modeSelect && modeSelect.value !== norm) {
          modeSelect.value = norm;
        }
        if (opacityWrap) {
          opacityWrap.classList.toggle("hidden", norm !== "translucent");
        }
        if (persist) {
          safeStorageSet("p3d_insulation_mode", norm);
        }
      };

      const applyOpacityPct = (pct, persist) => {
        const clamped = Math.max(10, Math.min(85, Math.round(pct)));
        this.sceneMgr.setInsulationOpacity(clamped / 100.0);
        if (opacitySlider && parseInt(opacitySlider.value, 10) !== clamped) {
          opacitySlider.value = String(clamped);
        }
        if (opacityVal) {
          opacityVal.textContent = `${clamped}%`;
        }
        if (persist) {
          safeStorageSet("p3d_insulation_opacity", clamped);
        }
      };

      const savedMode = safeStorageGet("p3d_insulation_mode");
      applyMode(savedMode || (modeSelect ? modeSelect.value : "translucent"), false);

      const savedOpacity = parseInt(safeStorageGet("p3d_insulation_opacity") || "", 10);
      applyOpacityPct(Number.isFinite(savedOpacity) ? savedOpacity : 35, false);

      modeSelect?.addEventListener("change", (e) => {
        applyMode(e.target.value, true);
      });

      opacitySlider?.addEventListener("input", (e) => {
        const val = parseInt(e.target.value, 10);
        if (Number.isFinite(val)) applyOpacityPct(val, false);
      });

      opacitySlider?.addEventListener("change", (e) => {
        const val = parseInt(e.target.value, 10);
        if (Number.isFinite(val)) applyOpacityPct(val, true);
      });
    }

    /* ==================== ACTIVE TOOL MANAGEMENT ==================== */

    _isRedlineTool(tool) {
      return typeof tool === "string" && tool.startsWith("redline-");
    }

    _setActiveTool(tool) {
      if (this._redlinePendingText && tool !== this.activeTool) {
        this._commitRedlineInlineText();
      }
      this._redlineDrag = null;
      this._redlineHoveredShapeId = null;

      this.activeTool = tool;
      this._measurePendingPt = null;
      this._measurePendingCompId = 0;
      this._measureLastCursor = null;
      this._alignLinePt1 = null;
      this._clearMeasurePreview();
      this._clearAlignLinePreview();
      this.sceneMgr.setHoveredCompId(0);
      if (tool !== "select") {
        this.sectionGizmo?.clearHover();
      }

      document.getElementById("btn-meas-pt")?.classList.toggle("active", tool === "measure-pt");
      document.getElementById("btn-meas-obj")?.classList.toggle("active", tool === "measure-obj");
      document.getElementById("btn-tool-measure")?.classList.toggle("active", tool.startsWith("measure"));
      document.getElementById("btn-start-place-pin")?.classList.toggle("active", tool === "place-pin");
      document.getElementById("btn-sec-align-surface")?.classList.toggle("active", tool === "section-align-surface");
      document.getElementById("btn-sec-align-line")?.classList.toggle("active", tool === "section-align-line");
      document.getElementById("btn-sec-place-gizmo")?.classList.toggle("active", tool === "section-place-gizmo");
      document.getElementById("btn-tool-pins")?.classList.toggle("active", tool === "place-pin" || this._isRedlineTool(tool));

      document.querySelectorAll("[data-redline-tool]").forEach((btn) => {
        btn.classList.toggle("active", btn.dataset.redlineTool === tool);
      });

      const redlineCanvas = document.getElementById("redline-canvas");
      if (redlineCanvas) {
        const isRl = this._isRedlineTool(tool);
        redlineCanvas.classList.toggle("drawing-active", isRl && tool !== "redline-erase");
        redlineCanvas.classList.toggle("erase-active", tool === "redline-erase");
      }

      const snapEl = document.getElementById("snap-indicator");
      if (snapEl &&
          tool !== "measure-pt" &&
          tool !== "place-pin" &&
          tool !== "section-align-surface" &&
          tool !== "section-align-line" &&
          tool !== "section-place-gizmo") {
        snapEl.style.display = "none";
      }

      const secStatus = document.getElementById("section-status-text");
      if (secStatus) {
        if (this._secStatusToastTimer) {
          clearTimeout(this._secStatusToastTimer);
          this._secStatusToastTimer = 0;
        }
        if (tool === "section-align-surface") {
          secStatus.style.display = "block";
          secStatus.textContent = "Click any surface on the 3D model to snap the active cutting plane (Esc to cancel).";
        } else if (tool === "section-align-line") {
          secStatus.style.display = "block";
          secStatus.textContent = "Align to Line: Click Point 1 on a pipe centerline or edge (Esc to cancel).";
        } else if (tool === "section-place-gizmo") {
          secStatus.style.display = "block";
          secStatus.textContent = "Place Gizmo: Click any 3D point to pin the RGB Gizmo & Rotate pivot (Esc to cancel).";
        } else {
          secStatus.style.display = "none";
          secStatus.textContent = "";
        }
      }

      if (tool === "measure-pt") {
        const lockTxt = this.measureAxisLock === "none" ? "Free" : `Lock ${this.measureAxisLock}`;
        this._updateMeasureStatus(`Point-to-Point [${lockTxt}]: Click Point 1 on 3D model...`);
      } else if (tool === "measure-obj") {
        this._updateMeasureStatus("Shortest Distance: Click Component 1 on 3D model...");
      } else {
        this._updateMeasureStatus("Select a measurement mode above.");
      }

      this._updateRedlineToolStatus(tool);

      this.sceneMgr.canvas.style.cursor =
        (tool === "section-align-surface" || tool === "section-align-line" || tool === "section-place-gizmo" || tool === "measure-pt" || tool === "measure-obj" || tool === "place-pin" || this._isRedlineTool(tool))
          ? "crosshair"
          : "";

      this._renderRedlineCanvas();
    }

    _updateRedlineToolStatus(tool) {
      const el = document.getElementById("redline-status-text");
      if (!el) return;
      const hints = {
        "redline-cloud": "Revision Cloud: Drag a box over the model to draw a scalloped revision cloud (Esc to exit).",
        "redline-arrow": "Arrow: Drag from tail to target point to draw a directional arrow (Esc to exit).",
        "redline-callout": "Callout: Drag from target point on model to text box location, then type comment.",
        "redline-text": "Text: Click anywhere on the model viewport to type an inline text annotation.",
        "redline-freehand": "Freehand: Click and drag on the viewport to sketch freehand markup.",
        "redline-box": "Box: Drag a rectangle region on the viewport.",
        "redline-ellipse": "Ellipse: Drag an ellipse / circle highlight on the viewport.",
        "redline-erase": "Erase: Click any Redline cloud, arrow, callout, or text shape on screen to delete it."
      };
      el.textContent = hints[tool] || "Select a Redline tool above to draw clouds, arrows, callouts, or text on the model.";
    }

    _isTextInputElement(el) {
      if (!el || el.nodeType !== 1) return false;
      if (el.isContentEditable) return true;
      const tag = el.tagName;
      if (tag === "TEXTAREA") return true;
      if (tag === "INPUT") {
        const t = (el.type || "text").toLowerCase();
        return !["checkbox", "radio", "range", "color", "button", "submit", "reset", "file"].includes(t);
      }
      return false;
    }

    _onToolKeyDown(e) {
      if ((this.cameraCtrl._isTextInputFocused && this.cameraCtrl._isTextInputFocused()) ||
          this._isTextInputElement(document.activeElement) ||
          this._isTextInputElement(e.target)) {
        return;
      }

      // Ctrl+Z Undo for active Redline owner
      if ((e.ctrlKey || e.metaKey) && !e.altKey && (e.key === "z" || e.key === "Z")) {
        const owner = this._getActiveRedlineOwnerObject();
        if (owner && Array.isArray(owner.redlines) && owner.redlines.length > 0 && this.redlineOverlayVisible) {
          e.preventDefault();
          this._undoLastRedline();
          return;
        }
      }

      if (e.ctrlKey || e.metaKey || e.altKey) return;

      if (e.key === "Escape") {
        if (this._editingPinId !== null) {
          this._editingPinId = null;
          this._renderPinsList();
          return;
        }
        if (this._redlinePendingText) {
          this._cancelRedlineInlineText();
          return;
        }
        if (this._redlineDrag) {
          this._redlineDrag = null;
          this._renderRedlineCanvas();
          return;
        }
        if (this.activeTool === "measure-pt" && this._measurePendingPt) {
          this._measurePendingPt = null;
          this._measureLastCursor = null;
          this._clearMeasurePreview();
          const lockTxt = this.measureAxisLock === "none" ? "Free" : `Lock ${this.measureAxisLock}`;
          this._updateMeasureStatus(`Point-to-Point [${lockTxt}]: Click Point 1 on 3D model...`);
          return;
        }
        if (this.activeTool !== "select") {
          this._setActiveTool("select");
          return;
        }
      }

      if (document.activeElement && document.activeElement.tagName === "SELECT") return;

      if (!e.repeat && (e.code === "KeyP" || (e.key || "").toLowerCase() === "p")) {
        if (typeof this.cameraCtrl.toggleProjectionMode === "function") {
          e.preventDefault();
          this._onUserCameraMovedAwayFromRedline();
          this.cameraCtrl.toggleProjectionMode();
          this._syncProjectionUI(this.sceneMgr.projectionMode);
          return;
        }
      }

      if (this.activeTool === "measure-pt") {
        if (e.code === "KeyX") {
          this._setMeasureAxisLock(this.measureAxisLock === "X" ? "none" : "X");
        } else if (e.code === "KeyY") {
          this._setMeasureAxisLock(this.measureAxisLock === "Y" ? "none" : "Y");
        } else if (e.code === "KeyZ") {
          this._setMeasureAxisLock(this.measureAxisLock === "Z" ? "none" : "Z");
        }
      }
    }

    setBaseEmbeddedChars(charCount) {
      this._baseEmbeddedChars = Number.isFinite(charCount) && charCount > 0 ? charCount : 0;
    }

    _getRetainedAppendedChars() {
      let total = 0;
      for (const p of this._appendedPackages) {
        if (p.embedded && p.b64) total += p.b64.length;
      }
      return total;
    }

    registerEmbeddedAppendedPackage(title, b64) {
      if (!b64 || typeof b64 !== "string") return;
      const byteLength = Math.floor((b64.length * 3) / 4);
      const projected = this._baseEmbeddedChars + this._getRetainedAppendedChars() + b64.length;
      if (projected <= MAX_INLINE_CHUNKED_SAVE_CHARS) {
        this._appendedPackages.push({ title, b64, charLen: b64.length, byteLength, embedded: true });
      } else {
        this._appendedPackages.push({ title, b64: null, charLen: b64.length, byteLength, embedded: false });
      }
    }

    async _appendFiles(fileList) {
      const overlay = document.getElementById("loading-overlay");
      const txt = document.getElementById("progress-text");
      if (overlay) overlay.style.display = "flex";

      let appendedAny = false;
      try {
        let anyOmittedByBudget = false;
        for (const file of fileList) {
          if (txt) txt.textContent = `Appending ${file.name}...`;
          const ab = await file.arrayBuffer();
          const cleanName = file.name.replace(/\.(p3dweb|p3dw|gz)$/i, "");
          const delta = await this.store.loadArrayBufferPackage(ab, cleanName);
          this.sceneMgr.appendChunkDelta(delta, true);
          appendedAny = true;

          const estB64Len = Math.ceil(ab.byteLength / 3) * 4;
          const isDesktop = !!(this.desktopBridge && this.desktopBridge.isActive());
          const projected = this._baseEmbeddedChars + this._getRetainedAppendedChars() + estB64Len;
          if (isDesktop || projected <= MAX_INLINE_CHUNKED_SAVE_CHARS) {
            const b64 = uint8ArrayToBase64(new Uint8Array(ab));
            this._appendedPackages.push({
              title: cleanName,
              b64,
              charLen: b64.length,
              byteLength: ab.byteLength,
              embedded: true,
              pendingDesktopSave: isDesktop
            });
            if (isDesktop) {
              this._setReviewDirty(true);
            }
          } else {
            anyOmittedByBudget = true;
            this._appendedPackages.push({
              title: cleanName,
              b64: null,
              charLen: estB64Len,
              byteLength: ab.byteLength,
              embedded: false,
              pendingDesktopSave: false
            });
          }
        }
        if (anyOmittedByBudget) {
          this._updateReviewSaveStatus(
            "Warning: Appended model exceeds ~22 MB embed limit and will not be embedded on Save HTML.",
            "unsaved"
          );
        }
      } catch (err) {
        alert("Failed to append .p3dweb file: " + err.message);
      } finally {
        if (appendedAny) this.onModelDataUpdated(false);
        if (overlay) overlay.style.display = "none";
      }
    }

    _openRightTab(tabId) {
      const rightPanel = document.getElementById("right-panel");
      const wasCollapsed = rightPanel?.classList.contains("collapsed");
      rightPanel?.classList.remove("collapsed");
      document.getElementById("resizer-right")?.classList.remove("hidden");
      const btn = document.querySelector(`.tab-btn[data-target="${tabId}"]`);
      btn?.click();
      this.sceneMgr.resize();
      if (wasCollapsed) {
        setTimeout(() => {
          this.sceneMgr.resize();
          this._update3DOverlayPositions();
        }, 170);
      }
    }

    /* ==================== 3D VIEWPORT POINTER EVENTS ==================== */

    _onCanvasMouseMove(e) {
      const snapEl = document.getElementById("snap-indicator");
      if (this.cameraCtrl._isDragging || (this.sectionGizmo && this.sectionGizmo.isDragging())) {
        if (snapEl) snapEl.style.display = "none";
        return;
      }

      if (this.activeTool === "measure-obj") {
        if (snapEl && snapEl.style.display !== "none") snapEl.style.display = "none";
        const now = performance.now();
        if (now - this._lastHoverPickTime < 80) return;
        this._lastHoverPickTime = now;
        const cid = this.picker.pickComponentIdAt(e.clientX, e.clientY);
        this.sceneMgr.setHoveredCompId(cid > 0 ? cid : 0);
        return;
      }

      if (this.activeTool !== "measure-pt" &&
          this.activeTool !== "place-pin" &&
          this.activeTool !== "section-align-surface" &&
          this.activeTool !== "section-align-line" &&
          this.activeTool !== "section-place-gizmo") {
        if (snapEl && snapEl.style.display !== "none") snapEl.style.display = "none";
        return;
      }

      const now = performance.now();
      const throttleMs =
        ((this.activeTool === "measure-pt" && this._measurePendingPt) ||
         (this.activeTool === "section-align-line" && this._alignLinePt1)) ? 40 : 90;
      if (now - this._lastHoverPickTime < throttleMs) return;
      this._lastHoverPickTime = now;

      const useSnap = (this.activeTool === "section-align-line" || this.activeTool === "section-place-gizmo")
        ? true
        : (this.activeTool !== "section-align-surface" && this.enableSnap);
      const hit = this.picker.pick3DPoint(e.clientX, e.clientY, useSnap);
      if (hit && snapEl) {
        const rect = this.sceneMgr.canvas.getBoundingClientRect();
        const proj = hit.pointGl.clone().project(this.sceneMgr.camera);
        const sx = (proj.x * 0.5 + 0.5) * rect.width;
        const sy = (-proj.y * 0.5 + 0.5) * rect.height;
        snapEl.style.left = `${sx}px`;
        snapEl.style.top = `${sy}px`;
        snapEl.style.display = "block";
        snapEl.className = hit.snapType === "centerline" ? "centerline" : "";
        this.sceneMgr.setHoveredCompId(hit.compId);
      } else if (snapEl) {
        snapEl.style.display = "none";
        this.sceneMgr.setHoveredCompId(0);
      }

      // Live 3D preview line for Section Align to Line (2-point pick)
      if (this.activeTool === "section-align-line" && this._alignLinePt1) {
        const p2 = hit
          ? hit.pointGl
          : (this.picker.projectPointOnCameraPlane
            ? this.picker.projectPointOnCameraPlane(e.clientX, e.clientY, this._alignLinePt1)
            : null);
        if (p2) {
          this._updateAlignLinePreview(this._alignLinePt1, p2);
        }
      }

      // Navisworks live rubber-band preview following cursor after Point 1 is picked
      if (this.activeTool === "measure-pt" && this._measurePendingPt) {
        this._measureLastCursor = {
          rawHit: hit ? { ...hit, pointGl: hit.pointGl.clone() } : null,
          clientX: e.clientX,
          clientY: e.clientY
        };
        const pB = this._computeAxisLockedPoint(this._measurePendingPt.pointGl, hit, e.clientX, e.clientY, true);
        if (pB) {
          this._updateMeasurePreview(this._measurePendingPt.pointGl, pB, hit ? hit.pointGl : null);
        }
      }
    }

    _onCanvasClick(e) {
      if (this.sectionGizmo && this.sectionGizmo.consumeJustDragged()) return;
      if (!this.cameraCtrl.wasClickWithoutDrag()) return;

      // 1. Section: Align to Surface
      if (this.activeTool === "section-align-surface") {
        const surf = this.picker.pick3DSurface(e.clientX, e.clientY);
        if (!surf) return;
        this._applyAlignPlaneToSurface(surf);
        return;
      }

      // 1b. Section: Align to Line (2-point pick with snap + live 3D preview line)
      if (this.activeTool === "section-align-line") {
        const hit = this.picker.pick3DPoint(e.clientX, e.clientY, true);
        if (!hit) return;
        if (!this._alignLinePt1) {
          this._alignLinePt1 = hit.pointGl.clone();
          this._updateAlignLinePreview(this._alignLinePt1, this._alignLinePt1);
          const secStatus = document.getElementById("section-status-text");
          if (secStatus) {
            secStatus.style.display = "block";
            secStatus.textContent = `Align to Line: Point 1 picked (${hit.snapType}). Click Point 2 along line direction (Esc to cancel).`;
          }
        } else {
          if (hit.pointGl.distanceToSquared(this._alignLinePt1) < 1e-6) return;
          const ok = this.sceneMgr.alignActivePlaneToLine(this._alignLinePt1, hit.pointGl);
          if (ok) {
            this.sectionGizmo?.setGizmoMode("move");
            this._setActiveTool("select");
            this._syncSectionUIFromScene(false);
          }
        }
        return;
      }

      // 1c. Section: Place Gizmo Anywhere (pin custom pivot)
      if (this.activeTool === "section-place-gizmo") {
        const hit = this.picker.pick3DPoint(e.clientX, e.clientY, true);
        if (!hit) return;
        this._placeSectionGizmoAt(hit.pointGl, e.clientX, e.clientY);
        this._setActiveTool("select");
        return;
      }

      // 2. Measure: Point-to-Point (with Live Rubber-Band & Axis Lock)
      if (this.activeTool === "measure-pt") {
        const hit = this.picker.pick3DPoint(e.clientX, e.clientY, this.enableSnap);
        if (!this._measurePendingPt) {
          if (!hit) return;
          this._measurePendingPt = hit;
          this._measureLastCursor = { rawHit: hit, clientX: e.clientX, clientY: e.clientY };
          this._updateMeasurePreview(hit.pointGl, hit.pointGl.clone(), hit.pointGl);
          const lockTxt = this.measureAxisLock === "none" ? "Free" : `Lock ${this.measureAxisLock}`;
          this._updateMeasureStatus(`Point 1 picked (${hit.snapType}, ${lockTxt}). Move & click Point 2 (X/Y/Z lock, Esc cancel)...`);
        } else {
          const lockedPB = this._computeAxisLockedPoint(this._measurePendingPt.pointGl, hit, e.clientX, e.clientY, false);
          if (!lockedPB) return;
          this._addPointToPointMeasurement(this._measurePendingPt.pointGl, lockedPB);
          this._measurePendingPt = null;
          this._measureLastCursor = null;
          this._clearMeasurePreview();
          const lockTxt = this.measureAxisLock === "none" ? "Free" : `Lock ${this.measureAxisLock}`;
          this._updateMeasureStatus(`Point-to-Point [${lockTxt}]: Click Point 1 on 3D model...`);
        }
        return;
      }

      // 3. Measure: Shortest Distance between 2 objects
      if (this.activeTool === "measure-obj") {
        const cid = this.picker.pickComponentIdAt(e.clientX, e.clientY);
        if (cid <= 0) return;
        if (this._measurePendingCompId <= 0) {
          this._measurePendingCompId = cid;
          this.sceneMgr.setSelection([cid]);
          const comp = this.store.components[cid];
          const label = comp ? `${comp.partType}${comp.tag ? " (" + comp.tag + ")" : ""}` : `#${cid}`;
          this._updateMeasureStatus(`Component 1 selected (${label}). Click Component 2...`);
        } else if (cid !== this._measurePendingCompId) {
          const cA = this._measurePendingCompId;
          this._measurePendingCompId = 0;
          this.sceneMgr.setSelection([cA, cid]);
          this._addObjectShortestDistanceMeasurement(cA, cid);
          this._updateMeasureStatus("Shortest Distance: Click Component 1 on 3D model...");
        }
        return;
      }

      // 4. Review Pin placement
      if (this.activeTool === "place-pin") {
        const hit = this.picker.pick3DPoint(e.clientX, e.clientY, true);
        if (!hit) return;
        this._createReviewPinAt(hit);
        this._setActiveTool("select");
        return;
      }

      // 4b. Ctrl+Click shortcut: drop 3D RGB Section Gizmo onto clicked 3D surface point
      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey &&
          this.activeTool === "select" &&
          this.sceneMgr.sectionEnabled &&
          this.sceneMgr.sectionShowGizmo &&
          this.sectionGizmo) {
        const hit = this.picker.pick3DPoint(e.clientX, e.clientY, true);
        if (hit && hit.pointGl) {
          this._placeSectionGizmoAt(hit.pointGl, e.clientX, e.clientY);
          return;
        }
      }

      // 5. Standard selection mode
      const cid = this.picker.pickComponentIdAt(e.clientX, e.clientY);
      if (cid > 0) {
        if (e.ctrlKey || e.metaKey) {
          const next = new Set(this.sceneMgr.selectedCompIds);
          if (next.has(cid)) next.delete(cid);
          else next.add(cid);
          this.sceneMgr.setSelection(Array.from(next));
        } else {
          this.sceneMgr.setSelection([cid]);
        }
      } else if (!e.ctrlKey) {
        this.sceneMgr.setSelection([]);
      }
      this._refreshInspector();
      this._refreshQuickBom();
    }

    _onCanvasDblClick(e) {
      if (this.activeTool !== "select") return;
      const cid = this.picker.pickComponentIdAt(e.clientX, e.clientY);
      if (cid > 0) {
        this.sceneMgr.setSelection([cid]);
        this._refreshInspector();
        this._refreshQuickBom();
        this.zoomToSelected();
      }
    }

    zoomToSelected() {
      this._onUserCameraMovedAwayFromRedline();
      if (this.sceneMgr.selectedCompIds.size === 0) {
        this.cameraCtrl.fitToBounds();
        return;
      }
      const box = this.sceneMgr.getBoundingBoxForComponents(this.sceneMgr.selectedCompIds);
      this.cameraCtrl.fitToBounds(box.min, box.max);
    }

    /* ==================== LEFT PANEL: FILTERS, TREE & MODELS ==================== */

    _buildFilterFacets() {
      const container = document.getElementById("facets-container");
      if (!container) return;
      container.innerHTML = "";

      const facetDefs = [
        { key: "sourceModel", title: "Source Drawing / XREF" },
        { key: "category",    title: "Category" },
        { key: "lineNumber",  title: "Line Number" },
        { key: "size",        title: "Nominal Diameter (Size)" },
        { key: "spec",        title: "Piping Spec" },
        { key: "service",     title: "Service" },
        { key: "partType",    title: "Component Type" },
        { key: "layer",       title: "CAD Layer" }
      ];

      const comps = this.store.components;

      for (const def of facetDefs) {
        const counts = new Map();
        for (let i = 1; i < comps.length; i++) {
          const val = comps[i][def.key] || "Unassigned";
          counts.set(val, (counts.get(val) || 0) + 1);
        }

        const sorted = Array.from(counts.entries()).sort((a, b) => b[1] - a[1]);
        const groupEl = document.createElement("div");
        groupEl.className = "facet-group";

        const headEl = document.createElement("div");
        headEl.className = "facet-header";
        headEl.innerHTML = `<span>${def.title} (${sorted.length})</span><span>▾</span>`;
        headEl.addEventListener("click", () => groupEl.classList.toggle("facet-Group-collapsed"));

        const bodyEl = document.createElement("div");
        bodyEl.className = "facet-body";

        for (const [val, cnt] of sorted) {
          const itemEl = document.createElement("div");
          itemEl.className = "facet-item";
          const label = document.createElement("label");
          const cb = document.createElement("input");
          cb.type = "checkbox";
          cb.className = "facet-checkbox";
          cb.checked = this.activeFacets[def.key].has(val);
          cb.addEventListener("change", () => {
            if (cb.checked) this.activeFacets[def.key].add(val);
            else this.activeFacets[def.key].delete(val);
          });

          const spanTxt = document.createElement("span");
          spanTxt.textContent = val;
          label.appendChild(cb);
          label.appendChild(spanTxt);

          const badge = document.createElement("span");
          badge.className = "facet-count";
          badge.textContent = cnt.toLocaleString();

          itemEl.appendChild(label);
          itemEl.appendChild(badge);
          bodyEl.appendChild(itemEl);
        }

        groupEl.appendChild(headEl);
        groupEl.appendChild(bodyEl);
        container.appendChild(groupEl);
      }
    }

    _getFilteredComponentSet() {
      const matched = new Set();
      const comps = this.store.components;
      const activeKeys = Object.keys(this.activeFacets).filter((k) => this.activeFacets[k].size > 0);
      const q = this.searchText;

      for (let i = 1; i < comps.length; i++) {
        const c = comps[i];
        let ok = true;
        for (const k of activeKeys) {
          const val = c[k] || "Unassigned";
          if (!this.activeFacets[k].has(val)) {
            ok = false;
            break;
          }
        }
        if (!ok) continue;

        if (q) {
          const hay = `${c.tag} ${c.lineNumber} ${c.partType} ${c.spec} ${c.service} ${c.size} ${c.layer} ${c.sourceModel}`.toLowerCase();
          if (!hay.includes(q)) {
            const props = c.getProperties();
            let propMatch = false;
            for (const pv of Object.values(props)) {
              if (String(pv).toLowerCase().includes(q)) {
                propMatch = true;
                break;
              }
            }
            if (!propMatch) continue;
          }
        }
        matched.add(i);
      }
      return matched;
    }

    _buildModelTree() {
      const container = document.getElementById("tree-container");
      if (!container) return;
      container.innerHTML = "";

      const comps = this.store.components;
      const q = this.searchText;
      const byCategory = new Map();

      for (let i = 1; i < comps.length; i++) {
        const c = comps[i];
        if (q) {
          const hay = `${c.tag} ${c.lineNumber} ${c.partType} ${c.spec} ${c.size}`.toLowerCase();
          if (!hay.includes(q)) continue;
        }
        const cat = c.category || "Generic3D";
        let byLine = byCategory.get(cat);
        if (!byLine) {
          byLine = new Map();
          byCategory.set(cat, byLine);
        }
        const line = c.lineNumber || "Unassigned";
        let list = byLine.get(line);
        if (!list) {
          list = [];
          byLine.set(line, list);
        }
        list.push(c);
      }

      for (const [catName, byLine] of byCategory.entries()) {
        let catCount = 0;
        const catIds = new Set();
        for (const list of byLine.values()) {
          catCount += list.length;
          for (const c of list) catIds.add(c.compId);
        }

        const catGroup = document.createElement("div");
        catGroup.className = "tree-group";

        const catRow = document.createElement("div");
        catRow.className = "tree-row";
        catRow.innerHTML = `
          <span class="tree-label">▸ <strong>${this._escapeHtml(catName)}</strong> <small>(${catCount.toLocaleString()})</small></span>
          <span class="tree-actions">
            <button class="btn btn-sm" title="Isolate Category">Iso</button>
          </span>
        `;

        const catChildren = document.createElement("div");
        catChildren.className = "tree-children";
        catChildren.style.display = "none";

        catRow.querySelector(".tree-label").addEventListener("click", () => {
          const open = catChildren.style.display === "none";
          catChildren.style.display = open ? "block" : "none";
          if (open && catChildren.childElementCount === 0) {
            this._populateTreeLines(catChildren, byLine);
          }
        });

        catRow.querySelector("button").addEventListener("click", (e) => {
          e.stopPropagation();
          this.sceneMgr.isolateComponents(catIds, this.useGhostOnIsolate);
          this._refreshQuickBom();
          e.currentTarget.blur();
        });

        catGroup.appendChild(catRow);
        catGroup.appendChild(catChildren);
        container.appendChild(catGroup);
      }
    }

    _populateTreeLines(parentEl, byLine) {
      const sortedLines = Array.from(byLine.entries()).sort((a, b) => a[0].localeCompare(b[0]));
      for (const [lineName, list] of sortedLines) {
        const lineIds = new Set(list.map((c) => c.compId));
        const lineGroup = document.createElement("div");
        lineGroup.className = "tree-group";

        const lineRow = document.createElement("div");
        lineRow.className = "tree-row";
        lineRow.innerHTML = `
          <span class="tree-label">▸ ${this._escapeHtml(lineName)} <small>(${list.length})</small></span>
          <span class="tree-actions">
            <button class="btn btn-sm" data-act="iso" title="Isolate Line">Iso</button>
            <button class="btn btn-sm" data-act="zoom" title="Zoom to Line">Zoom</button>
          </span>
        `;

        const partChildren = document.createElement("div");
        partChildren.className = "tree-children";
        partChildren.style.display = "none";

        lineRow.querySelector(".tree-label").addEventListener("click", () => {
          const open = partChildren.style.display === "none";
          partChildren.style.display = open ? "block" : "none";
          if (open && partChildren.childElementCount === 0) {
            const cap = Math.min(list.length, 150);
            for (let i = 0; i < cap; i++) {
              const comp = list[i];
              const pRow = document.createElement("div");
              pRow.className = "tree-row";
              const title = comp.tag ? `${comp.partType} [${comp.tag}]` : `${comp.partType} (${comp.size || "#" + comp.compId})`;
              pRow.innerHTML = `<span class="tree-label">${this._escapeHtml(title)}</span>`;
              pRow.addEventListener("click", () => {
                this.sceneMgr.setSelection([comp.compId]);
                this._refreshInspector();
                this._refreshQuickBom();
              });
              pRow.addEventListener("dblclick", () => {
                this.sceneMgr.setSelection([comp.compId]);
                this._refreshInspector();
                this._refreshQuickBom();
                this.zoomToSelected();
              });
              partChildren.appendChild(pRow);
            }
          }
        });

        lineRow.querySelector('[data-act="iso"]').addEventListener("click", (e) => {
          e.stopPropagation();
          this.sceneMgr.isolateComponents(lineIds, this.useGhostOnIsolate);
          this._refreshQuickBom();
          e.currentTarget.blur();
        });

        lineRow.querySelector('[data-act="zoom"]').addEventListener("click", (e) => {
          e.stopPropagation();
          this.sceneMgr.setSelection(Array.from(lineIds));
          this.zoomToSelected();
          this._refreshInspector();
          this._refreshQuickBom();
          e.currentTarget.blur();
        });

        lineGroup.appendChild(lineRow);
        lineGroup.appendChild(partChildren);
        parentEl.appendChild(lineGroup);
      }
    }

    _buildModelsList() {
      const container = document.getElementById("models-container");
      if (!container) return;
      container.innerHTML = "";

      for (const m of this.store.models) {
        const count = m.compIdEnd - m.compIdStart + 1;
        const orig = m.header.worldOriginCad || [0, 0, 0];
        const card = document.createElement("div");
        card.className = "info-card";
        card.innerHTML = `
          <div class="info-card-title">
            <label style="display:flex;align-items:center;gap:6px;cursor:pointer;">
              <input type="checkbox" ${m.visible !== false ? "checked" : ""} />
              <strong>${this._escapeHtml(m.title)}</strong>
            </label>
            <span class="facet-count">${count.toLocaleString()} parts</span>
          </div>
          <div style="font-size:11px;color:var(--text-secondary);">
            Origin (${this._escapeHtml(m.header.sourceUnit || "mm")}): E ${Number(orig[0] || 0).toFixed(0)}, N ${Number(orig[1] || 0).toFixed(0)}, EL ${Number(orig[2] || 0).toFixed(0)}
          </div>
        `;
        card.querySelector("input").addEventListener("change", (e) => {
          m.visible = e.target.checked;
          this.sceneMgr.syncVisibilityToGpu();
          this._refreshQuickBom();
        });
        container.appendChild(card);
      }
    }

    /* ==================== RIGHT PANEL: PROPERTIES INSPECTOR ==================== */

    _refreshInspector() {
      const emptyEl = document.getElementById("inspector-empty");
      const contentEl = document.getElementById("inspector-content");
      const selIds = Array.from(this.sceneMgr.selectedCompIds);

      if (selIds.length === 0) {
        if (emptyEl) emptyEl.style.display = "block";
        if (contentEl) contentEl.style.display = "none";
        return;
      }

      if (emptyEl) emptyEl.style.display = "none";
      if (contentEl) contentEl.style.display = "block";

      const comp = this.store.components[selIds[0]];
      if (!comp) return;

      const unit = this.getEffectiveUnit();
      const setTxt = (id, val) => {
        const el = document.getElementById(id);
        if (el) el.textContent = val;
      };

      setTxt("insp-title", comp.tag ? `${comp.partType} (${comp.tag})` : `${comp.partType} #${comp.compId}`);
      setTxt("insp-subtitle", selIds.length > 1
        ? `${selIds.length} components selected (showing first)`
        : `${comp.category} • Line: ${comp.lineNumber} • ${comp.sourceModel}`);

      const b = comp.bboxGl;
      const centerGl = [0.5 * (b[0] + b[3]), 0.5 * (b[1] + b[4]), 0.5 * (b[2] + b[5])];
      const cadPt = this.store.webGlToCadPoint(centerGl, this.getNumericUnit());
      const unitLbl = this.getNumericUnit();

      const compMetersPerUnit = this.store.getModelMetersPerUnit(comp.modelId);
      const fmtElev = (srcVal) => {
        if (Number.isNaN(srcVal)) return "N/A";
        const meters = srcVal * compMetersPerUnit;
        return this.store.formatLength(meters, unit);
      };

      setTxt("metric-cop", fmtElev(comp.cop));
      setTxt("metric-bop", fmtElev(comp.bop));
      setTxt("metric-top", fmtElev(comp.top));
      setTxt("metric-len", fmtElev(comp.pipeLength));
      setTxt("metric-coords", `E: ${cadPt[0].toFixed(1)} | N: ${cadPt[1].toFixed(1)} | EL: ${cadPt[2].toFixed(1)} ${unitLbl}`);

      document.getElementById("btn-insp-iso-part").onclick = (e) => {
        this.sceneMgr.isolateComponents(new Set(selIds), this.useGhostOnIsolate);
        this._refreshQuickBom();
        e.currentTarget.blur();
      };
      document.getElementById("btn-insp-iso-line").onclick = (e) => {
        const lineIds = new Set();
        for (let i = 1; i < this.store.components.length; i++) {
          if (this.store.components[i].lineNumber === comp.lineNumber) lineIds.add(i);
        }
        this.sceneMgr.isolateComponents(lineIds, this.useGhostOnIsolate);
        this._refreshQuickBom();
        e.currentTarget.blur();
      };
      document.getElementById("btn-insp-zoom").onclick = (e) => {
        this.zoomToSelected();
        e.currentTarget.blur();
      };
      document.getElementById("btn-insp-copy").onclick = (e) => {
        const props = comp.getProperties();
        const lines = [
          `Component ID: ${comp.compId}`,
          `Category: ${comp.category}`,
          `Part Type: ${comp.partType}`,
          `Tag: ${comp.tag}`,
          `Line Number: ${comp.lineNumber}`,
          `Nominal Size: ${comp.size}`,
          `Spec: ${comp.spec}`,
          `Service: ${comp.service}`,
          `Layer: ${comp.layer}`,
          `Source Model: ${comp.sourceModel}`,
          `COP: ${fmtElev(comp.cop)}`,
          `BOP: ${fmtElev(comp.bop)}`,
          `TOP: ${fmtElev(comp.top)}`
        ];
        for (const [k, v] of Object.entries(props)) {
          lines.push(`${k}: ${v}`);
        }
        navigator.clipboard?.writeText(lines.join("\n"));
        e.currentTarget.blur();
      };

      const tbody = document.getElementById("insp-props-tbody");
      if (!tbody) return;
      tbody.innerHTML = "";

      const propQuery = (document.getElementById("prop-search-input")?.value || "").trim().toLowerCase();
      const allEntries = [
        ["Source Drawing / XREF", comp.sourceModel],
        ["Category", comp.category],
        ["Component Type", comp.partType],
        ["Tag", comp.tag || "-"],
        ["Line Number", comp.lineNumber],
        ["Nominal Diameter", comp.size || "-"],
        ["Piping Spec", comp.spec || "-"],
        ["Service", comp.service || "-"],
        ["CAD Layer", comp.layer]
      ];

      const rawProps = comp.getProperties();
      for (const k of Object.keys(rawProps).sort()) {
        allEntries.push([k, rawProps[k]]);
      }

      for (const [k, v] of allEntries) {
        if (propQuery && !k.toLowerCase().includes(propQuery) && !String(v).toLowerCase().includes(propQuery)) {
          continue;
        }
        const tr = document.createElement("tr");
        tr.innerHTML = `<th>${this._escapeHtml(k)}</th><td>${this._escapeHtml(v)}</td>`;
        tbody.appendChild(tr);
      }
    }

    /* ==================== RIGHT PANEL: NAVISWORKS SECTIONING ==================== */

    _bindSectionControls() {
      const sm = this.sceneMgr;

      document.getElementById("cb-section-enabled")?.addEventListener("change", (e) => {
        sm.sectionEnabled = e.target.checked;
        sm.updateClippingPlanes();
        this._syncSectionUIFromScene(false);
      });

      document.getElementById("cb-section-gizmo")?.addEventListener("change", (e) => {
        sm.sectionShowGizmo = e.target.checked;
        this.sectionGizmo?.syncFromScene();
      });

      document.getElementById("cb-section-cut-tint")?.addEventListener("change", (e) => {
        sm.setSectionCutTint(e.target.checked);
      });

      document.getElementById("cb-sec-follow-view")?.addEventListener("change", (e) => {
        if (this.sectionGizmo) {
          this.sectionGizmo.setFollowView(e.target.checked);
        } else {
          sm.sectionFollowView = e.target.checked;
        }
      });

      document.getElementById("btn-sec-mode-box")?.addEventListener("click", (e) => {
        sm.sectionMode = "box";
        sm.sectionEnabled = true;
        if (this.sectionGizmo && !["move", "rotate", "scale", "faces"].includes(this.sectionGizmo.gizmoMode)) {
          this.sectionGizmo.setGizmoMode("move");
        }
        sm.updateClippingPlanes();
        this._syncSectionUIFromScene(false);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-mode-planes")?.addEventListener("click", (e) => {
        sm.sectionMode = "planes";
        sm.sectionEnabled = true;
        if (!sm.sectionPlanes.some((p) => p.enabled)) {
          sm.sectionPlanes[sm.activeSectionPlaneIndex].enabled = true;
        }
        this.sectionGizmo?.setGizmoMode("move");
        sm.updateClippingPlanes();
        this._syncSectionUIFromScene(false);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-gizmo-faces")?.addEventListener("click", (e) => {
        if (sm.sectionMode !== "box") return;
        this.sectionGizmo?.setGizmoMode("faces");
        this._syncSectionGizmoButtons();
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-gizmo-move")?.addEventListener("click", (e) => {
        this.sectionGizmo?.setGizmoMode("move");
        this._syncSectionGizmoButtons();
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-gizmo-rotate")?.addEventListener("click", (e) => {
        this.sectionGizmo?.setGizmoMode("rotate");
        this._syncSectionGizmoButtons();
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-gizmo-scale")?.addEventListener("click", (e) => {
        if (sm.sectionMode !== "box") return;
        this.sectionGizmo?.setGizmoMode("scale");
        this._syncSectionGizmoButtons();
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-align-surface")?.addEventListener("click", (e) => {
        const nextTool = this.activeTool === "section-align-surface" ? "select" : "section-align-surface";
        this._setActiveTool(nextTool);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-align-line")?.addEventListener("click", (e) => {
        const nextTool = this.activeTool === "section-align-line" ? "select" : "section-align-line";
        this._setActiveTool(nextTool);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-place-gizmo")?.addEventListener("click", (e) => {
        const nextTool = this.activeTool === "section-place-gizmo" ? "select" : "section-place-gizmo";
        this._setActiveTool(nextTool);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-fit-view")?.addEventListener("click", (e) => {
        const focusPt = this.sectionGizmo
          ? this.sectionGizmo._getLookFocusPoint()
          : this.cameraCtrl.target.clone();
        const cam = this.sceneMgr.camera;
        const viewRadiusMeters = cam.isOrthographicCamera
          ? Math.max(0.05, Number(this.sceneMgr.orthoHalfHeight) || 5.0)
          : Math.max(0.5, cam.position.distanceTo(focusPt)) * Math.tan((((cam.fov || 45) * Math.PI) / 360));
        this.sectionGizmo?.clearCustomPivot();
        sm.fitSectionToView(focusPt, viewRadiusMeters);
        this._syncSectionUIFromScene(false);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-fit-sel")?.addEventListener("click", (e) => {
        this.sectionGizmo?.clearCustomPivot();
        sm.fitSectionToComponents(sm.selectedCompIds);
        this._syncSectionUIFromScene(false);
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-save-vp")?.addEventListener("click", (e) => {
        this._saveSectionViewpoint();
        e.currentTarget.blur();
      });

      document.getElementById("btn-sec-reset")?.addEventListener("click", (e) => {
        this.sectionGizmo?.clearCustomPivot();
        if (sm.sectionMode === "planes") {
          sm.resetSectionPlanes(true);
        } else {
          sm.resetSectionBox(true);
        }
        this._syncSectionUIFromScene(false);
        e.currentTarget.blur();
      });

      const bindNumericInput = (id, applyFn) => {
        const el = document.getElementById(id);
        if (!el) return;
        let pendingEnter = false;
        let reverting = false;
        el.addEventListener("change", () => {
          pendingEnter = false;
          if (reverting) {
            reverting = false;
            return;
          }
          applyFn();
        });
        el.addEventListener("keydown", (e) => {
          if (e.key === "Enter") {
            e.preventDefault();
            pendingEnter = true;
            // Blur FIRST so document.activeElement !== el and 'change' (if fired) applies exactly once with all fields synced
            el.blur();
            if (pendingEnter) {
              pendingEnter = false;
              applyFn();
            }
          } else if (e.key === "Escape") {
            e.preventDefault();
            e.stopPropagation();
            pendingEnter = false;
            reverting = true;
            el.blur();
            this._syncSectionUIFromScene(true);
            reverting = false;
          }
        });
      };

      // Box Mode exact numeric coordinate inputs
      [
        "num-box-xmin", "num-box-xmax",
        "num-box-ymin", "num-box-ymax",
        "num-box-zmin", "num-box-zmax"
      ].forEach((id) => bindNumericInput(id, () => this._applyBoxNumericBounds()));

      // Box Mode size (W x D x H) inputs (sync cleanly even when box is rotated)
      ["num-box-sx", "num-box-sy", "num-box-sz"].forEach((id) =>
        bindNumericInput(id, () => this._applyBoxNumericSize())
      );

      // Box Mode rotation inputs
      ["num-box-rx", "num-box-ry", "num-box-rz"].forEach((id) =>
        bindNumericInput(id, () => this._applyBoxNumericRotation())
      );

      document.getElementById("btn-box-reset-rot")?.addEventListener("click", (e) => {
        sm.sectionBoxQuaternion.identity();
        sm.updateClippingPlanes();
        this._syncSectionUIFromScene(true);
        e.currentTarget.blur();
      });

      // 3D Gizmo Opacity slider (persisted in localStorage)
      const gizmoOpSlider = document.getElementById("slider-gizmo-opacity");
      const gizmoOpVal = document.getElementById("val-gizmo-opacity");
      const applyGizmoOpacityPct = (pct, persist = true) => {
        const clamped = Math.max(15, Math.min(100, Math.round(Number(pct) || 85)));
        if (gizmoOpSlider) gizmoOpSlider.value = String(clamped);
        if (gizmoOpVal) gizmoOpVal.textContent = `${clamped}%`;
        this.sectionGizmo?.setGizmoOpacity(clamped / 100.0);
        if (persist) safeStorageSet("p3d_gizmo_opacity", String(clamped));
      };
      const savedGizmoOp = parseInt(safeStorageGet("p3d_gizmo_opacity") || "", 10);
      applyGizmoOpacityPct(Number.isFinite(savedGizmoOp) ? savedGizmoOp : 85, false);
      gizmoOpSlider?.addEventListener("input", (e) => applyGizmoOpacityPct(e.target.value, false));
      gizmoOpSlider?.addEventListener("change", (e) => applyGizmoOpacityPct(e.target.value, true));

      // Planes Mode: Link Planes toggle
      document.getElementById("cb-sec-link-planes")?.addEventListener("change", (e) => {
        sm.sectionPlanesLinked = e.target.checked;
        this.sectionGizmo?.syncFromScene();
      });
    }

    _applyAlignPlaneToSurface(surf) {
      const sm = this.sceneMgr;
      sm.sectionMode = "planes";
      sm.sectionEnabled = true;
      const pl = sm.sectionPlanes[sm.activeSectionPlaneIndex];
      if (pl) {
        pl.enabled = true;
        pl.origin.copy(surf.pointGl);
        // Keep interior side behind the clicked surface so moving normal inward slices into the model
        pl.normal.copy(surf.normalGl).negate().normalize();
        pl.alignment = "Surface";
      }
      this.sectionGizmo?.setGizmoMode("move");
      sm.updateClippingPlanes();
      this._setActiveTool("select");
      this._syncSectionUIFromScene(false);
    }

    _applyBoxNumericBounds() {
      const sm = this.sceneMgr;
      const unit = this.getNumericUnit();
      const readNum = (id) => parseFloat(document.getElementById(id)?.value || "");

      const x0 = readNum("num-box-xmin"), x1 = readNum("num-box-xmax");
      const y0 = readNum("num-box-ymin"), y1 = readNum("num-box-ymax");
      const z0 = readNum("num-box-zmin"), z1 = readNum("num-box-zmax");
      if (![x0, x1, y0, y1, z0, z1].every(Number.isFinite)) {
        this._syncSectionUIFromScene(true);
        return;
      }

      const glMinArr = this.store.cadToWebGlPoint([Math.min(x0, x1), Math.max(y0, y1), Math.min(z0, z1)], unit);
      const glMaxArr = this.store.cadToWebGlPoint([Math.max(x0, x1), Math.min(y0, y1), Math.max(z0, z1)], unit);
      sm.setSectionBoxFromMinMax(
        new THREE.Vector3(glMinArr[0], glMinArr[1], glMinArr[2]),
        new THREE.Vector3(glMaxArr[0], glMaxArr[1], glMaxArr[2]),
        false
      );
      sm.sectionEnabled = true;
      sm.updateClippingPlanes();
      this._syncSectionUIFromScene(true);
    }

    _clearAlignLinePreview() {
      if (!this._alignLinePreviewGroup) return;
      this.sceneMgr.measurePreviewGroup.remove(this._alignLinePreviewGroup);
      this._disposeGroup(this._alignLinePreviewGroup);
      this._alignLinePreviewGroup = null;
      this.sceneMgr.requestRender();
    }

    _updateAlignLinePreview(p1, p2) {
      this._clearAlignLinePreview();
      if (!p1 || !p2) return;
      const group = new THREE.Group();
      const lineGeo = new THREE.BufferGeometry().setFromPoints([p1.clone(), p2.clone()]);
      const lineMat = new THREE.LineBasicMaterial({ color: 0xfacc15, depthTest: false });
      const line = new THREE.Line(lineGeo, lineMat);
      line.renderOrder = 1001;
      group.add(line);

      const dir = new THREE.Vector3().subVectors(p2, p1);
      const len = dir.length();
      if (len > 1e-4) {
        dir.divideScalar(len);
        const discRadius = Math.max(0.25, Math.min(2.5, len * 0.25));
        const ringGeo = new THREE.RingGeometry(discRadius * 0.72, discRadius, 28);
        const ringMat = new THREE.MeshBasicMaterial({
          color: 0x38bdf8,
          transparent: true,
          opacity: 0.65,
          side: THREE.DoubleSide,
          depthTest: false
        });
        const ring = new THREE.Mesh(ringGeo, ringMat);
        ring.position.copy(p1);
        ring.quaternion.setFromUnitVectors(new THREE.Vector3(0, 0, 1), dir);
        ring.renderOrder = 1000;
        group.add(ring);
      }

      this.sceneMgr.measurePreviewGroup.add(group);
      this._alignLinePreviewGroup = group;
      this.sceneMgr.requestRender();
    }

    _saveSectionViewpoint() {
      const sm = this.sceneMgr;
      const modeTag = sm.sectionMode === "planes" ? "Section Planes" : "Section Box";
      const name = `${modeTag} #${this.viewpoints.length + 1}`;
      const vp = {
        id: Date.now() + Math.floor(Math.random() * 1000),
        name,
        camera: this.cameraCtrl.getCameraState(),
        colorMode: this.sceneMgr.colorMode,
        sectionState: sm.getSectionStateSnapshot(),
        sectionBoxEnabled: sm.sectionBoxEnabled,
        sectionBoxMin: [sm.sectionBoxMin.x, sm.sectionBoxMin.y, sm.sectionBoxMin.z],
        sectionBoxMax: [sm.sectionBoxMax.x, sm.sectionBoxMax.y, sm.sectionBoxMax.z],
        redlines: []
      };
      this.viewpoints.push(vp);
      this.activeRedlineOwner = { kind: "viewpoint", id: vp.id };
      this.redlineOverlayVisible = false;
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._persistReviewSession();

      const secStatus = document.getElementById("section-status-text");
      if (secStatus && this.activeTool === "select") {
        secStatus.style.display = "block";
        secStatus.textContent = `Saved Viewpoint: "${name}"`;
        if (this._secStatusToastTimer) clearTimeout(this._secStatusToastTimer);
        this._secStatusToastTimer = setTimeout(() => {
          this._secStatusToastTimer = 0;
          if (this.activeTool === "select") {
            secStatus.style.display = "none";
            secStatus.textContent = "";
          }
        }, 2400);
      }
      return vp;
    }

    _placeSectionGizmoAt(pointGl, clientX, clientY) {
      if (!pointGl || !this.sectionGizmo) return;
      const sm = this.sceneMgr;
      sm.sectionEnabled = true;
      sm.sectionShowGizmo = true;
      if (sm.sectionMode === "box" && this.sectionGizmo.gizmoMode === "faces") {
        this.sectionGizmo.setGizmoMode("move");
      }
      this.sectionGizmo.setCustomPivot(pointGl);
      sm.updateClippingPlanes();
      this._syncSectionUIFromScene(false);

      // Brief confirmation toast in #section-gizmo-hud
      const hud = document.getElementById("section-gizmo-hud");
      if (hud) {
        if (this._gizmoHudToastTimer) {
          clearTimeout(this._gizmoHudToastTimer);
          this._gizmoHudToastTimer = 0;
        }
        const unit = this.getNumericUnit();
        const dec = unit === "mm" ? 0 : (unit === "m" ? 2 : 1);
        const cadPt = this.store.webGlToCadPoint([pointGl.x, pointGl.y, pointGl.z], unit);
        hud.innerHTML =
          `<div class="section-gizmo-hud-title"><span>Gizmo Pivot Placed</span><span class="section-gizmo-hud-badge">${unit}</span></div>` +
          `<div class="section-gizmo-hud-row">` +
          `<span class="measure-delta-x">E: ${cadPt[0].toFixed(dec)}</span>` +
          `<span class="measure-delta-y">N: ${cadPt[1].toFixed(dec)}</span>` +
          `<span class="measure-delta-z">EL: ${cadPt[2].toFixed(dec)}</span>` +
          `</div>`;
        hud.style.display = "block";

        const vp = hud.parentElement;
        if (vp) {
          const vpRect = vp.getBoundingClientRect();
          const hudRect = hud.getBoundingClientRect();
          const cx = Number.isFinite(clientX) ? clientX : (vpRect.left + vpRect.width * 0.5);
          const cy = Number.isFinite(clientY) ? clientY : (vpRect.top + 60);
          const rawX = (cx - vpRect.left) + 14;
          const rawY = (cy - vpRect.top) - hudRect.height - 12;
          const clampedX = Math.max(10, Math.min(vpRect.width - hudRect.width - 10, rawX));
          const clampedY = rawY < 10
            ? Math.min(vpRect.height - hudRect.height - 10, (cy - vpRect.top) + 16)
            : Math.max(10, rawY);
          hud.style.left = `${Math.round(clampedX)}px`;
          hud.style.top = `${Math.round(clampedY)}px`;
        }

        this._gizmoHudToastTimer = setTimeout(() => {
          this._gizmoHudToastTimer = 0;
          if (!this.sectionGizmo || !this.sectionGizmo.isDragging()) {
            hud.style.display = "none";
            hud.innerHTML = "";
          }
        }, 1800);
      }
    }

    _updateSectionDragHud(info) {
      const hud = document.getElementById("section-gizmo-hud");
      if (!hud) return;
      if (this._gizmoHudToastTimer) {
        clearTimeout(this._gizmoHudToastTimer);
        this._gizmoHudToastTimer = 0;
      }
      if (!info) {
        hud.style.display = "none";
        hud.innerHTML = "";
        return;
      }

      const unit = this.getEffectiveUnit();
      const fmtSigned = (meters) => {
        const str = this.store.formatLength(meters, unit);
        return meters > 1e-6 ? `+${str}` : str;
      };

      const modeLabels = {
        "face": "Box Face Resize",
        "move": "Move Section Box",
        "move-plane": "Planar Move Box",
        "rotate": "Rotate Section Box",
        "scale": "Scale Section Box",
        "scale-uniform": "Uniform Scale Box",
        "plane-move": "Move Cutting Plane",
        "plane-move-uv": "Slide Cutting Plane",
        "plane-rotate": "Rotate Cutting Plane"
      };
      const title = modeLabels[info.mode] || "Section Transform";
      const badges = [];
      if (info.linkedCount > 1) {
        badges.push(`<span class="section-gizmo-hud-badge">Linked (${info.linkedCount})</span>`);
      }
      if (info.snapped) {
        badges.push(`<span class="section-gizmo-hud-badge">Snap</span>`);
      }

      const rows = [];
      if (info.mode === "rotate" || info.mode === "plane-rotate") {
        const deg = Number(info.angleDeg || 0);
        const sign = deg > 0.005 ? "+" : "";
        rows.push(`<div class="section-gizmo-hud-row"><span>Angle: <strong>${sign}${deg.toFixed(1)}°</strong></span></div>`);
      } else if (Array.isArray(info.deltaVecGl) && info.mode !== "scale-uniform") {
        // WebGL (x, y, z) -> CAD (dE = x, dN = -z, dEL = y)
        const dE = Number(info.deltaVecGl[0]) || 0;
        const dN = -(Number(info.deltaVecGl[2]) || 0);
        const dEL = Number(info.deltaVecGl[1]) || 0;
        rows.push(
          `<div class="section-gizmo-hud-row">` +
          `<span class="measure-delta-x">ΔE: ${fmtSigned(dE)}</span>` +
          `<span class="measure-delta-y">ΔN: ${fmtSigned(dN)}</span>` +
          `<span class="measure-delta-z">ΔEL: ${fmtSigned(dEL)}</span>` +
          `</div>`
        );
      }

      if (Array.isArray(info.boxSizeGl) && info.boxSizeGl.length === 3 &&
          (info.mode === "face" || info.mode === "scale" || info.mode === "scale-uniform")) {
        const w = this.store.formatLength(info.boxSizeGl[0], unit);
        const d = this.store.formatLength(info.boxSizeGl[2], unit);
        const h = this.store.formatLength(info.boxSizeGl[1], unit);
        rows.push(
          `<div class="section-gizmo-hud-row">` +
          `<span>Size: <strong>${w}</strong> × <strong>${d}</strong> × <strong>${h}</strong></span>` +
          `</div>`
        );
      }

      hud.innerHTML = `<div class="section-gizmo-hud-title"><span>${title}</span>${badges.join("")}</div>${rows.join("")}`;
      hud.style.display = "block";

      const vp = hud.parentElement;
      if (vp) {
        const vpRect = vp.getBoundingClientRect();
        const hudRect = hud.getBoundingClientRect();
        const rawX = (info.clientX - vpRect.left) + 16;
        const rawY = (info.clientY - vpRect.top) - hudRect.height - 14;
        const clampedX = Math.max(10, Math.min(vpRect.width - hudRect.width - 10, rawX));
        const clampedY = rawY < 10
          ? Math.min(vpRect.height - hudRect.height - 10, (info.clientY - vpRect.top) + 18)
          : Math.max(10, rawY);
        hud.style.left = `${Math.round(clampedX)}px`;
        hud.style.top = `${Math.round(clampedY)}px`;
      }
    }

    _applyBoxNumericSize() {
      const sm = this.sceneMgr;
      const unit = this.getNumericUnit();
      const mpu = this.store.getMetersPerUnit(unit);
      const readPos = (id) => parseFloat(document.getElementById(id)?.value || "");

      const sx = readPos("num-box-sx");
      const sy = readPos("num-box-sy");
      const sz = readPos("num-box-sz");
      if (![sx, sy, sz].every((v) => Number.isFinite(v) && v > 0)) {
        this._syncSectionUIFromScene(true);
        return;
      }

      // CAD (W=E, D=N, H=EL) -> WebGL halfSize (x=W/2, y=H/2, z=D/2); preserves center & rotation!
      sm.sectionBoxHalfSize.set(
        Math.max(0.05, sx * mpu * 0.5),
        Math.max(0.05, sz * mpu * 0.5),
        Math.max(0.05, sy * mpu * 0.5)
      );
      sm.sectionEnabled = true;
      sm.updateClippingPlanes();
      this._syncSectionUIFromScene(true);
    }

    _applyBoxNumericRotation() {
      const sm = this.sceneMgr;
      const rx = parseFloat(document.getElementById("num-box-rx")?.value || "0") || 0;
      const ry = parseFloat(document.getElementById("num-box-ry")?.value || "0") || 0;
      const rz = parseFloat(document.getElementById("num-box-rz")?.value || "0") || 0;

      // CAD (X, Y, Z) -> WebGL (X, Z, -Y): Euler(rx, rz, -ry, "YZX") = R_cadZ(rz) * R_cadY(ry) * R_cadX(rx)
      const euler = new THREE.Euler(rx * DEG2RAD, rz * DEG2RAD, -ry * DEG2RAD, "YZX");
      sm.sectionBoxQuaternion.setFromEuler(euler).normalize();
      sm.sectionEnabled = true;
      sm.updateClippingPlanes();
      this._syncSectionUIFromScene(true);
    }

    _syncSectionGizmoButtons() {
      const sm = this.sceneMgr;
      const gMode = this.sectionGizmo ? this.sectionGizmo.gizmoMode : "move";
      const facesBtn = document.getElementById("btn-sec-gizmo-faces");
      const moveBtn = document.getElementById("btn-sec-gizmo-move");
      const rotBtn = document.getElementById("btn-sec-gizmo-rotate");
      const scaleBtn = document.getElementById("btn-sec-gizmo-scale");

      if (facesBtn) {
        facesBtn.style.display = sm.sectionMode === "box" ? "" : "none";
        facesBtn.classList.toggle("active", sm.sectionMode === "box" && gMode === "faces");
      }
      moveBtn?.classList.toggle("active", gMode === "move");
      rotBtn?.classList.toggle("active", gMode === "rotate");
      if (scaleBtn) {
        scaleBtn.style.display = sm.sectionMode === "box" ? "" : "none";
        scaleBtn.classList.toggle("active", sm.sectionMode === "box" && gMode === "scale");
      }
    }

    _syncSectionUIFromScene(skipPlaneListRebuild) {
      const sm = this.sceneMgr;
      const unit = this.getNumericUnit();
      const decimals = unit === "mm" ? 1 : (unit === "m" ? 3 : 2);

      const cbEnabled = document.getElementById("cb-section-enabled");
      if (cbEnabled) cbEnabled.checked = sm.sectionEnabled;
      const cbGizmo = document.getElementById("cb-section-gizmo");
      if (cbGizmo) cbGizmo.checked = sm.sectionShowGizmo;
      const cbCutTint = document.getElementById("cb-section-cut-tint");
      if (cbCutTint) cbCutTint.checked = !!sm.sectionCutTint;
      const cbFollowView = document.getElementById("cb-sec-follow-view");
      if (cbFollowView) cbFollowView.checked = this.sectionGizmo ? !!this.sectionGizmo.followView : !!sm.sectionFollowView;
      const cbLinkPlanes = document.getElementById("cb-sec-link-planes");
      if (cbLinkPlanes) cbLinkPlanes.checked = !!sm.sectionPlanesLinked;

      document.getElementById("btn-tool-section")?.classList.toggle("active", sm.sectionEnabled);
      document.getElementById("btn-sec-mode-box")?.classList.toggle("active", sm.sectionMode === "box");
      document.getElementById("btn-sec-mode-planes")?.classList.toggle("active", sm.sectionMode === "planes");

      const boxControls = document.getElementById("sec-box-controls");
      const planesControls = document.getElementById("sec-planes-controls");
      if (boxControls) boxControls.style.display = sm.sectionMode === "box" ? "block" : "none";
      if (planesControls) planesControls.style.display = sm.sectionMode === "planes" ? "block" : "none";

      this._syncSectionGizmoButtons();

      const setNumIfIdle = (id, val, dec) => {
        const el = document.getElementById(id);
        if (!el || document.activeElement === el) return;
        el.value = Number(val.toFixed(dec));
      };

      const boxBadge = document.getElementById("sec-box-unit-badge");
      if (boxBadge) boxBadge.textContent = unit;
      const boxSizeBadge = document.getElementById("sec-box-size-unit-badge");
      if (boxSizeBadge) boxSizeBadge.textContent = unit;
      const planeBadge = document.getElementById("sec-plane-unit-badge");
      if (planeBadge) planeBadge.textContent = unit;

      // 1. Box numeric inputs (Min/Max + WxDxH Size + Rotation)
      sm.syncSectionBoxMinMaxFromTransform();
      const cadMin = this.store.webGlToCadPoint([sm.sectionBoxMin.x, sm.sectionBoxMin.y, sm.sectionBoxMax.z], unit);
      const cadMax = this.store.webGlToCadPoint([sm.sectionBoxMax.x, sm.sectionBoxMax.y, sm.sectionBoxMin.z], unit);

      setNumIfIdle("num-box-xmin", cadMin[0], decimals);
      setNumIfIdle("num-box-xmax", cadMax[0], decimals);
      setNumIfIdle("num-box-ymin", cadMin[1], decimals);
      setNumIfIdle("num-box-ymax", cadMax[1], decimals);
      setNumIfIdle("num-box-zmin", cadMin[2], decimals);
      setNumIfIdle("num-box-zmax", cadMax[2], decimals);

      const mpu = this.store.getMetersPerUnit(unit);
      setNumIfIdle("num-box-sx", (sm.sectionBoxHalfSize.x * 2) / mpu, decimals);
      setNumIfIdle("num-box-sy", (sm.sectionBoxHalfSize.z * 2) / mpu, decimals);
      setNumIfIdle("num-box-sz", (sm.sectionBoxHalfSize.y * 2) / mpu, decimals);

      const euler = new THREE.Euler().setFromQuaternion(sm.sectionBoxQuaternion, "YZX");
      setNumIfIdle("num-box-rx", euler.x * RAD2DEG, 1);
      setNumIfIdle("num-box-ry", -euler.z * RAD2DEG, 1);
      setNumIfIdle("num-box-rz", euler.y * RAD2DEG, 1);

      // 2. Planes list & active plane numeric inputs + smooth offset slider
      if (!skipPlaneListRebuild) {
        this._renderSectionPlanesList();
      } else {
        const rows = document.querySelectorAll("#sec-planes-list .sec-plane-row");
        const activeRow = rows[sm.activeSectionPlaneIndex];
        const activeBadge = activeRow?.querySelector(".sec-plane-badge");
        const curPl = sm.sectionPlanes[sm.activeSectionPlaneIndex];
        if (activeBadge && curPl) {
          activeBadge.textContent = curPl.alignment;
        }
      }
    }

    _renderSectionPlanesList() {
      const container = document.getElementById("sec-planes-list");
      if (!container) return;
      container.innerHTML = "";
      const sm = this.sceneMgr;

      for (let i = 0; i < sm.sectionPlanes.length; i++) {
        const pl = sm.sectionPlanes[i];
        const row = document.createElement("div");
        row.className = "sec-plane-row" + (i === sm.activeSectionPlaneIndex ? " active" : "");

        const left = document.createElement("div");
        left.className = "sec-plane-row-left";

        const cb = document.createElement("input");
        cb.type = "checkbox";
        cb.checked = pl.enabled;
        cb.title = `Enable / Disable Plane ${pl.id}`;
        cb.addEventListener("click", (e) => e.stopPropagation());
        cb.addEventListener("change", () => {
          pl.enabled = cb.checked;
          if (pl.enabled) {
            sm.sectionEnabled = true;
            sm.sectionMode = "planes";
            sm.activeSectionPlaneIndex = i;
          }
          sm.updateClippingPlanes();
          this._syncSectionUIFromScene(false);
        });

        const nameSpan = document.createElement("span");
        nameSpan.innerHTML = `<strong>Plane ${pl.id}</strong>`;

        const badge = document.createElement("span");
        badge.className = "sec-plane-badge";
        badge.textContent = pl.alignment;

        left.appendChild(cb);
        left.appendChild(nameSpan);
        left.appendChild(badge);

        const flipBtn = document.createElement("button");
        flipBtn.type = "button";
        flipBtn.className = "btn btn-sm";
        flipBtn.textContent = "⇄";
        flipBtn.title = `Flip Plane ${pl.id} side`;
        flipBtn.addEventListener("click", (e) => {
          e.stopPropagation();
          sm.flipSectionPlane(i);
          this._syncSectionUIFromScene(false);
          flipBtn.blur();
        });

        row.addEventListener("click", () => {
          sm.activeSectionPlaneIndex = i;
          sm.updateClippingPlanes();
          this._syncSectionUIFromScene(false);
        });

        row.appendChild(left);
        row.appendChild(flipBtn);
        container.appendChild(row);
      }
    }

    /* ==================== RIGHT PANEL: NAVISWORKS 3D MEASUREMENT ==================== */

    _bindMeasureControls() {
      document.getElementById("btn-meas-pt")?.addEventListener("click", (e) => {
        this._setActiveTool(this.activeTool === "measure-pt" ? "select" : "measure-pt");
        e.currentTarget.blur();
      });
      document.getElementById("btn-meas-obj")?.addEventListener("click", (e) => {
        this._setActiveTool(this.activeTool === "measure-obj" ? "select" : "measure-obj");
        e.currentTarget.blur();
      });

      document.querySelectorAll("[data-axis-lock]").forEach((btn) => {
        btn.addEventListener("click", () => {
          const requested = btn.dataset.axisLock || "none";
          const next = (requested !== "none" && this.measureAxisLock === requested) ? "none" : requested;
          this._setMeasureAxisLock(next);
          btn.blur();
        });
      });

      document.getElementById("cb-meas-snap")?.addEventListener("change", (e) => {
        this.enableSnap = e.target.checked;
      });

      document.getElementById("cb-meas-guides")?.addEventListener("change", (e) => {
        this.showMeasureGuides = e.target.checked;
        for (const m of this.measurements) {
          if (m.guideGroup) m.guideGroup.visible = this.showMeasureGuides;
        }
        if (this._measurePreview && this._measurePreview.guideGroup) {
          this._measurePreview.guideGroup.visible = this.showMeasureGuides && this.measureAxisLock === "none";
        }
        this.sceneMgr.requestRender();
      });

      document.getElementById("btn-meas-clear")?.addEventListener("click", (e) => {
        this.clearAllMeasurements();
        e.currentTarget.blur();
      });
    }

    _setMeasureAxisLock(axis) {
      this.measureAxisLock = (axis === "X" || axis === "Y" || axis === "Z") ? axis : "none";
      document.querySelectorAll("[data-axis-lock]").forEach((btn) => {
        btn.classList.toggle("active", btn.dataset.axisLock === this.measureAxisLock);
      });
      if (this.activeTool === "measure-pt") {
        const lockTxt = this.measureAxisLock === "none" ? "Free" : `Lock ${this.measureAxisLock}`;
        if (this._measurePendingPt) {
          this._updateMeasureStatus(`Point 1 picked (${lockTxt}). Move & click Point 2 (X/Y/Z lock, Esc cancel)...`);
          if (this._measurePreview) {
            const pA = this._measurePendingPt.pointGl;
            let nextPB = null;
            let rawPt = this._measurePreviewRawPt;
            if (this._measureLastCursor) {
              const cur = this._measureLastCursor;
              nextPB = this._computeAxisLockedPoint(pA, cur.rawHit, cur.clientX, cur.clientY, true);
              if (cur.rawHit && cur.rawHit.pointGl) rawPt = cur.rawHit.pointGl;
            } else if (rawPt) {
              nextPB = this._projectPointToAxisLock(pA, rawPt);
            }
            if (nextPB) {
              this._updateMeasurePreview(pA, nextPB, rawPt);
            }
          }
        } else {
          this._updateMeasureStatus(`Point-to-Point [${lockTxt}]: Click Point 1 on 3D model...`);
        }
      }
    }

    _projectPointToAxisLock(pA, rawPB) {
      if (this.measureAxisLock === "X") {
        return new THREE.Vector3(rawPB.x, pA.y, pA.z);
      }
      if (this.measureAxisLock === "Y") {
        // CAD Northing (Y) = WebGL -Z
        return new THREE.Vector3(pA.x, pA.y, rawPB.z);
      }
      if (this.measureAxisLock === "Z") {
        // CAD Elevation (Z) = WebGL +Y
        return new THREE.Vector3(pA.x, rawPB.y, pA.z);
      }
      return rawPB.clone();
    }

    _computeAxisLockedPoint(pA, rawHit, clientX, clientY, allowSkyPlanePreview = false) {
      if (rawHit && rawHit.pointGl) {
        return this._projectPointToAxisLock(pA, rawHit.pointGl);
      }
      if (this.measureAxisLock === "X") {
        return this.picker.closestPointOnAxisLine(clientX, clientY, pA, new THREE.Vector3(1, 0, 0));
      }
      if (this.measureAxisLock === "Y") {
        return this.picker.closestPointOnAxisLine(clientX, clientY, pA, new THREE.Vector3(0, 0, -1));
      }
      if (this.measureAxisLock === "Z") {
        return this.picker.closestPointOnAxisLine(clientX, clientY, pA, new THREE.Vector3(0, 1, 0));
      }
      if (allowSkyPlanePreview && this.picker.projectPointOnCameraPlane) {
        return this.picker.projectPointOnCameraPlane(clientX, clientY, pA);
      }
      return null;
    }

    _updateMeasureStatus(msg) {
      const el = document.getElementById("measure-status-text");
      if (el) el.textContent = msg;
    }

    _buildAxisGuideLines(pA, pB, opacity) {
      const guideGroup = new THREE.Group();
      const c1 = new THREE.Vector3(pB.x, pA.y, pA.z); // CAD X (Easting) leg
      const c2 = new THREE.Vector3(pB.x, pA.y, pB.z); // CAD Y (Northing) leg

      const addLeg = (a, b, hexColor) => {
        if (a.distanceToSquared(b) < 1e-10) return;
        const g = new THREE.BufferGeometry().setFromPoints([a, b]);
        const m = new THREE.LineBasicMaterial({
          color: hexColor,
          transparent: true,
          opacity,
          depthTest: false
        });
        const l = new THREE.Line(g, m);
        l.renderOrder = 998;
        guideGroup.add(l);
      };

      addLeg(pA, c1, 0xef4444); // ΔX Red
      addLeg(c1, c2, 0x22c55e); // ΔY Green
      addLeg(c2, pB, 0x3b82f6); // ΔZ Blue
      return guideGroup;
    }

    _disposeGroup(group) {
      if (!group) return;
      group.traverse((obj) => {
        if (obj.geometry) obj.geometry.dispose();
        if (obj.material) {
          if (Array.isArray(obj.material)) obj.material.forEach((m) => m.dispose());
          else obj.material.dispose();
        }
      });
    }

    _clearMeasurePreview() {
      this._measurePreviewRawPt = null;
      if (!this._measurePreview) return;
      if (this._measurePreview.group) {
        this.sceneMgr.measurePreviewGroup.remove(this._measurePreview.group);
        this._disposeGroup(this._measurePreview.group);
      }
      this._measurePreview.labelEl?.remove();
      this._measurePreview.dotAEl?.remove();
      this._measurePreview.dotBEl?.remove();
      this._measurePreview = null;
      this.sceneMgr.requestRender();
    }

    _updateMeasurePreview(pA, pB, rawPointGl) {
      if (rawPointGl) {
        this._measurePreviewRawPt = rawPointGl.clone();
      } else if (this.measureAxisLock === "none") {
        this._measurePreviewRawPt = pB.clone();
      }
      const overlay = document.getElementById("overlay-container");
      let prev = this._measurePreview;
      if (!prev) {
        const labelEl = document.createElement("div");
        labelEl.className = "measure-label-3d preview";
        const dotAEl = document.createElement("div");
        dotAEl.className = "measure-endpoint-dot preview";
        const dotBEl = document.createElement("div");
        dotBEl.className = "measure-endpoint-dot preview";
        overlay?.appendChild(labelEl);
        overlay?.appendChild(dotAEl);
        overlay?.appendChild(dotBEl);

        prev = {
          pA: pA.clone(),
          pB: pB.clone(),
          midGl: new THREE.Vector3(),
          group: null,
          guideGroup: null,
          labelEl,
          dotAEl,
          dotBEl
        };
        this._measurePreview = prev;
      } else {
        prev.pA.copy(pA);
        prev.pB.copy(pB);
        if (prev.group) {
          this.sceneMgr.measurePreviewGroup.remove(prev.group);
          this._disposeGroup(prev.group);
        }
      }

      prev.midGl.addVectors(pA, pB).multiplyScalar(0.5);

      const group = new THREE.Group();
      const lineColor =
        this.measureAxisLock === "X" ? 0xef4444 :
        this.measureAxisLock === "Y" ? 0x22c55e :
        this.measureAxisLock === "Z" ? 0x3b82f6 : 0xfacc15;

      const mainGeo = new THREE.BufferGeometry().setFromPoints([pA, pB]);
      const mainMat = new THREE.LineBasicMaterial({ color: lineColor, depthTest: false });
      const mainLine = new THREE.Line(mainGeo, mainMat);
      mainLine.renderOrder = 1000;
      group.add(mainLine);

      const guideGroup = this._buildAxisGuideLines(pA, pB, 0.72);
      guideGroup.visible = this.showMeasureGuides && this.measureAxisLock === "none";
      group.add(guideGroup);

      this.sceneMgr.measurePreviewGroup.add(group);
      prev.group = group;
      prev.guideGroup = guideGroup;

      this._refreshPreviewLabel();
      this._update3DOverlayPositions();
      this.sceneMgr.requestRender();
    }

    _formatMeasureLabelHtml(pA, pB, distMeters, centerDistMeters, axisLock) {
      const unit = this.getEffectiveUnit();
      const dX = Math.abs(pB.x - pA.x); // CAD Easting
      const dY = Math.abs(pB.z - pA.z); // CAD Northing (-GL Z)
      const dZ = Math.abs(pB.y - pA.y); // CAD Elevation (GL Y)

      const totalStr = this.store.formatLength(distMeters, unit);
      const dXStr = this.store.formatLength(dX, unit);
      const dYStr = this.store.formatLength(dY, unit);
      const dZStr = this.store.formatLength(dZ, unit);
      const lockBadge = axisLock && axisLock !== "none"
        ? `<span class="measure-lock-badge lock-${axisLock}">LOCK ${axisLock}</span>`
        : "";
      const ccHtml = centerDistMeters !== null
        ? `<div style="font-size:10px;color:#cbd5e1;margin-top:1px;">Center-to-Center: <strong>${this.store.formatLength(centerDistMeters, unit)}</strong></div>`
        : "";

      return `
        <div class="measure-label-total"><span>Total: ${totalStr}</span>${lockBadge}</div>
        <div class="measure-delta-row">
          <span class="measure-delta-x">ΔX: ${dXStr}</span>
          <span class="measure-delta-y">ΔY: ${dYStr}</span>
          <span class="measure-delta-z">ΔZ: ${dZStr}</span>
        </div>
        ${ccHtml}
      `;
    }

    _refreshPreviewLabel() {
      const prev = this._measurePreview;
      if (!prev || !prev.labelEl) return;
      const dist = prev.pA.distanceTo(prev.pB);
      prev.labelEl.innerHTML = this._formatMeasureLabelHtml(prev.pA, prev.pB, dist, null, this.measureAxisLock);
    }

    _addPointToPointMeasurement(pA, pB) {
      const a = pA.clone();
      const b = pB.clone();
      const distMeters = a.distanceTo(b);
      const lock = this.measureAxisLock;
      const title = lock !== "none" ? `Point-to-Point (${lock})` : "Point-to-Point";
      this._createMeasurementEntry(title, a, b, distMeters, null, lock);
    }

    _addObjectShortestDistanceMeasurement(compIdA, compIdB) {
      const res = this.picker.computeShortestDistance(compIdA, compIdB);
      if (!res) return;
      this._createMeasurementEntry(
        res.isPipeToPipe ? `Pipe Clearance (#${compIdA} ↔ #${compIdB})` : `Shortest Dist (#${compIdA} ↔ #${compIdB})`,
        res.pointA,
        res.pointB,
        res.distanceMeters,
        res.centerDistanceMeters,
        "none"
      );
    }

    _createMeasurementEntry(title, pA, pB, distMeters, centerDistMeters, axisLock) {
      const group = new THREE.Group();

      const mainColor =
        axisLock === "X" ? 0xef4444 :
        axisLock === "Y" ? 0x22c55e :
        axisLock === "Z" ? 0x3b82f6 : 0x38bdf8;

      const mainGeo = new THREE.BufferGeometry().setFromPoints([pA, pB]);
      const mainMat = new THREE.LineBasicMaterial({ color: mainColor, depthTest: false });
      const mainLine = new THREE.Line(mainGeo, mainMat);
      mainLine.renderOrder = 999;
      group.add(mainLine);

      const guideGroup = this._buildAxisGuideLines(pA, pB, 0.72);
      guideGroup.visible = this.showMeasureGuides && axisLock === "none";
      group.add(guideGroup);

      this.sceneMgr.measureGroup.add(group);

      const overlay = document.getElementById("overlay-container");
      const labelEl = document.createElement("div");
      labelEl.className = "measure-label-3d";
      const dotAEl = document.createElement("div");
      dotAEl.className = "measure-endpoint-dot";
      const dotBEl = document.createElement("div");
      dotBEl.className = "measure-endpoint-dot";
      overlay?.appendChild(labelEl);
      overlay?.appendChild(dotAEl);
      overlay?.appendChild(dotBEl);

      const entry = {
        id: this._nextMeasurementId++,
        title,
        pA: pA.clone(),
        pB: pB.clone(),
        midGl: new THREE.Vector3().addVectors(pA, pB).multiplyScalar(0.5),
        distMeters,
        centerDistMeters,
        axisLock: axisLock || "none",
        labelEl,
        dotAEl,
        dotBEl,
        obj3d: group,
        guideGroup
      };
      this.measurements.push(entry);
      this._refreshMeasurementLabels();
      this._update3DOverlayPositions();
      this.sceneMgr.requestRender();
    }

    _deleteMeasurementById(id) {
      const idx = this.measurements.findIndex((m) => m.id === id);
      if (idx < 0) return;
      const m = this.measurements[idx];
      this.sceneMgr.measureGroup.remove(m.obj3d);
      this._disposeGroup(m.obj3d);
      m.labelEl?.remove();
      m.dotAEl?.remove();
      m.dotBEl?.remove();
      this.measurements.splice(idx, 1);
      this._refreshMeasurementLabels();
      this.sceneMgr.requestRender();
    }

    _refreshMeasurementLabels() {
      const unit = this.getEffectiveUnit();
      const listEl = document.getElementById("measure-history-list");
      if (listEl) listEl.innerHTML = "";

      for (const m of this.measurements) {
        const dX = Math.abs(m.pB.x - m.pA.x);
        const dY = Math.abs(m.pB.z - m.pA.z);
        const dZ = Math.abs(m.pB.y - m.pA.y);

        const totalStr = this.store.formatLength(m.distMeters, unit);
        const dXStr = this.store.formatLength(dX, unit);
        const dYStr = this.store.formatLength(dY, unit);
        const dZStr = this.store.formatLength(dZ, unit);

        m.labelEl.innerHTML = this._formatMeasureLabelHtml(m.pA, m.pB, m.distMeters, m.centerDistMeters, m.axisLock);

        if (listEl) {
          const card = document.createElement("div");
          card.className = "info-card";
          card.innerHTML = `
            <div class="info-card-title">
              <span>#${m.id} ${this._escapeHtml(m.title)}</span>
              <span style="display:flex;align-items:center;gap:4px;">
                <strong style="color:var(--accent)">${totalStr}</strong>
                <button class="btn btn-sm" data-act="focus" title="Zoom to Measurement">Zoom</button>
                <button class="btn btn-sm btn-danger" data-act="del" title="Remove Measurement">✕</button>
              </span>
            </div>
            <div style="font-size:11px;color:var(--text-secondary);">
              <span class="axis-tag axis-x">ΔX:</span> ${dXStr} &nbsp;|&nbsp;
              <span class="axis-tag axis-y">ΔY:</span> ${dYStr} &nbsp;|&nbsp;
              <span class="axis-tag axis-z">ΔZ:</span> ${dZStr}
              ${m.centerDistMeters !== null ? `<br/>Center-to-Center: <strong>${this.store.formatLength(m.centerDistMeters, unit)}</strong>` : ""}
            </div>
          `;
          card.querySelector('[data-act="focus"]')?.addEventListener("click", (e) => {
            const minV = new THREE.Vector3(
              Math.min(m.pA.x, m.pB.x) - 0.5,
              Math.min(m.pA.y, m.pB.y) - 0.5,
              Math.min(m.pA.z, m.pB.z) - 0.5
            );
            const maxV = new THREE.Vector3(
              Math.max(m.pA.x, m.pB.x) + 0.5,
              Math.max(m.pA.y, m.pB.y) + 0.5,
              Math.max(m.pA.z, m.pB.z) + 0.5
            );
            this.cameraCtrl.fitToBounds(minV, maxV);
            e.currentTarget.blur();
          });
          card.querySelector('[data-act="del"]')?.addEventListener("click", (e) => {
            this._deleteMeasurementById(m.id);
            e.currentTarget.blur();
          });
          listEl.appendChild(card);
        }
      }
    }

    clearAllMeasurements() {
      for (const m of this.measurements) {
        this.sceneMgr.measureGroup.remove(m.obj3d);
        this._disposeGroup(m.obj3d);
        m.labelEl?.remove();
        m.dotAEl?.remove();
        m.dotBEl?.remove();
      }
      this.measurements = [];
      this._measurePendingPt = null;
      this._measurePendingCompId = 0;
      this._clearMeasurePreview();
      this._refreshMeasurementLabels();
      this.sceneMgr.requestRender();
    }

    /* ==================== RIGHT PANEL: SAVED VIEWPOINTS, NAVISWORKS REDLINES & REVIEW PINS ==================== */

    _bindViewpointsAndPinsControls() {
      // Save Viewpoint
      document.getElementById("btn-save-viewpoint")?.addEventListener("click", (e) => {
        const nameInput = document.getElementById("input-viewpoint-name");
        const name = (nameInput?.value || "").trim() || `Viewpoint #${this.viewpoints.length + 1}`;
        const existingOwner = this._getActiveRedlineOwnerObject();
        const carriedRedlines =
          (existingOwner && this.redlineOverlayVisible && this._isCameraMatchingState(this._getOwnerCameraState(existingOwner)))
            ? (existingOwner.redlines ? JSON.parse(JSON.stringify(existingOwner.redlines)) : [])
            : [];
        const vp = {
          id: Date.now() + Math.floor(Math.random() * 1000),
          name,
          camera: this.cameraCtrl.getCameraState(),
          colorMode: this.sceneMgr.colorMode,
          sectionState: this.sceneMgr.getSectionStateSnapshot(),
          sectionBoxEnabled: this.sceneMgr.sectionBoxEnabled,
          sectionBoxMin: [this.sceneMgr.sectionBoxMin.x, this.sceneMgr.sectionBoxMin.y, this.sceneMgr.sectionBoxMin.z],
          sectionBoxMax: [this.sceneMgr.sectionBoxMax.x, this.sceneMgr.sectionBoxMax.y, this.sceneMgr.sectionBoxMax.z],
          redlines: carriedRedlines
        };
        this.viewpoints.push(vp);
        this.activeRedlineOwner = { kind: "viewpoint", id: vp.id };
        this.redlineOverlayVisible = vp.redlines.length > 0;
        if (nameInput) nameInput.value = "";
        this._renderViewpointsList();
        this._renderPinsList();
        this._syncRedlineHeaderBadge();
        this._renderRedlineCanvas();
        this._persistReviewSession();
        e.currentTarget.blur();
      });

      // Place 3D Pin tool
      const placePinBtn = document.getElementById("btn-start-place-pin");
      placePinBtn?.addEventListener("click", () => {
        this._setActiveTool(this.activeTool === "place-pin" ? "select" : "place-pin");
        placePinBtn.blur();
      });

      // 3D Review Pin Filter Bar & Hide-Resolved 3D Toggle
      document.getElementById("pin-filter-severity")?.addEventListener("change", (e) => {
        this._pinFilterSeverity = e.target.value || "all";
        this._renderPinsList();
      });
      document.getElementById("pin-filter-status")?.addEventListener("change", (e) => {
        this._pinFilterStatus = e.target.value || "all";
        this._renderPinsList();
      });
      const pinSearchInput = document.getElementById("pin-filter-search");
      pinSearchInput?.addEventListener("input", (e) => {
        this._pinFilterSearch = (e.target.value || "").trim().toLowerCase();
        this._renderPinsList();
      });
      pinSearchInput?.addEventListener("keydown", (e) => {
        if (e.key === "Enter") pinSearchInput.blur();
      });
      document.getElementById("cb-hide-resolved-pins-3d")?.addEventListener("change", (e) => {
        this._hideResolvedPinsIn3D = !!e.target.checked;
        for (const p of this.reviewPins) {
          this._syncPinMarkerVisual(p);
        }
        this._update3DOverlayPositions();
      });
      this._renderPinsList();

      // Redline Tool Buttons (Cloud, Arrow, Callout, Text, Freehand, Box, Ellipse, Erase)
      document.querySelectorAll("[data-redline-tool]").forEach((btn) => {
        btn.addEventListener("click", () => {
          const tool = btn.dataset.redlineTool;
          this._setActiveTool(this.activeTool === tool ? "select" : tool);
          btn.blur();
        });
      });

      // Redline Color Picker & Quick Preset Swatches
      const rlColorInput = document.getElementById("input-redline-color");
      const rlSwatches = document.querySelectorAll(".redline-swatch");
      const applyRedlineColor = (hex) => {
        if (!hex || !/^#[0-9a-f]{6}$/i.test(hex)) return;
        const norm = hex.toLowerCase();
        this.redlineColor = norm;
        if (rlColorInput && rlColorInput.value.toLowerCase() !== norm) {
          rlColorInput.value = norm;
        }
        rlSwatches.forEach((sw) => {
          sw.classList.toggle("active", (sw.dataset.redlineColor || "").toLowerCase() === norm);
        });
        safeStorageSet("p3d_redline_color", norm);
      };
      const savedRlCol = safeStorageGet("p3d_redline_color");
      if (savedRlCol) applyRedlineColor(savedRlCol);

      rlColorInput?.addEventListener("input", (e) => applyRedlineColor(e.target.value));
      rlColorInput?.addEventListener("change", (e) => applyRedlineColor(e.target.value));
      rlSwatches.forEach((sw) => {
        sw.addEventListener("click", () => {
          applyRedlineColor(sw.dataset.redlineColor);
          sw.blur();
        });
      });

      // Redline Stroke Thickness & Font Size
      const thickSelect = document.getElementById("select-redline-thickness");
      if (thickSelect) {
        const savedThick = safeStorageGet("p3d_redline_thickness");
        if (savedThick === "thin" || savedThick === "medium" || savedThick === "thick") {
          this.redlineThickness = savedThick;
          thickSelect.value = savedThick;
        }
        thickSelect.addEventListener("change", (e) => {
          this.redlineThickness = e.target.value;
          safeStorageSet("p3d_redline_thickness", this.redlineThickness);
        });
      }

      const fontSelect = document.getElementById("select-redline-fontsize");
      if (fontSelect) {
        const savedFont = safeStorageGet("p3d_redline_fontsize");
        if (savedFont === "small" || savedFont === "medium" || savedFont === "large") {
          this.redlineFontSize = savedFont;
          fontSelect.value = savedFont;
        }
        fontSelect.addEventListener("change", (e) => {
          this.redlineFontSize = e.target.value;
          safeStorageSet("p3d_redline_fontsize", this.redlineFontSize);
        });
      }

      // Redline Undo & Clear All
      document.getElementById("btn-redline-undo")?.addEventListener("click", (e) => {
        this._undoLastRedline();
        e.currentTarget.blur();
      });

      document.getElementById("btn-redline-clear")?.addEventListener("click", (e) => {
        this._clearActiveRedlines();
        e.currentTarget.blur();
      });

      // Hide Redline Overlay badge close button
      document.getElementById("btn-redline-hide-overlay")?.addEventListener("click", (e) => {
        if (this._isRedlineTool(this.activeTool)) {
          this._setActiveTool("select");
        }
        this.redlineOverlayVisible = false;
        this._syncRedlineHeaderBadge();
        this._renderRedlineCanvas();
        e.currentTarget.blur();
      });

      // Inline Text / Callout Editor Apply & Cancel
      document.getElementById("btn-redline-text-ok")?.addEventListener("click", (e) => {
        this._commitRedlineInlineText();
        e.currentTarget.blur();
      });
      document.getElementById("btn-redline-text-cancel")?.addEventListener("click", (e) => {
        this._cancelRedlineInlineText();
        e.currentTarget.blur();
      });
      const inlineTextarea = document.getElementById("redline-inline-textarea");
      inlineTextarea?.addEventListener("keydown", (e) => {
        if (e.key === "Enter" && !e.shiftKey) {
          e.preventDefault();
          e.stopPropagation();
          this._commitRedlineInlineText();
        } else if (e.key === "Escape") {
          e.preventDefault();
          e.stopPropagation();
          this._cancelRedlineInlineText();
        }
      });

      // Bind 2D Redline Canvas Pointer Drawing Events
      this._initRedlineCanvasEvents();

      // Export Review Session JSON (includes viewpoints + reviewPins + normalized 2D redlines)
      document.getElementById("btn-export-review-json")?.addEventListener("click", (e) => {
        if (this._redlinePendingText) this._commitRedlineInlineText();
        const payload = this._buildReviewSessionPayload();
        const blob = new Blob([JSON.stringify(payload, null, 2)], { type: "application/json;charset=utf-8" });
        const url = URL.createObjectURL(blob);
        const a = document.createElement("a");
        a.href = url;
        a.download = "Plant3D_Review_Session.json";
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 60000);
        e.currentTarget.blur();
      });

      const importInput = document.getElementById("file-import-review");
      document.getElementById("btn-import-review-json")?.addEventListener("click", (e) => {
        importInput?.click();
        e.currentTarget.blur();
      });
      importInput?.addEventListener("change", async (e) => {
        const file = e.target.files?.[0];
        if (!file) return;
        try {
          const txt = await file.text();
          this.importReviewSessionData(JSON.parse(txt), { persist: true });
        } catch (err) {
          alert("Invalid Review JSON file: " + err.message);
        }
        importInput.value = "";
      });

      // Intercept Ctrl+S (in-place Save) and Ctrl+Shift+S (Save As...) cleanly
      window.addEventListener("keydown", (e) => {
        if ((e.ctrlKey || e.metaKey) && !e.altKey && (e.code === "KeyS" || e.key === "s" || e.key === "S")) {
          e.preventDefault();
          e.stopPropagation();
          if (e.repeat) return;
          this._saveHtmlWithMarkups({ saveAs: !!e.shiftKey });
        }
      }, true);

      // Commit pending Redline edit and warn before closing tab if unsaved markups exist
      window.addEventListener("beforeunload", (e) => {
        if (this._redlinePendingText) {
          this._commitRedlineInlineText();
        }
        if (this._isReviewDirty) {
          e.preventDefault();
          e.returnValue = "";
        }
      });
    }

    _getExportIdentity() {
      const metaEl = document.querySelector('meta[name="p3d-export-id"]');
      const metaId = (metaEl?.getAttribute("content") || "").trim();
      if (metaId && !/^__[A-Z0-9_]+__$/.test(metaId)) return metaId;
      const bootId = (window.__P3D_BOOT__?.exportId || "").trim();
      if (bootId) return bootId;
      const h0 = this.store.models[0]?.header;
      if (h0?.exportId) return String(h0.exportId).trim();
      if (h0?.exportUtc) return `utc:${h0.exportUtc}`;
      return "";
    }

    _extractExportIdFromHtmlHead(headText) {
      if (!headText) return null;
      const metaTags = headText.match(/<meta\b[^>]*>/gi);
      if (!metaTags) return null;
      for (const tag of metaTags) {
        if (/\bname\s*=\s*["']p3d-export-id["']/i.test(tag)) {
          const m = tag.match(/\bcontent\s*=\s*["']([^"']*)["']/i);
          const val = m && m[1] ? m[1].trim() : "";
          if (val && !/^__[A-Z0-9_]+__$/.test(val)) return val;
        }
      }
      return null;
    }

    _computeReviewStorageKey() {
      if (this._reviewStorageKey) return this._reviewStorageKey;
      let pathNorm = "";
      try {
        pathNorm = decodeURIComponent(window.location.pathname || "").toLowerCase();
      } catch {
        pathNorm = String(window.location.pathname || "").toLowerCase();
      }
      const pathHash = fnv1a32(pathNorm, 2166136261);
      const m0 = this.store.models[0];
      const exportId = this._getExportIdentity();
      const title = m0?.title || document.title || "Plant3D";
      const rawOrigin = Array.isArray(m0?.header?.worldOriginCad)
        ? m0.header.worldOriginCad
        : this.store.baseOriginCad;
      const orig = Array.isArray(rawOrigin)
        ? rawOrigin.map((n) => Math.round(Number(n) || 0)).join(",")
        : "0,0,0";
      const baseCompCount = Number.isFinite(Number(m0?.header?.totalComponents))
        ? Number(m0.header.totalComponents)
        : (m0 ? (m0.compIdEnd - m0.compIdStart + 1) : 0);
      const unit = this.store.baseSourceUnit || "mm";
      const identityRaw = exportId
        ? `eid:${exportId}||${title}||${orig}||${baseCompCount}||${unit}`
        : `legacy:${title}||${orig}||${baseCompCount}||${unit}`;
      const idHash = `${fnv1a32(identityRaw, 2166136261)}_${fnv1a32(identityRaw, 3735928559)}`;
      this._reviewStoragePrefix = `p3d_review_v3_${pathHash}_`;
      this._reviewStorageKey = `${this._reviewStoragePrefix}${idHash}`;
      return this._reviewStorageKey;
    }

    _pruneStaleReviewStorageKeys() {
      try {
        const storage = window.localStorage;
        if (!storage) return;
        const currentKey = this._computeReviewStorageKey();
        const currentPathPrefix = this._reviewStoragePrefix;
        const toRemove = [];
        for (let i = 0; i < storage.length; i++) {
          const k = storage.key(i);
          if (!k) continue;
          if (k.startsWith("p3d_review_v2_")) {
            toRemove.push(k);
            continue;
          }
          if (currentPathPrefix && k.startsWith(currentPathPrefix) && k !== currentKey) {
            toRemove.push(k);
          }
        }
        for (const k of toRemove) {
          storage.removeItem(k);
        }
      } catch {
        // Ignore storage restrictions
      }
    }

    _signatureFromPayload(payload) {
      if (!payload || typeof payload !== "object") return '{"v":[],"p":[]}';
      const v = Array.isArray(payload.viewpoints) ? payload.viewpoints.map((vp) => ({
        id: vp.id,
        name: vp.name || "",
        camera: vp.camera || null,
        colorMode: ALLOWED_COLOR_MODES.has(vp.colorMode) ? vp.colorMode : null,
        sectionState: vp.sectionState || null,
        redlines: Array.isArray(vp.redlines) ? vp.redlines : []
      })) : [];
      const p = Array.isArray(payload.reviewPins) ? payload.reviewPins.map((pin) => ({
        id: pin.id,
        title: pin.title || "",
        severity: pin.severity || "Info",
        status: normalizePinStatus(pin.status),
        author: pin.author || "Reviewer",
        note: pin.note || "",
        compId: Number.isInteger(Number(pin.compId)) && Number(pin.compId) > 0 ? Math.floor(Number(pin.compId)) : 0,
        cadHandle: typeof pin.cadHandle === "string" ? pin.cadHandle.trim() : "",
        sourceModel: typeof pin.sourceModel === "string" ? pin.sourceModel : "",
        pointGl: Array.isArray(pin.pointGl)
          ? pin.pointGl.map(Number)
          : (pin.pointGl ? [Number(pin.pointGl.x) || 0, Number(pin.pointGl.y) || 0, Number(pin.pointGl.z) || 0] : [0, 0, 0]),
        cameraState: pin.cameraState || null,
        colorMode: ALLOWED_COLOR_MODES.has(pin.colorMode) ? pin.colorMode : null,
        sectionState: pin.sectionState || null,
        redlines: Array.isArray(pin.redlines) ? pin.redlines : []
      })) : [];
      return JSON.stringify({ v, p });
    }

    _setReviewDirty(isDirty) {
      this._isReviewDirty = !!isDirty;
      const topBtn = document.getElementById("btn-save-topbar");
      if (topBtn) {
        topBtn.textContent = this._isReviewDirty ? "Save*" : "Save";
        topBtn.classList.toggle("dirty", this._isReviewDirty);
      }
      if (this.desktopBridge && this.desktopBridge.isActive() && this.desktopBridge.hasNativeMessaging()) {
        try {
          window.chrome.webview.postMessage({ type: "dirty-state", dirty: this._isReviewDirty });
        } catch {
          // Ignore host messaging errors during teardown
        }
      }
    }

    _markReviewClean(payload) {
      this._lastSavedSignature = this._signatureFromPayload(payload || this._buildReviewSessionPayload(1));
      this._setReviewDirty(false);
      safeStorageRemove(this._computeReviewStorageKey());
    }

    _buildReviewSessionPayload(updatedAtOverride) {
      const nowMs = (typeof updatedAtOverride === "number" && Number.isFinite(updatedAtOverride) && updatedAtOverride > 0)
        ? updatedAtOverride
        : Date.now();
      const iso = new Date(nowMs).toISOString();
      return {
        version: 2,
        exportId: this._getExportIdentity() || undefined,
        modelTitle: this.store.models[0]?.title || "Plant3D",
        exportedAt: iso,
        savedAt: iso,
        updatedAt: nowMs,
        viewpoints: this.viewpoints.map((vp) => ({
          ...vp,
          redlines: Array.isArray(vp.redlines) ? vp.redlines : []
        })),
        reviewPins: this.reviewPins.map((p) => {
          const item = {
            id: p.id,
            title: p.title,
            severity: p.severity,
            status: normalizePinStatus(p.status),
            author: p.author,
            note: p.note,
            compId: p.compId,
            pointGl: [p.pointGl.x, p.pointGl.y, p.pointGl.z],
            cameraState: p.cameraState,
            colorMode: p.colorMode || null,
            sectionState: p.sectionState || null,
            redlines: Array.isArray(p.redlines) ? p.redlines : []
          };
          if (p.cadHandle) item.cadHandle = p.cadHandle;
          if (p.sourceModel) item.sourceModel = p.sourceModel;
          return item;
        })
      };
    }

    _writeEmbeddedReviewScript(docRoot, payload) {
      const serialized = serializeJsonForScriptTag(payload);
      const existingAll = docRoot.querySelectorAll(`script#${EMBEDDED_REVIEW_SCRIPT_ID}`);
      let el = existingAll[0] || null;
      for (let i = 1; i < existingAll.length; i++) {
        existingAll[i].remove();
      }
      if (!el) {
        const ownerDoc = docRoot.nodeType === 9 ? docRoot : (docRoot.ownerDocument || document);
        el = ownerDoc.createElement("script");
        el.id = EMBEDDED_REVIEW_SCRIPT_ID;
        el.type = "application/json";
        const body = docRoot.nodeType === 9 ? docRoot.body : docRoot.querySelector("body");
        if (body) body.appendChild(el);
      }
      el.textContent = serialized;
      return el;
    }

    _readEmbeddedReviewData() {
      const el = document.getElementById(EMBEDDED_REVIEW_SCRIPT_ID);
      if (!el) return null;
      const raw = (el.textContent || "").trim();
      if (!raw || raw === "{}") return null;
      try {
        const parsed = JSON.parse(raw);
        if (!parsed || typeof parsed !== "object") return null;
        if (!Array.isArray(parsed.viewpoints) && !Array.isArray(parsed.reviewPins)) return null;
        return parsed;
      } catch {
        return null;
      }
    }

    _readLocalStorageReviewData() {
      const raw = safeStorageGet(this._computeReviewStorageKey());
      if (!raw) return null;
      try {
        const parsed = JSON.parse(raw);
        if (!parsed || typeof parsed !== "object") return null;
        if (!Array.isArray(parsed.viewpoints) && !Array.isArray(parsed.reviewPins)) return null;
        return parsed;
      } catch {
        return null;
      }
    }

    _updateReviewTabBadge() {
      const tabBtn = document.querySelector('.tab-btn[data-target="tab-viewpoints"]');
      if (!tabBtn) return;
      const total = this.reviewPins.length + this.viewpoints.length;
      tabBtn.textContent = total > 0 ? `Views/Pins (${total})` : "Views/Pins";
    }

    _updateReviewSaveStatus(message, tone = "") {
      if (typeof message !== "string") return;
      this._lastReviewSaveStatus = message;
      const topBtn = document.getElementById("btn-save-topbar");
      if (topBtn) {
        topBtn.title = message;
      }
    }

    _persistReviewSession(customStatus, bumpTimestamp = true) {
      const nextTs = bumpTimestamp
        ? Math.max(Date.now(), (this._reviewUpdatedAt || 0) + 1)
        : (this._reviewUpdatedAt || Date.now());
      this._reviewUpdatedAt = nextTs;

      const payload = this._buildReviewSessionPayload(nextTs);
      // 1. Live DOM embedded data
      this._writeEmbeddedReviewScript(document, payload);

      // 2. Scoped draft recovery in localStorage only while unsaved changes differ from HTML on disk
      const isDirty = this._signatureFromPayload(payload) !== this._lastSavedSignature;
      this._setReviewDirty(isDirty);
      if (isDirty) {
        try {
          safeStorageSet(this._computeReviewStorageKey(), JSON.stringify(payload));
        } catch {
          // Ignore quota or privacy restrictions
        }
      } else {
        safeStorageRemove(this._computeReviewStorageKey());
      }

      this._updateReviewTabBadge();
      const totalPins = this.reviewPins.length;
      const totalVps = this.viewpoints.length;
      if (customStatus) {
        this._updateReviewSaveStatus(customStatus, isDirty ? "unsaved" : "");
      } else if (isDirty) {
        this._updateReviewSaveStatus(
          `Unsaved draft (${totalPins} pin(s), ${totalVps} view(s)) — press Ctrl+S to save to HTML`,
          "unsaved"
        );
      } else {
        this._updateReviewSaveStatus(
          totalPins > 0 || totalVps > 0
            ? `All markups saved (${totalPins} pin(s), ${totalVps} view(s))`
            : "No unsaved markups (Ctrl+S to save)",
          totalPins > 0 || totalVps > 0 ? "saved" : ""
        );
      }
      return payload;
    }

    restorePersistedReviewSession(opts = {}) {
      this._computeReviewStorageKey();
      this._pruneStaleReviewStorageKeys();
      void this._preloadSavedFileHandle();

      const preserveViewForSync = !!opts.preserveViewForSync;
      const embedded = this._readEmbeddedReviewData();
      if (preserveViewForSync) {
        safeStorageRemove(this._computeReviewStorageKey());
      }
      const local = preserveViewForSync ? null : this._readLocalStorageReviewData();
      this._loadedDiskReviewUpdatedAt = Number(embedded?.updatedAt) || 0;
      this._lastDiskReviewUpdatedAt = this._loadedDiskReviewUpdatedAt;
      this._lastSavedSignature = this._signatureFromPayload(embedded);

      let chosen = null;
      let source = "";
      if (embedded && local) {
        const embTs = Number(embedded.updatedAt) || 0;
        const locTs = Number(local.updatedAt) || 0;
        if (embTs >= locTs) {
          chosen = embedded;
          source = "embedded HTML";
        } else {
          chosen = local;
          source = "draft";
        }
      } else if (embedded) {
        chosen = embedded;
        source = "embedded HTML";
      } else if (local) {
        chosen = local;
        source = "draft";
      }

      if (!chosen) {
        this._setReviewDirty(false);
        this._updateReviewTabBadge();
        this._updateReviewSaveStatus("No unsaved markups (Ctrl+S to save)");
        return false;
      }

      const chosenTs = Number(chosen.updatedAt) || Date.now();
      this._reviewUpdatedAt = chosenTs;
      this.importReviewSessionData(chosen, {
        persist: false,
        syncDom: true,
        updatedAt: chosenTs,
        preserveCamera: preserveViewForSync
      });

      this._resizeRedlineCanvas();
      this._update3DOverlayPositions();
      this.sceneMgr.requestRender();

      const totalPins = this.reviewPins.length;
      const totalVps = this.viewpoints.length;

      if (source === "embedded HTML") {
        // HTML file on disk is up-to-date; remove any older local draft for this export
        safeStorageRemove(this._computeReviewStorageKey());
        this._markReviewClean();
        if (totalPins > 0 || totalVps > 0) {
          this._updateReviewSaveStatus(`Loaded ${totalPins} pin(s), ${totalVps} view(s) from HTML`, "saved");
          if (!preserveViewForSync) {
            document.querySelectorAll('.tab-btn[data-group="right"]').forEach((b) =>
              b.classList.toggle("active", b.dataset.target === "tab-viewpoints"));
            document.querySelectorAll('.tab-pane[data-group="right"]').forEach((p) =>
              p.classList.toggle("active", p.id === "tab-viewpoints"));
          }
        } else {
          this._updateReviewSaveStatus("No unsaved markups (Ctrl+S to save)");
        }
      } else {
        const draftDiffers = this._signatureFromPayload(this._buildReviewSessionPayload(1)) !== this._lastSavedSignature;
        this._setReviewDirty(draftDiffers);
        if (draftDiffers) {
          this._updateReviewSaveStatus(
            `Unsaved draft restored (${totalPins} pin(s), ${totalVps} view(s)) — press Ctrl+S to save to HTML`,
            "unsaved"
          );
          if (!preserveViewForSync) {
            document.querySelectorAll('.tab-btn[data-group="right"]').forEach((b) =>
              b.classList.toggle("active", b.dataset.target === "tab-viewpoints"));
            document.querySelectorAll('.tab-pane[data-group="right"]').forEach((p) =>
              p.classList.toggle("active", p.id === "tab-viewpoints"));
          }
        } else {
          safeStorageRemove(this._computeReviewStorageKey());
          this._updateReviewSaveStatus(
            totalPins > 0 || totalVps > 0
              ? `Loaded ${totalPins} pin(s), ${totalVps} view(s) from HTML`
              : "No unsaved markups (Ctrl+S to save)",
            totalPins > 0 || totalVps > 0 ? "saved" : ""
          );
        }
      }
      return true;
    }

    _requiresExternalChunksOnSave(opts = {}) {
      const isChunked = window.__P3D_BOOT__?.mode === "chunked";
      if (!isChunked) return false;
      if (opts.inlineChunks === false) return true;
      return !(Array.isArray(window.__P3D_INLINE_SAVE_CHUNKS__) && window.__P3D_INLINE_SAVE_CHUNKS__.length > 0);
    }

    _getSuggestedHtmlFilename(opts = {}) {
      const saveAs = !!opts.saveAs;
      const isChunked = window.__P3D_BOOT__?.mode === "chunked";
      if (isChunked) {
        if (!saveAs || !opts.inlineChunks) {
          return "index.html";
        }
      }
      try {
        const decoded = decodeURIComponent(window.location.pathname || "");
        const base = decoded.split(/[\\/]/).pop() || "";
        if (/\.html?$/i.test(base) && (base.toLowerCase() !== "index.html" || !isChunked)) {
          return base;
        }
      } catch {
        // Ignore malformed URI
      }
      const safeTitle = (this.store.models[0]?.title || "Plant3D_Model")
        .replace(/[<>:"/\\|?*\x00-\x1f]+/g, "_")
        .trim() || "Plant3D_Model";
      return `${safeTitle}_3DViewer.html`;
    }

    _getNormalizedLocationPath() {
      try {
        return decodeURIComponent(window.location.pathname || "").replace(/\\/g, "/").toLowerCase();
      } catch {
        return String(window.location.pathname || "").replace(/\\/g, "/").toLowerCase();
      }
    }

    _getFileHandleStorageKey() {
      const pathNorm = this._getNormalizedLocationPath();
      return `p3d_fh_${fnv1a32(pathNorm, 2166136261)}_${fnv1a32(pathNorm, 3735928559)}`;
    }

    _getSavePickerId() {
      const pathNorm = this._getNormalizedLocationPath();
      const idx = pathNorm.lastIndexOf("/");
      const dirPath = idx > 0 ? pathNorm.slice(0, idx) : pathNorm;
      return `p3d_d_${fnv1a32(dirPath, 2166136261)}`;
    }

    async _preloadSavedFileHandle() {
      if (typeof window.showSaveFilePicker !== "function" || this._saveFileHandle) return false;
      const key = this._getFileHandleStorageKey();
      const cached = await idbLoadHandle(key);
      if (!cached || typeof cached.createWritable !== "function") return false;
      // Guard against stale handle if the file was renamed or path hash collided
      const currentBase = this._getNormalizedLocationPath().split("/").pop() || "";
      if (/\.html?$/i.test(currentBase) && cached.name && cached.name.toLowerCase() !== currentBase) {
        void idbDeleteHandle(key);
        return false;
      }
      if (!this._saveFileHandle) {
        this._saveFileHandle = cached;
        this._saveFileHandleFromIdb = true;
      }
      return true;
    }

    _matchEmbeddedReviewScriptInHtml(tailText) {
      if (!tailText) return { found: false, data: null };
      const rx = new RegExp(
        `<script\\b[^>]*\\bid\\s*=\\s*["']${EMBEDDED_REVIEW_SCRIPT_ID}["'][^>]*>([\\s\\S]*?)<\\/script>`,
        "gi"
      );
      let sawEmptyTag = false;
      let m;
      while ((m = rx.exec(tailText)) !== null) {
        const raw = (m[1] || "").trim();
        if (!raw || raw === "{}") {
          sawEmptyTag = true;
          continue;
        }
        try {
          const parsed = JSON.parse(raw);
          if (parsed && typeof parsed === "object") {
            return { found: true, data: parsed };
          }
        } catch {
          // Ignore non-JSON matches (e.g., JS string literals mentioning the tag)
        }
      }
      return { found: sawEmptyTag, data: null };
    }

    _extractEmbeddedReviewFromHtmlTail(tailText) {
      return this._matchEmbeddedReviewScriptInHtml(tailText).data;
    }

    async _verifyTargetHandleMatchesExport(handle) {
      this._lastVerifyCancelReason = "";
      this._lastDiskReviewUpdatedAt = this._loadedDiskReviewUpdatedAt || 0;
      if (!handle || typeof handle.getFile !== "function") return true;
      const rawIdentity = this._getExportIdentity();
      // Legacy pre-exportId HTML files fall back to "utc:..."; do not compare that against <meta name="p3d-export-id">
      const currentExportId = rawIdentity && !rawIdentity.startsWith("utc:") ? rawIdentity : "";
      let file = null;
      try {
        file = await handle.getFile();
      } catch {
        return true;
      }
      if (!file || file.size === 0) return true;

      let headText = "";
      try {
        headText = await file.slice(0, 8192).text();
      } catch {
        return true;
      }

      const targetExportId = this._extractExportIdFromHtmlHead(headText);
      const fileName = handle.name || "selected file";
      if (targetExportId && (!currentExportId || targetExportId !== currentExportId)) {
        const proceed = window.confirm(
          `Warning: "${fileName}" on disk belongs to a DIFFERENT Plant 3D export (for example, a newer re-export or a different model).\n\n` +
          "Overwriting it will replace that file with the model currently open in this tab.\n\n" +
          "Click OK to overwrite anyway, or Cancel to keep the file on disk safe (use Save As... to write a separate copy)."
        );
        if (!proceed) {
          this._lastVerifyCancelReason = "mismatch";
          this._updateReviewSaveStatus(`Save cancelled — "${fileName}" belongs to a different export`, "error");
        }
        return proceed;
      }
      if (!targetExportId && currentExportId) {
        const proceed = window.confirm(
          `Warning: "${fileName}" does not match this Plant 3D viewer export.\n\n` +
          "Click OK to overwrite it anyway, or Cancel to choose another file."
        );
        if (!proceed) {
          this._lastVerifyCancelReason = "mismatch";
          this._updateReviewSaveStatus(`Save cancelled — "${fileName}" does not match this export`, "error");
        }
        return proceed;
      }

      // Overwrite-conflict guard for shared folders: inspect embedded review payload near EOF
      // Widen only when the actual <script id="p3d-embedded-review-data"> tag was truncated (not bare string inside uiController.js)
      // shortcut: tail scan caps at 32 MB from EOF; widen further if embedded review JSON ever exceeds ~30 MB
      try {
        const tailWindows = [2 * 1024 * 1024, 8 * 1024 * 1024, 32 * 1024 * 1024];
        let diskReview = null;
        for (const winBytes of tailWindows) {
          const tailStart = Math.max(0, file.size - winBytes);
          const tailText = await file.slice(tailStart, file.size).text();
          const matched = this._matchEmbeddedReviewScriptInHtml(tailText);
          if (matched.found) {
            diskReview = matched.data;
            break;
          }
          if (tailStart === 0) break;
        }
        const diskUpdatedAt = Number(diskReview?.updatedAt) || 0;
        if (diskUpdatedAt > this._lastDiskReviewUpdatedAt) {
          this._lastDiskReviewUpdatedAt = diskUpdatedAt;
        }
        if (diskUpdatedAt > (this._loadedDiskReviewUpdatedAt || 0)) {
          const savedAtStr = new Date(diskUpdatedAt).toLocaleString();
          const diskPins = Array.isArray(diskReview.reviewPins) ? diskReview.reviewPins.length : 0;
          const diskVps = Array.isArray(diskReview.viewpoints) ? diskReview.viewpoints.length : 0;
          const proceed = window.confirm(
            `Conflict Warning: "${fileName}" on disk was updated more recently than the version loaded in this tab.\n\n` +
            `Disk file saved: ${savedAtStr} (${diskPins} pin(s), ${diskVps} viewpoint(s))\n\n` +
            "Overwriting it now will replace those newer comments/markups.\n" +
            "Recommended: Click Cancel and press Sync first to load the latest changes.\n\n" +
            "Click OK to force overwrite anyway, or Cancel to abort Save."
          );
          if (!proceed) {
            this._lastVerifyCancelReason = "conflict";
            this._updateReviewSaveStatus(
              "Save cancelled — newer changes exist on disk (click Sync first)",
              "error"
            );
          }
          return proceed;
        }
      } catch {
        // Ignore tail read errors and allow save to proceed
      }
      return true;
    }

    _buildCleanSaveableHtml(payload, opts = {}) {
      const inlineChunks = opts.inlineChunks !== false;
      const clone = document.documentElement.cloneNode(true);
      sanitizeHtmlDomTreeForCleanBoot(clone, true);
      const ownerDoc = clone.ownerDocument || document;

      // Remove any previously embedded appended-package scripts so re-saves never duplicate them
      clone.querySelectorAll("script.p3d-appended-pkg").forEach((s) => s.remove());

      let manifestScript = clone.querySelector("script#p3d-boot-manifest");
      if (!manifestScript) {
        const allScripts = clone.querySelectorAll("script");
        for (const sc of allScripts) {
          if (/^\s*window\.__P3D_BOOT__\s*=/.test(sc.textContent || "")) {
            manifestScript = sc;
            break;
          }
        }
      }

      // Only convert Chunked Folder -> standalone inline HTML when requested (Save As...) and chunks fit in memory
      if (inlineChunks &&
          window.__P3D_BOOT__?.mode === "chunked" &&
          Array.isArray(window.__P3D_INLINE_SAVE_CHUNKS__) &&
          window.__P3D_INLINE_SAVE_CHUNKS__.length > 0) {
        clone.querySelectorAll("script.p3d-boot-chunk").forEach((s) => s.remove());
        if (manifestScript && manifestScript.parentNode) {
          const srcBoot = window.__P3D_BOOT__ || {};
          const inlineBoot = { mode: "inline", chunks: [] };
          if (typeof srcBoot.exportId === "string" && srcBoot.exportId.length > 0) {
            inlineBoot.exportId = srcBoot.exportId;
          }
          if (typeof srcBoot.modelTitle === "string" && srcBoot.modelTitle.length > 0) {
            inlineBoot.modelTitle = srcBoot.modelTitle;
          }
          if (
            Array.isArray(srcBoot.worldOriginCad) &&
            srcBoot.worldOriginCad.length === 3 &&
            srcBoot.worldOriginCad.every((v) => typeof v === "number" && Number.isFinite(v))
          ) {
            inlineBoot.worldOriginCad = [
              srcBoot.worldOriginCad[0],
              srcBoot.worldOriginCad[1],
              srcBoot.worldOriginCad[2]
            ];
          }
          if (typeof srcBoot.sourceUnit === "string" && srcBoot.sourceUnit.trim().length > 0) {
            inlineBoot.sourceUnit = srcBoot.sourceUnit.trim();
          }
          manifestScript.id = "p3d-boot-manifest";
          manifestScript.textContent = `\nwindow.__P3D_BOOT__ = ${serializeJsonForScriptTag(inlineBoot)};\n`;
          let anchor = manifestScript;
          for (const b64 of window.__P3D_INLINE_SAVE_CHUNKS__) {
            const chunkScript = ownerDoc.createElement("script");
            chunkScript.className = "p3d-boot-chunk";
            chunkScript.textContent = `window.__P3D_BOOT__.chunks.push("${b64}");`;
            anchor.parentNode.insertBefore(chunkScript, anchor.nextSibling);
            anchor = chunkScript;
          }
        }
      }

      // Embed retained appended .p3dweb packages (within the safe ~30M-char / ~22 MB budget)
      const embeddedAppended = this._appendedPackages.filter((p) => p.embedded && p.b64);
      if (embeddedAppended.length > 0) {
        const existingChunks = clone.querySelectorAll("script.p3d-boot-chunk");
        let anchor = existingChunks.length > 0
          ? existingChunks[existingChunks.length - 1]
          : manifestScript;
        const reviewScript = clone.querySelector(`script#${EMBEDDED_REVIEW_SCRIPT_ID}`);
        const parentNode = (anchor && anchor.parentNode) || (reviewScript && reviewScript.parentNode) || clone.querySelector("body");
        if (parentNode) {
          for (const pkg of embeddedAppended) {
            const pkgScript = ownerDoc.createElement("script");
            pkgScript.className = "p3d-appended-pkg";
            const json = serializeJsonForScriptTag({ title: pkg.title, b64: pkg.b64 });
            pkgScript.textContent = `window.__P3D_APPENDED_BOOT__ = window.__P3D_APPENDED_BOOT__ || []; window.__P3D_APPENDED_BOOT__.push(${json});`;
            if (anchor && anchor.parentNode === parentNode) {
              parentNode.insertBefore(pkgScript, anchor.nextSibling);
              anchor = pkgScript;
            } else if (reviewScript && reviewScript.parentNode === parentNode) {
              parentNode.insertBefore(pkgScript, reviewScript);
            } else {
              parentNode.appendChild(pkgScript);
            }
          }
        }
      }

      this._writeEmbeddedReviewScript(clone, payload);
      return "<!DOCTYPE html>\n" + clone.outerHTML;
    }

    async _saveViaDesktopBridge(saveAs) {
      const nextTs = Math.max(
        Date.now(),
        (this._reviewUpdatedAt || 0) + 1,
        (this._loadedDiskReviewUpdatedAt || 0) + 1
      );
      const payload = this._buildReviewSessionPayload(nextTs);
      const pendingAppended = this._appendedPackages
        .filter((p) => p.pendingDesktopSave && p.b64)
        .map((p) => ({ title: p.title, b64: p.b64 }));

      let res = await this.desktopBridge.save({
        saveAs,
        forceOverwrite: false,
        payload,
        appendedPackages: pendingAppended
      });

      if (res && res.conflict && !res.cancelled && !res.ok) {
        if (res.conflictKind === "export-mismatch" || res.canForceOverwrite === false) {
          const msg = res.message || "Save blocked — file on disk belongs to a different Plant 3D export. Use Save As or Sync instead.";
          this._updateReviewSaveStatus(msg, "error");
          alert(msg);
          return;
        }
        const proceed = window.confirm(
          (res.message || "Conflict Warning: The model file on disk was updated more recently.") +
          "\n\nClick OK to overwrite anyway, or Cancel and click Sync first to load the latest changes."
        );
        if (!proceed) {
          this._updateReviewSaveStatus(
            "Save cancelled — newer changes exist on disk (click Sync first)",
            "error"
          );
          return;
        }
        res = await this.desktopBridge.save({
          saveAs,
          forceOverwrite: true,
          payload,
          appendedPackages: pendingAppended
        });
      }

      if (!res || res.cancelled) {
        if (res && res.message) {
          this._updateReviewSaveStatus(res.message, res.conflict ? "error" : "");
        }
        return;
      }

      if (!res.ok) {
        const errMsg = res.message || "Desktop Save failed.";
        this._updateReviewSaveStatus(errMsg, "error");
        alert(errMsg);
        return;
      }

      const finalTs = (typeof res.updatedAt === "number" && Number.isFinite(res.updatedAt) && res.updatedAt > 0)
        ? res.updatedAt
        : nextTs;
      this._reviewUpdatedAt = finalTs;
      payload.updatedAt = finalTs;
      this._writeEmbeddedReviewScript(document, payload);
      // DesktopSessionHost switches active open file on Save As too, so always advance disk timestamps
      this._loadedDiskReviewUpdatedAt = finalTs;
      this._lastDiskReviewUpdatedAt = finalTs;
      for (const p of this._appendedPackages) {
        if (p.pendingDesktopSave) p.pendingDesktopSave = false;
      }
      this._markReviewClean(payload);

      const savedName = res.savedName || (window.__P3D_BOOT__?.modelTitle || "model.p3dview");
      const timeStr = new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
      const countSuffix = `${this.reviewPins.length} pin(s), ${this.viewpoints.length} view(s)`;
      const verb = saveAs ? `Saved copy "${savedName}"` : `Saved directly to "${savedName}" at ${timeStr}`;
      this._updateReviewSaveStatus(res.message || `${verb} (${countSuffix})`, "saved");
    }

    async _handleDesktopHostCommand(cmd) {
      if (!this.desktopBridge || !this.desktopBridge.isActive()) return;
      if (!cmd || typeof cmd.action !== "string") return;
      if (cmd.action === "save") {
        await this._saveHtmlWithMarkups({ saveAs: false });
      } else if (cmd.action === "save-as") {
        await this._saveHtmlWithMarkups({ saveAs: true });
      } else if (cmd.action === "sync") {
        await this._syncFromDiskFile();
      } else if (cmd.action === "append-package") {
        await this._handleDesktopAppendPackageCmd(cmd);
      }
    }

    async _handleDesktopAppendPackageCmd(cmd) {
      const overlay = document.getElementById("loading-overlay");
      const txt = document.getElementById("progress-text");
      try {
        let delta = null;
        const cleanTitle = (cmd.title || "").trim() || undefined;
        if (typeof cmd.url === "string" && cmd.url.startsWith("https://p3d.local/")) {
          if (overlay) overlay.style.display = "flex";
          if (txt) txt.textContent = `Appending ${cleanTitle || "area package"}...`;
          const resp = await fetch(cmd.url, { cache: "no-store" });
          if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
          const ab = await resp.arrayBuffer();
          delta = await this.store.loadArrayBufferPackage(ab, cleanTitle);
        } else if (typeof cmd.index === "number" && this.desktopBridge) {
          if (overlay) overlay.style.display = "flex";
          if (txt) txt.textContent = `Appending ${cleanTitle || "area package"}...`;
          const { arrayBuffer, title } = await this.desktopBridge.fetchAppended(cmd.index);
          delta = await this.store.loadArrayBufferPackage(arrayBuffer, cleanTitle || title);
        } else if (typeof cmd.b64 === "string" && cmd.b64.length > 0) {
          if (overlay) overlay.style.display = "flex";
          if (txt) txt.textContent = `Appending ${cleanTitle || "area package"}...`;
          delta = await this.store.loadBase64Chunk(cmd.b64, cleanTitle);
          this._appendedPackages.push({
            title: cleanTitle || delta.model?.title || "Appended Area",
            b64: cmd.b64,
            charLen: cmd.b64.length,
            byteLength: Math.floor((cmd.b64.length * 3) / 4),
            embedded: true,
            pendingDesktopSave: !!cmd.markUnsaved
          });
        } else {
          document.getElementById("file-append-input")?.click();
          return;
        }
        if (delta) {
          this.sceneMgr.appendChunkDelta(delta, true);
          this.onModelDataUpdated(false);
          if (cmd.markUnsaved) this._setReviewDirty(true);
        }
      } catch (err) {
        alert("Failed to append .p3dweb package: " + (err?.message || err));
      } finally {
        if (overlay) overlay.style.display = "none";
      }
    }

    async _saveHtmlWithMarkups(opts = {}) {
      if (this._isSavingHtml) return;
      this._isSavingHtml = true;
      const saveAs = !!opts.saveAs;
      try {
        if (this._redlinePendingText) {
          this._commitRedlineInlineText();
        }

        if (this.desktopBridge && this.desktopBridge.isActive()) {
          await this._saveViaDesktopBridge(saveAs);
          return;
        }

        const isChunked = window.__P3D_BOOT__?.mode === "chunked";
        const inlineChunks = saveAs && isChunked &&
          Array.isArray(window.__P3D_INLINE_SAVE_CHUNKS__) &&
          window.__P3D_INLINE_SAVE_CHUNKS__.length > 0;
        const suggestedName = this._getSuggestedHtmlFilename({ saveAs, inlineChunks });
        const needsChunksFolder = this._requiresExternalChunksOnSave({ inlineChunks });

        const embeddedAppended = this._appendedPackages.filter((p) => p.embedded && p.b64);
        const omittedAppended = this._appendedPackages.filter((p) => !p.embedded);
        const embeddedNote = embeddedAppended.length > 0
          ? `, ${embeddedAppended.length} appended model(s) embedded`
          : "";
        const omittedNote = omittedAppended.length > 0
          ? ` — WARNING: ${omittedAppended.length} appended model(s) omitted (>22 MB limit)`
          : "";
        const countSuffix = `${this.reviewPins.length} pin(s), ${this.viewpoints.length} view(s)${embeddedNote}`;
        const folderNote = needsChunksFolder ? " — keep alongside chunks/ folder" : "";

        const warnIfOmitted = () => {
          if (omittedAppended.length > 0) {
            alert(
              `Saved HTML, but ${omittedAppended.length} appended .p3dweb model(s) exceeded the ~22 MB compressed embedded limit and could NOT be embedded:\n` +
              omittedAppended.map((p) => `• ${p.title}`).join("\n") +
              "\n\nRe-append those .p3dweb file(s) after reopening this HTML to restore their geometry and pins."
            );
          }
        };

        if (typeof window.showSaveFilePicker === "function") {
          let handle = !saveAs ? this._saveFileHandle : null;
          const fromIdb = !!handle && !!this._saveFileHandleFromIdb;
          let idbHandleRejected = false;
          let fallbackToDownload = false;

          if (handle) {
            try {
              if (typeof handle.queryPermission === "function") {
                let perm = await handle.queryPermission({ mode: "readwrite" });
                let promptedPermission = false;
                let elapsedMs = 0;
                if (perm !== "granted" && typeof handle.requestPermission === "function") {
                  promptedPermission = true;
                  const t0 = performance.now();
                  perm = await handle.requestPermission({ mode: "readwrite" });
                  elapsedMs = performance.now() - t0;
                }
                if (perm === "granted") {
                  this._saveFileHandleFromIdb = false;
                } else {
                  this._saveFileHandle = null;
                  this._saveFileHandleFromIdb = false;
                  handle = null;
                  void idbDeleteHandle(this._getFileHandleStorageKey());
                  // If an IDB-restored handle was silently rejected without prompting (<150ms), fall through to picker
                  if (fromIdb && elapsedMs < 150) {
                    idbHandleRejected = true;
                  } else if (promptedPermission) {
                    this._updateReviewSaveStatus("Save cancelled — write permission was not granted", "error");
                    return;
                  }
                }
              } else {
                this._saveFileHandleFromIdb = false;
              }
            } catch {
              this._saveFileHandle = null;
              this._saveFileHandleFromIdb = false;
              handle = null;
              if (fromIdb) {
                idbHandleRejected = true;
                void idbDeleteHandle(this._getFileHandleStorageKey());
              }
            }
          }

          if (!handle) {
            const pickerBaseOpts = {
              suggestedName,
              types: [
                {
                  description: "HTML 3D Viewer",
                  accept: { "text/html": [".html", ".htm"] }
                }
              ]
            };
            try {
              // Prompt picker immediately inside user gesture before cloning DOM
              try {
                handle = await window.showSaveFilePicker({ id: this._getSavePickerId(), ...pickerBaseOpts });
              } catch (idErr) {
                if (idErr && idErr.name === "TypeError") {
                  handle = await window.showSaveFilePicker(pickerBaseOpts);
                } else {
                  throw idErr;
                }
              }
            } catch (pickErr) {
              if (pickErr && pickErr.name === "AbortError") {
                return;
              }
              if (pickErr && pickErr.name === "SecurityError" && idbHandleRejected) {
                this._updateReviewSaveStatus("Click Save (Ctrl+S) once more to link this HTML file", "unsaved");
                return;
              }
              if (pickErr && (pickErr.name === "SecurityError" || pickErr.name === "NotSupportedError")) {
                fallbackToDownload = true;
              } else {
                const msg = `Save failed: ${pickErr?.message || pickErr}`;
                this._updateReviewSaveStatus(msg, "error");
                alert(msg);
                return;
              }
            }
          }

          if (handle && !fallbackToDownload) {
            try {
              if (!saveAs) {
                const okToOverwrite = await this._verifyTargetHandleMatchesExport(handle);
                if (!okToOverwrite) {
                  if (handle === this._saveFileHandle && this._lastVerifyCancelReason !== "conflict") {
                    this._saveFileHandle = null;
                    this._saveFileHandleFromIdb = false;
                    void idbDeleteHandle(this._getFileHandleStorageKey());
                  }
                  return;
                }
              }

              const minDiskTs = !saveAs ? (this._lastDiskReviewUpdatedAt || 0) : 0;
              const nextTs = Math.max(Date.now(), (this._reviewUpdatedAt || 0) + 1, minDiskTs + 1);
              const payload = this._buildReviewSessionPayload(nextTs);
              const htmlString = this._buildCleanSaveableHtml(payload, { inlineChunks });

              const writable = await handle.createWritable();
              try {
                await writable.write(htmlString);
                await writable.close();
              } catch (writeErr) {
                try { await writable.abort(); } catch { /* ignore */ }
                throw writeErr;
              }

              this._reviewUpdatedAt = nextTs;
              this._writeEmbeddedReviewScript(document, payload);
              if (!saveAs) {
                this._loadedDiskReviewUpdatedAt = nextTs;
                this._lastDiskReviewUpdatedAt = nextTs;
                this._saveFileHandle = handle;
                this._saveFileHandleFromIdb = false;
                // shortcut: IndexedDB handle cloning can fail on opaque file:// origins in some browsers; best-effort only
                void idbSaveHandle(this._getFileHandleStorageKey(), handle);
              }
              this._markReviewClean(payload);

              const savedName = handle.name || suggestedName;
              const timeStr = new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
              const verb = saveAs ? `Saved copy "${savedName}"` : `Saved directly to "${savedName}" at ${timeStr}`;
              this._updateReviewSaveStatus(`${verb} (${countSuffix})${folderNote}${omittedNote}`, "saved");
              warnIfOmitted();
              return;
            } catch (ioErr) {
              if (ioErr && ioErr.name === "AbortError") {
                return;
              }
              if (!saveAs && handle === this._saveFileHandle &&
                  ioErr && (ioErr.name === "NotAllowedError" || ioErr.name === "NotFoundError")) {
                this._saveFileHandle = null;
                this._saveFileHandleFromIdb = false;
                void idbDeleteHandle(this._getFileHandleStorageKey());
              }
              const msg = `Failed to write "${handle.name || suggestedName}": ${ioErr?.message || ioErr}`;
              this._updateReviewSaveStatus(msg, "error");
              alert(msg);
              return;
            }
          }
        }

        // Fallback download only when browser does not support File System Access API;
        // inline small ChunkedFolder models so the downloaded copy opens standalone from Downloads
        const dlInlineChunks = isChunked &&
          Array.isArray(window.__P3D_INLINE_SAVE_CHUNKS__) &&
          window.__P3D_INLINE_SAVE_CHUNKS__.length > 0;
        const dlSuggestedName = this._getSuggestedHtmlFilename({ saveAs: true, inlineChunks: dlInlineChunks });
        const dlNeedsChunksFolder = this._requiresExternalChunksOnSave({ inlineChunks: dlInlineChunks });
        const dlFolderNote = dlNeedsChunksFolder ? " — keep alongside chunks/ folder" : "";

        const nextTs = Math.max(Date.now(), (this._reviewUpdatedAt || 0) + 1);
        const payload = this._buildReviewSessionPayload(nextTs);
        const htmlString = this._buildCleanSaveableHtml(payload, { inlineChunks: dlInlineChunks });
        const blob = new Blob([htmlString], { type: "text/html;charset=utf-8" });
        const url = URL.createObjectURL(blob);
        const a = document.createElement("a");
        a.href = url;
        a.download = dlSuggestedName;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 60000);

        this._reviewUpdatedAt = nextTs;
        this._writeEmbeddedReviewScript(document, payload);
        this._markReviewClean(payload);
        this._updateReviewSaveStatus(
          `Downloaded "${dlSuggestedName}" (${countSuffix}) — browser does not support in-place Save${dlFolderNote}${omittedNote}`,
          "saved"
        );
        warnIfOmitted();
      } finally {
        this._isSavingHtml = false;
      }
    }

    _normalizeImportedRedlineList(rawList) {
      if (!Array.isArray(rawList)) return [];
      const out = [];
      for (const s of rawList) {
        if (!s || typeof s !== "object") continue;
        const copy = { ...s };
        if (typeof copy.id === "number" && Number.isFinite(copy.id) && copy.id >= 1) {
          this._nextRedlineShapeId = Math.max(this._nextRedlineShapeId, Math.floor(copy.id) + 1);
        } else {
          copy.id = this._nextRedlineShapeId++;
        }
        out.push(copy);
      }
      return out;
    }

    importReviewSessionData(data, opts = {}) {
      if (!data || typeof data !== "object") return;
      if (this._redlinePendingText) this._cancelRedlineInlineText();
      this._editingPinId = null;
      if (Array.isArray(data.viewpoints)) {
        this.viewpoints = data.viewpoints
          .filter((vp) => vp && typeof vp === "object")
          .map((vp, idx) => ({
            ...vp,
            id: vp.id || (Date.now() + idx),
            colorMode: ALLOWED_COLOR_MODES.has(vp.colorMode) ? vp.colorMode : null,
            redlines: this._normalizeImportedRedlineList(vp.redlines)
          }));
        this._renderViewpointsList();
      }
      if (Array.isArray(data.reviewPins)) {
        for (const p of this.reviewPins) p.markerEl?.remove();
        this.reviewPins = [];
        for (const rawPin of data.reviewPins) {
          if (!rawPin || typeof rawPin !== "object") continue;
          this._restoreReviewPin({
            ...rawPin,
            redlines: this._normalizeImportedRedlineList(rawPin.redlines)
          });
        }
        this._renderPinsList();
      }

      if (opts.preserveCamera) {
        // Keep user's current 3D view on Sync while refreshing active redline overlay if owner still exists
        const existingOwner = this._getActiveRedlineOwnerObject();
        if (!existingOwner) {
          this.activeRedlineOwner = null;
          this.redlineOverlayVisible = false;
        }
        this._syncRedlineHeaderBadge();
        this._renderRedlineCanvas();
        this._update3DOverlayPositions();
        this.sceneMgr.requestRender();
      } else {
        // Automatically activate the first imported viewpoint or pin that contains Redline markups
        const pinWithRl = this.reviewPins.find((p) => Array.isArray(p.redlines) && p.redlines.length > 0);
        const vpWithRl = this.viewpoints.find((v) => Array.isArray(v.redlines) && v.redlines.length > 0);
        if (pinWithRl) {
          this.activateReviewPin(pinWithRl.id);
        } else if (vpWithRl) {
          this.activateViewpoint(vpWithRl.id);
        } else {
          this.activeRedlineOwner = null;
          this.redlineOverlayVisible = false;
          this._syncRedlineHeaderBadge();
          this._renderRedlineCanvas();
        }
      }

      if (opts.persist !== false) {
        this._persistReviewSession();
      } else {
        if (opts.syncDom !== false) {
          const ts = (typeof opts.updatedAt === "number" && Number.isFinite(opts.updatedAt))
            ? opts.updatedAt
            : (this._reviewUpdatedAt || Date.now());
          this._writeEmbeddedReviewScript(document, this._buildReviewSessionPayload(ts));
        }
        this._updateReviewTabBadge();
      }
    }

    activateViewpoint(vpId) {
      const vp = this.viewpoints.find((v) => v.id === vpId);
      if (!vp) return;
      if (this._redlinePendingText) this._commitRedlineInlineText();
      this.activeRedlineOwner = { kind: "viewpoint", id: vp.id };
      this.redlineOverlayVisible = true;
      this.cameraCtrl.restoreCameraState(vp.camera);
      if (vp.colorMode && ALLOWED_COLOR_MODES.has(vp.colorMode)) {
        this.sceneMgr.applyColorMode(vp.colorMode);
        const sel = document.getElementById("select-color-by");
        if (sel) sel.value = this.sceneMgr.colorMode;
        this._updateColorLegend();
      }
      if (vp.sectionState) {
        this.sceneMgr.restoreSectionStateSnapshot(vp.sectionState);
        this._syncSectionUIFromScene(false);
      } else if (vp.sectionBoxMin && vp.sectionBoxMax) {
        this.sceneMgr.sectionMode = "box";
        this.sceneMgr.sectionEnabled = !!vp.sectionBoxEnabled;
        this.sceneMgr.setSectionBoxFromMinMax(
          new THREE.Vector3(...vp.sectionBoxMin),
          new THREE.Vector3(...vp.sectionBoxMax),
          true
        );
        this.sceneMgr.updateClippingPlanes();
        this._syncSectionUIFromScene(false);
      }
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
    }

    activateReviewPin(pinId) {
      const pinObj = this.reviewPins.find((p) => p.id === pinId);
      if (!pinObj) return;
      if (this._redlinePendingText) this._commitRedlineInlineText();
      this.activeRedlineOwner = { kind: "pin", id: pinObj.id };
      this.redlineOverlayVisible = true;
      if (pinObj.cameraState) {
        this.cameraCtrl.restoreCameraState(pinObj.cameraState);
      }
      if (pinObj.colorMode && ALLOWED_COLOR_MODES.has(pinObj.colorMode)) {
        this.sceneMgr.applyColorMode(pinObj.colorMode);
        const sel = document.getElementById("select-color-by");
        if (sel) sel.value = this.sceneMgr.colorMode;
        this._updateColorLegend();
      }
      if (pinObj.sectionState) {
        this.sceneMgr.restoreSectionStateSnapshot(pinObj.sectionState);
        this._syncSectionUIFromScene(false);
      }
      if (pinObj.compId > 0 && pinObj.compId < this.store.components.length) {
        this.sceneMgr.setSelection([pinObj.compId]);
        this._refreshInspector();
        this._refreshQuickBom();
      }
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
    }

    _renderViewpointsList() {
      const container = document.getElementById("viewpoints-list");
      if (!container) return;
      container.innerHTML = "";

      for (let i = 0; i < this.viewpoints.length; i++) {
        const vp = this.viewpoints[i];
        const isActive =
          this.activeRedlineOwner &&
          this.activeRedlineOwner.kind === "viewpoint" &&
          this.activeRedlineOwner.id === vp.id;
        const rlCount = Array.isArray(vp.redlines) ? vp.redlines.length : 0;
        const rlBadge = rlCount > 0 ? `<span class="redline-count-pill" title="${rlCount} Redline markup(s)">✎ ${rlCount}</span>` : "";

        const row = document.createElement("div");
        row.className = "tree-row" + (isActive ? " active-redline-owner" : "");
        row.innerHTML = `
          <span class="tree-label" style="display:flex;align-items:center;gap:5px;">
            <span>📷 <strong>${this._escapeHtml(vp.name)}</strong></span>
            ${rlBadge}
          </span>
          <span class="tree-actions">
            <button class="btn btn-sm" data-act="go">View</button>
            <button class="btn btn-sm btn-danger" data-act="del">✕</button>
          </span>
        `;
        row.querySelector(".tree-label")?.addEventListener("click", () => {
          this.activateViewpoint(vp.id);
        });
        row.querySelector('[data-act="go"]').addEventListener("click", (e) => {
          e.stopPropagation();
          this.activateViewpoint(vp.id);
          e.currentTarget.blur();
        });
        const delBtn = row.querySelector('[data-act="del"]');
        if (delBtn) {
          delBtn.addEventListener("click", (e) => {
            e.stopPropagation();
            if (isActive) {
              this.activeRedlineOwner = null;
              this.redlineOverlayVisible = false;
            }
            this.viewpoints.splice(i, 1);
            this._renderViewpointsList();
            this._syncRedlineHeaderBadge();
            this._renderRedlineCanvas();
            this._persistReviewSession();
            e.currentTarget.blur();
          });
        }
        container.appendChild(row);
      }
    }

    _getCompCadHandle(comp) {
      if (!comp || typeof comp.getProperties !== "function") return "";
      let raw = "";
      try {
        raw = comp.getProperties()?.Handle;
      } catch {
        raw = "";
      }
      if (typeof raw === "string") return raw.trim();
      return raw != null ? String(raw).trim() : "";
    }

    _ensureHandleLookupCache() {
      const comps = Array.isArray(this.store?.components) ? this.store.components : [];
      const compCount = comps.length;
      if (this._handleLookupCache && this._handleLookupCache.compCount === compCount) {
        return this._handleLookupCache;
      }

      const byModelAndHandle = new Map();
      const byUniqueHandle = new Map();
      const sourceModels = new Set();

      for (let i = 1; i < compCount; i++) {
        const comp = comps[i];
        if (!comp) continue;
        const src = typeof comp.sourceModel === "string" ? comp.sourceModel : "";
        if (src) sourceModels.add(src);

        const handle = this._getCompCadHandle(comp);
        if (!handle) continue;

        const cid = (Number.isInteger(comp.compId) && comp.compId > 0) ? comp.compId : i;
        const compositeKey = `${src}\0${handle}`;
        if (!byModelAndHandle.has(compositeKey)) {
          byModelAndHandle.set(compositeKey, cid);
        }

        if (!byUniqueHandle.has(handle)) {
          byUniqueHandle.set(handle, cid);
        } else if (byUniqueHandle.get(handle) !== cid) {
          byUniqueHandle.set(handle, 0);
        }
      }

      this._handleLookupCache = { compCount, byModelAndHandle, byUniqueHandle, sourceModels };
      return this._handleLookupCache;
    }

    _resolveCompIdByHandle(sourceModel, cadHandle) {
      const handle = typeof cadHandle === "string"
        ? cadHandle.trim()
        : (cadHandle != null ? String(cadHandle).trim() : "");
      if (!handle) return 0;

      const cache = this._ensureHandleLookupCache();
      const src = typeof sourceModel === "string" ? sourceModel : "";

      const exactHit = cache.byModelAndHandle.get(`${src}\0${handle}`);
      if (exactHit > 0) return exactHit;

      // Fallback to unique handle across models only when sourceModel is unspecified or no longer loaded (e.g., renamed DWG)
      if (!src || !cache.sourceModels.has(src)) {
        const uniqueHit = cache.byUniqueHandle.get(handle);
        if (uniqueHit > 0) return uniqueHit;
      }

      return 0;
    }

    _createReviewPinAt(hit, customDefaults) {
      const titleInput = document.getElementById("pin-title-input");
      const sevSelect = document.getElementById("pin-severity-select");
      const authorInput = document.getElementById("pin-author-input");
      const noteInput = document.getElementById("pin-note-input");

      const comp = hit && hit.compId > 0 ? this.store.components[hit.compId] : null;
      const cadHandle = this._getCompCadHandle(comp);
      const sourceModel = typeof comp?.sourceModel === "string" ? comp.sourceModel : "";
      const nextId = this.reviewPins.reduce((maxId, p) => Math.max(maxId, p.id || 0), 0) + 1;
      const defTitle = (customDefaults && customDefaults.title)
        ? customDefaults.title
        : (comp ? `${comp.partType} (${comp.lineNumber})` : `Issue #${nextId}`);
      const title = (titleInput?.value || "").trim() || defTitle;
      const severity = sevSelect?.value || "Warning";
      const author = (authorInput?.value || "").trim() || "Reviewer";
      const defNote = (customDefaults && customDefaults.note) ? customDefaults.note : "Verify routing / clearance";
      const note = (noteInput?.value || "").trim() || defNote;

      const ptGl = (hit && hit.pointGl) ? hit.pointGl : this.cameraCtrl.target.clone();
      const pinObj = this._restoreReviewPin({
        id: nextId,
        title,
        severity,
        status: normalizePinStatus(customDefaults && customDefaults.status),
        author,
        note,
        compId: (hit && hit.compId) || 0,
        cadHandle,
        sourceModel,
        pointGl: [ptGl.x, ptGl.y, ptGl.z],
        cameraState: this.cameraCtrl.getCameraState(),
        colorMode: this.sceneMgr.colorMode,
        sectionState: this.sceneMgr.getSectionStateSnapshot(),
        redlines: []
      });

      this.activeRedlineOwner = { kind: "pin", id: pinObj.id };
      this.redlineOverlayVisible = true;

      if (titleInput) titleInput.value = "";
      if (noteInput) noteInput.value = "";
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._update3DOverlayPositions();
      this._persistReviewSession();
      return pinObj;
    }

    _isPinHiddenIn3D(pinObj) {
      if (!pinObj) return true;
      return pinObj.status === "resolved" && !!this._hideResolvedPinsIn3D;
    }

    _syncPinMarkerVisual(pinObj) {
      if (!pinObj || !pinObj.markerEl) return;
      const safeSevClass = ALLOWED_PIN_SEVERITIES.has(pinObj.severity) ? pinObj.severity : "Info";
      const isResolved = pinObj.status === "resolved";
      const rlCount = Array.isArray(pinObj.redlines) ? pinObj.redlines.length : 0;
      pinObj.markerEl.className = `pin-marker-3d severity-${safeSevClass}${isResolved ? " resolved" : ""}`;
      pinObj.markerEl.textContent = `#${pinObj.id}${isResolved ? " ✓" : ""}${rlCount > 0 ? " ✎" : ""}`;
      const statusLabel = isResolved ? "Resolved" : "Open";
      pinObj.markerEl.title = `${pinObj.title || `Issue #${pinObj.id}`} (${pinObj.severity || "Info"} • ${statusLabel}): ${pinObj.note || ""}`;
      if (this._isPinHiddenIn3D(pinObj)) {
        pinObj.markerEl.style.display = "none";
      }
    }

    _restoreReviewPin(raw) {
      const overlay = document.getElementById("overlay-container");
      const markerEl = document.createElement("div");
      const rlList = Array.isArray(raw.redlines) ? raw.redlines : [];
      const fallbackId = this.reviewPins.reduce((maxId, p) => Math.max(maxId, p.id || 0), 0) + 1;
      const candidateId = (typeof raw.id === "number" && Number.isFinite(raw.id) && raw.id >= 1)
        ? Math.floor(raw.id)
        : fallbackId;
      const pinId = this.reviewPins.some((p) => p.id === candidateId) ? fallbackId : candidateId;

      const ptArr = (Array.isArray(raw.pointGl) && raw.pointGl.length === 3 &&
        raw.pointGl.every((v) => Number.isFinite(Number(v))))
        ? raw.pointGl.map(Number)
        : [0, 0, 0];
      const rawCompId = (Number.isInteger(Number(raw.compId)) && Number(raw.compId) > 0)
        ? Math.floor(Number(raw.compId))
        : 0;
      const cadHandle = typeof raw.cadHandle === "string" ? raw.cadHandle.trim() : "";
      const sourceModel = typeof raw.sourceModel === "string" ? raw.sourceModel : "";
      let safeCompId = rawCompId;
      if (cadHandle) {
        const resolved = this._resolveCompIdByHandle(sourceModel, cadHandle);
        if (resolved > 0 && rawCompId > 0 && rawCompId < this.store.components.length) {
          const existingComp = this.store.components[rawCompId];
          const existingHandle = this._getCompCadHandle(existingComp);
          const existingSrc = typeof existingComp?.sourceModel === "string" ? existingComp.sourceModel : "";
          safeCompId = (existingHandle === cadHandle && (!sourceModel || existingSrc === sourceModel))
            ? rawCompId
            : resolved;
        } else {
          safeCompId = resolved;
        }
      }
      const pinObj = {
        id: pinId,
        title: raw.title || `Issue #${pinId}`,
        severity: raw.severity || "Info",
        status: normalizePinStatus(raw.status),
        author: raw.author || "Reviewer",
        note: raw.note || "",
        compId: safeCompId,
        cadHandle,
        sourceModel,
        pointGl: new THREE.Vector3(ptArr[0], ptArr[1], ptArr[2]),
        cameraState: raw.cameraState,
        colorMode: ALLOWED_COLOR_MODES.has(raw.colorMode) ? raw.colorMode : null,
        sectionState: raw.sectionState || null,
        redlines: rlList,
        markerEl
      };

      this._syncPinMarkerVisual(pinObj);

      markerEl.addEventListener("click", (e) => {
        e.stopPropagation();
        this._openRightTab("tab-viewpoints");
        this.activateReviewPin(pinObj.id);
        document.querySelector(`#pins-list [data-pin-id="${pinObj.id}"]`)?.scrollIntoView({ block: "nearest" });
      });

      overlay?.appendChild(markerEl);
      this.reviewPins.push(pinObj);
      this._update3DOverlayPositions();
      return pinObj;
    }

    _renderPinsList() {
      const container = document.getElementById("pins-list");
      const summaryEl = document.getElementById("pins-filter-summary");
      if (!container) return;
      container.innerHTML = "";

      const totalCount = this.reviewPins.length;
      let openCount = 0;
      let resolvedCount = 0;
      for (const p of this.reviewPins) {
        p.status = normalizePinStatus(p.status);
        if (p.status === "resolved") resolvedCount++;
        else openCount++;
        this._syncPinMarkerVisual(p);
      }

      const sevFilter = this._pinFilterSeverity || "all";
      const statusFilter = this._pinFilterStatus || "all";
      const query = this._pinFilterSearch || "";

      const filteredPins = this.reviewPins.filter((p) => {
        if (sevFilter !== "all" && p.severity !== sevFilter) return false;
        if (statusFilter !== "all" && p.status !== statusFilter) return false;
        if (query) {
          const hitTitle = (p.title || "").toLowerCase().includes(query);
          const hitNote = (p.note || "").toLowerCase().includes(query);
          const hitAuthor = (p.author || "").toLowerCase().includes(query);
          const hitId = `#${p.id}`.toLowerCase().includes(query);
          if (!hitTitle && !hitNote && !hitAuthor && !hitId) return false;
        }
        return true;
      });

      if (this._editingPinId !== null && !filteredPins.some((p) => p.id === this._editingPinId)) {
        this._editingPinId = null;
      }

      if (summaryEl) {
        if (totalCount === 0) {
          summaryEl.textContent = "No pins yet";
        } else if (filteredPins.length === 0) {
          summaryEl.textContent = "No matching pins";
        } else {
          summaryEl.textContent = `Showing ${filteredPins.length} / ${totalCount} • ${openCount} Open, ${resolvedCount} Resolved`;
        }
      }

      for (const p of filteredPins) {
        const isActive =
          this.activeRedlineOwner &&
          this.activeRedlineOwner.kind === "pin" &&
          this.activeRedlineOwner.id === p.id;
        const isResolved = p.status === "resolved";
        const isEditing = this._editingPinId === p.id;
        const rlCount = Array.isArray(p.redlines) ? p.redlines.length : 0;
        const rlBadge = rlCount > 0 ? `<span class="redline-count-pill" title="${rlCount} Redline markup(s)">✎ ${rlCount}</span>` : "";

        const card = document.createElement("div");
        card.className = "info-card" + (isActive ? " active-redline-owner" : "") + (isResolved ? " pin-card-resolved" : "");
        card.dataset.pinId = String(p.id);
        card.dataset.pinStatus = isResolved ? "resolved" : "open";

        if (isEditing) {
          card.style.cursor = "default";
          card.innerHTML = `
            <div class="info-card-title">
              <span class="pin-card-heading">
                <strong>Edit Pin #${p.id}</strong>
                ${rlBadge}
              </span>
            </div>
            <div class="pin-edit-form">
              <label class="pin-edit-field">
                <span class="pin-edit-label">Title</span>
                <input type="text" class="input-ctrl" data-edit-field="title" placeholder="Issue title..." />
              </label>
              <div class="pin-edit-row">
                <label class="pin-edit-field">
                  <span class="pin-edit-label">Severity</span>
                  <select class="select-ctrl" data-edit-field="severity">
                    <option value="Info">Info</option>
                    <option value="Warning">Warning</option>
                    <option value="Clash">Clash</option>
                  </select>
                </label>
                <label class="pin-edit-field">
                  <span class="pin-edit-label">Status</span>
                  <select class="select-ctrl" data-edit-field="status">
                    <option value="open">Open</option>
                    <option value="resolved">Resolved</option>
                  </select>
                </label>
              </div>
              <label class="pin-edit-field">
                <span class="pin-edit-label">Author</span>
                <input type="text" class="input-ctrl" data-edit-field="author" placeholder="Author" />
              </label>
              <label class="pin-edit-field">
                <span class="pin-edit-label">Note</span>
                <textarea class="input-ctrl pin-edit-note" data-edit-field="note" rows="3" placeholder="Comment / action required..."></textarea>
              </label>
              <div class="pin-edit-actions">
                <span class="pin-edit-hint">Ctrl+Enter save • Esc cancel</span>
                <span class="pin-edit-buttons">
                  <button type="button" class="btn btn-sm btn-primary" data-act="save-edit">Save</button>
                  <button type="button" class="btn btn-sm" data-act="cancel-edit">Cancel</button>
                </span>
              </div>
            </div>
          `;

          const formEl = card.querySelector(".pin-edit-form");
          const titleEl = card.querySelector('[data-edit-field="title"]');
          const sevEl = card.querySelector('[data-edit-field="severity"]');
          const statusEl = card.querySelector('[data-edit-field="status"]');
          const authorEl = card.querySelector('[data-edit-field="author"]');
          const noteEl = card.querySelector('[data-edit-field="note"]');

          if (titleEl) titleEl.value = p.title || "";
          if (sevEl) sevEl.value = ALLOWED_PIN_SEVERITIES.has(p.severity) ? p.severity : "Info";
          if (statusEl) statusEl.value = isResolved ? "resolved" : "open";
          if (authorEl) authorEl.value = p.author || "";
          if (noteEl) noteEl.value = p.note || "";

          const commitEdit = () => {
            const nextTitle = (titleEl?.value || "").trim() || `Issue #${p.id}`;
            const nextSev = ALLOWED_PIN_SEVERITIES.has(sevEl?.value) ? sevEl.value : "Info";
            const nextStatus = normalizePinStatus(statusEl?.value);
            const nextAuthor = (authorEl?.value || "").trim() || "Reviewer";
            const nextNote = (noteEl?.value ?? "").trim();

            p.title = nextTitle;
            p.severity = nextSev;
            p.status = nextStatus;
            p.author = nextAuthor;
            p.note = nextNote;

            this._syncPinMarkerVisual(p);
            this._editingPinId = null;
            this._renderPinsList();
            this._syncRedlineHeaderBadge();
            this._update3DOverlayPositions();
            this._persistReviewSession();
          };

          const cancelEdit = () => {
            this._editingPinId = null;
            this._renderPinsList();
          };

          card.addEventListener("click", (e) => e.stopPropagation());
          formEl?.addEventListener("click", (e) => e.stopPropagation());
          formEl?.addEventListener("keydown", (e) => {
            if (e.key === "Escape") {
              e.preventDefault();
              e.stopPropagation();
              cancelEdit();
            } else if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) {
              e.preventDefault();
              e.stopPropagation();
              commitEdit();
            }
          });
          card.querySelector('[data-act="save-edit"]')?.addEventListener("click", (e) => {
            e.stopPropagation();
            commitEdit();
          });
          card.querySelector('[data-act="cancel-edit"]')?.addEventListener("click", (e) => {
            e.stopPropagation();
            cancelEdit();
          });

          container.appendChild(card);
          continue;
        }

        const statusBadge = `<span class="pin-status-badge ${isResolved ? "status-resolved" : "status-open"}">${isResolved ? "✓ Resolved" : "Open"}</span>`;
        card.style.cursor = "pointer";
        card.innerHTML = `
          <div class="info-card-title">
            <span class="pin-card-heading">
              <strong class="pin-card-title-text">#${p.id} ${this._escapeHtml(p.title)}</strong>
              <small>[${this._escapeHtml(p.severity)}]</small>
              ${statusBadge}
              ${rlBadge}
            </span>
          </div>
          <div class="pin-card-note">${this._escapeHtml(p.note)}</div>
          <div class="pin-card-meta">By ${this._escapeHtml(p.author)}${p.compId > 0 ? " • Comp #" + p.compId : ""}</div>
          <div class="pin-card-actions">
            <button type="button" class="btn btn-sm" data-act="toggle-status" title="${isResolved ? "Reopen this issue" : "Mark this issue as resolved"}">${isResolved ? "Reopen" : "Resolve"}</button>
            <button type="button" class="btn btn-sm" data-act="edit" title="Edit pin details in-place">Edit</button>
            <button type="button" class="btn btn-sm" data-act="focus" title="Focus 3D view on this pin">Focus</button>
            <button type="button" class="btn btn-sm btn-danger" data-act="del" title="Delete pin">✕</button>
          </div>
        `;
        card.addEventListener("click", () => {
          this.activateReviewPin(p.id);
        });
        card.querySelector('[data-act="toggle-status"]')?.addEventListener("click", (e) => {
          e.stopPropagation();
          p.status = p.status === "resolved" ? "open" : "resolved";
          this._syncPinMarkerVisual(p);
          this._renderPinsList();
          this._update3DOverlayPositions();
          this._persistReviewSession();
          e.currentTarget.blur();
        });
        card.querySelector('[data-act="edit"]')?.addEventListener("click", (e) => {
          e.stopPropagation();
          this._editingPinId = p.id;
          this._renderPinsList();
          const titleField = container.querySelector(`[data-pin-id="${p.id}"] [data-edit-field="title"]`);
          if (titleField) {
            titleField.focus();
            titleField.select?.();
          }
        });
        card.querySelector('[data-act="focus"]')?.addEventListener("click", (e) => {
          e.stopPropagation();
          this.activateReviewPin(p.id);
          e.currentTarget.blur();
        });
        const delBtn = card.querySelector('[data-act="del"]');
        if (delBtn) {
          delBtn.addEventListener("click", (e) => {
            e.stopPropagation();
            if (this._editingPinId === p.id) {
              this._editingPinId = null;
            }
            if (isActive) {
              this.activeRedlineOwner = null;
              this.redlineOverlayVisible = false;
            }
            p.markerEl?.remove();
            const removeIdx = this.reviewPins.indexOf(p);
            if (removeIdx >= 0) this.reviewPins.splice(removeIdx, 1);
            this._renderPinsList();
            this._syncRedlineHeaderBadge();
            this._renderRedlineCanvas();
            this._persistReviewSession();
            e.currentTarget.blur();
          });
        }
        container.appendChild(card);
      }
    }

    /* ==================== NAVISWORKS 2D REDLINE MARKUP ENGINE ==================== */

    _escapeHtml(str) {
      return String(str ?? "")
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;")
        .replace(/"/g, "&quot;")
        .replace(/'/g, "&#39;");
    }

    _getActiveRedlineOwnerObject() {
      if (!this.activeRedlineOwner) return null;
      if (this.activeRedlineOwner.kind === "pin") {
        return this.reviewPins.find((p) => p.id === this.activeRedlineOwner.id) || null;
      }
      if (this.activeRedlineOwner.kind === "viewpoint") {
        return this.viewpoints.find((v) => v.id === this.activeRedlineOwner.id) || null;
      }
      return null;
    }

    _getOwnerCameraState(owner) {
      if (!owner) return null;
      return owner.cameraState || owner.camera || null;
    }

    _settleCameraTransitionIfActive() {
      if (!this.cameraCtrl || !this.cameraCtrl._anim) return;
      const anim = this.cameraCtrl._anim;
      this.cameraCtrl._anim = null;
      this.cameraCtrl.camera.position.copy(anim.endPos);
      this.cameraCtrl.target.copy(anim.endTarget);
      if (Number.isFinite(anim.endOrthoHalfHeight) && anim.endOrthoHalfHeight > 0 && this.sceneMgr.projectionMode === "orthographic") {
        this.sceneMgr.orthoHalfHeight = anim.endOrthoHalfHeight;
        if (typeof this.sceneMgr.updateOrthoFrustum === "function") {
          this.sceneMgr.updateOrthoFrustum(anim.endOrthoHalfHeight);
        }
      }
      this.cameraCtrl._syncSphericalFromCamera();
      this.cameraCtrl._applyOrbitToCamera();
      this.cameraCtrl._syncWalkFromCamera();
    }

    _isCameraMatchingState(camState) {
      if (!camState || !Array.isArray(camState.position) || !Array.isArray(camState.target)) return false;
      const expectedProj = camState.projection === "orthographic" ? "orthographic" : "perspective";
      const currentProj = this.sceneMgr.projectionMode === "orthographic" ? "orthographic" : "perspective";
      if (expectedProj !== currentProj) return false;
      if (expectedProj === "orthographic" && Number.isFinite(Number(camState.orthoHalfHeight)) && Number(camState.orthoHalfHeight) > 0) {
        const expH = Number(camState.orthoHalfHeight);
        const curH = Number(this.sceneMgr.orthoHalfHeight) || 0;
        const tol = Math.max(0.05, expH * 0.02);
        if (Math.abs(curH - expH) > tol) {
          const animEndH = this.cameraCtrl._anim?.endOrthoHalfHeight;
          if (!Number.isFinite(animEndH) || Math.abs(animEndH - expH) > tol) {
            return false;
          }
        }
      }
      const checkPair = (posVec, tgtVec) => {
        const dx = posVec.x - camState.position[0];
        const dy = posVec.y - camState.position[1];
        const dz = posVec.z - camState.position[2];
        const tx = tgtVec.x - camState.target[0];
        const ty = tgtVec.y - camState.target[1];
        const tz = tgtVec.z - camState.target[2];
        const dist = Math.max(1.0, posVec.distanceTo(tgtVec));
        const tolSq = Math.max(0.0025, (dist * 0.015) * (dist * 0.015));
        return (dx * dx + dy * dy + dz * dz) <= tolSq && (tx * tx + ty * ty + tz * tz) <= tolSq;
      };
      if (checkPair(this.cameraCtrl.camera.position, this.cameraCtrl.target)) return true;
      if (this.cameraCtrl._anim && checkPair(this.cameraCtrl._anim.endPos, this.cameraCtrl._anim.endTarget)) return true;
      return false;
    }

    _onUserCameraMovedAwayFromRedline() {
      if (this._redlinePendingText) {
        this._commitRedlineInlineText();
      }
      if (this.redlineOverlayVisible) {
        this.redlineOverlayVisible = false;
        this._syncRedlineHeaderBadge();
        this._renderRedlineCanvas();
      }
    }

    _syncExistingRedlineOwnerForCurrentView() {
      this._settleCameraTransitionIfActive();
      const owner = this._getActiveRedlineOwnerObject();
      if (owner && this._isCameraMatchingState(this._getOwnerCameraState(owner))) {
        if (!Array.isArray(owner.redlines)) owner.redlines = [];
        this.redlineOverlayVisible = true;
        this._syncRedlineHeaderBadge();
        return owner;
      }

      for (const p of this.reviewPins) {
        if (this._isCameraMatchingState(p.cameraState)) {
          this.activeRedlineOwner = { kind: "pin", id: p.id };
          this.redlineOverlayVisible = true;
          if (!Array.isArray(p.redlines)) p.redlines = [];
          this._renderViewpointsList();
          this._renderPinsList();
          this._syncRedlineHeaderBadge();
          return p;
        }
      }
      for (const vp of this.viewpoints) {
        if (this._isCameraMatchingState(vp.camera)) {
          this.activeRedlineOwner = { kind: "viewpoint", id: vp.id };
          this.redlineOverlayVisible = true;
          if (!Array.isArray(vp.redlines)) vp.redlines = [];
          this._renderViewpointsList();
          this._renderPinsList();
          this._syncRedlineHeaderBadge();
          return vp;
        }
      }

      // No existing owner matches the current camera pose yet; defer auto-creating a Pin until a shape is committed
      if (this.redlineOverlayVisible) {
        this.redlineOverlayVisible = false;
        this._syncRedlineHeaderBadge();
      }
      return null;
    }

    _ensureActiveRedlineOwnerForCurrentView(clientX, clientY) {
      const existing = this._syncExistingRedlineOwnerForCurrentView();
      if (existing) return existing;

      // Auto-create a 3D Review Pin / Saved Issue Viewpoint anchored to the 3D surface under the markup
      let hit = null;
      if (typeof clientX === "number" && typeof clientY === "number") {
        hit = this.picker.pick3DPoint(clientX, clientY, false);
      }
      if (!hit) {
        const rect = this.sceneMgr.canvas.getBoundingClientRect();
        hit = this.picker.pick3DPoint(rect.left + rect.width * 0.5, rect.top + rect.height * 0.5, false);
      }
      const newPin = this._createReviewPinAt(hit, {
        title: (document.getElementById("pin-title-input")?.value || "").trim() || undefined,
        note: (document.getElementById("pin-note-input")?.value || "").trim() || "Redline markup view"
      });
      return newPin;
    }

    _syncRedlineHeaderBadge() {
      const owner = this._getActiveRedlineOwnerObject();
      const hasShapes = owner && Array.isArray(owner.redlines) && owner.redlines.length > 0;
      const hudBadge = document.getElementById("redline-active-badge");
      const hudText = document.getElementById("redline-active-badge-text");
      const panelBadge = document.getElementById("active-redline-target-badge");

      if (owner) {
        const label = this.activeRedlineOwner.kind === "pin"
          ? `Pin #${owner.id}: ${owner.title}`
          : `View: ${owner.name}`;
        if (panelBadge) {
          panelBadge.style.display = "inline-block";
          panelBadge.textContent = label;
        }
        if (hudBadge && hudText) {
          if (this.redlineOverlayVisible && (hasShapes || this._isRedlineTool(this.activeTool))) {
            hudBadge.style.display = "inline-flex";
            hudText.textContent = `✎ Redline: ${label} (${owner.redlines ? owner.redlines.length : 0})`;
          } else {
            hudBadge.style.display = "none";
          }
        }
      } else {
        if (panelBadge) panelBadge.style.display = "none";
        if (hudBadge) hudBadge.style.display = "none";
      }
    }

    _resizeRedlineCanvas() {
      const rlCanvas = document.getElementById("redline-canvas");
      if (!rlCanvas || !rlCanvas.parentElement) return;
      const rect = rlCanvas.parentElement.getBoundingClientRect();
      const dpr = window.devicePixelRatio || 1;
      const w = Math.max(1, Math.round(rect.width * dpr));
      const h = Math.max(1, Math.round(rect.height * dpr));
      if (rlCanvas.width !== w || rlCanvas.height !== h) {
        rlCanvas.width = w;
        rlCanvas.height = h;
      }
      this._renderRedlineCanvas();
    }

    _clientToNormalizedViewport(clientX, clientY) {
      const rlCanvas = document.getElementById("redline-canvas") || this.sceneMgr.canvas;
      const rect = rlCanvas.getBoundingClientRect();
      const w = Math.max(1, rect.width);
      const h = Math.max(1, rect.height);
      const nx = Math.max(0, Math.min(1, (clientX - rect.left) / w));
      const ny = Math.max(0, Math.min(1, (clientY - rect.top) / h));
      return [Number(nx.toFixed(5)), Number(ny.toFixed(5))];
    }

    _initRedlineCanvasEvents() {
      const rlCanvas = document.getElementById("redline-canvas");
      if (!rlCanvas) return;

      this._resizeRedlineCanvas();

      rlCanvas.addEventListener("contextmenu", (e) => e.preventDefault());

      // Forward wheel zoom to the 3D WebGL canvas when not actively dragging a Redline shape
      rlCanvas.addEventListener("wheel", (e) => {
        if (this._redlineDrag) {
          e.preventDefault();
          return;
        }
        e.preventDefault();
        const forwarded = new WheelEvent("wheel", {
          deltaX: e.deltaX,
          deltaY: e.deltaY,
          deltaZ: e.deltaZ,
          deltaMode: e.deltaMode,
          clientX: e.clientX,
          clientY: e.clientY,
          ctrlKey: e.ctrlKey,
          shiftKey: e.shiftKey,
          altKey: e.altKey,
          metaKey: e.metaKey,
          bubbles: false,
          cancelable: true
        });
        this.sceneMgr.canvas.dispatchEvent(forwarded);
      }, { passive: false });

      rlCanvas.addEventListener("pointerdown", (e) => {
        if (!this._isRedlineTool(this.activeTool)) return;
        if (e.pointerType === "mouse" && e.button !== 0) return;
        e.preventDefault();
        e.stopPropagation();

        if (this._redlinePendingText) {
          this._commitRedlineInlineText();
        }

        this._settleCameraTransitionIfActive();
        const [nx, ny] = this._clientToNormalizedViewport(e.clientX, e.clientY);

        // Erase tool: hit-test existing shape and delete it
        if (this.activeTool === "redline-erase") {
          const hitId = this._hitTestRedlineShape(nx, ny);
          if (hitId !== null) {
            this._deleteRedlineShapeById(hitId);
          }
          return;
        }

        // Match any existing Saved Viewpoint / Review Pin at this camera pose (defer auto-creating a new pin until commit)
        this._syncExistingRedlineOwnerForCurrentView();

        // Direct Text tool: open inline text editor at clicked point
        if (this.activeTool === "redline-text") {
          this._openRedlineInlineTextEditor({
            type: "text",
            x1: nx,
            y1: ny,
            x2: nx,
            y2: ny,
            color: this.redlineColor,
            thickness: this.redlineThickness,
            fontSize: this.redlineFontSize
          });
          return;
        }

        // Start dragging shape (cloud, arrow, callout, freehand, box, ellipse)
        const typeMap = {
          "redline-cloud": "cloud",
          "redline-arrow": "arrow",
          "redline-callout": "callout",
          "redline-freehand": "freehand",
          "redline-box": "box",
          "redline-ellipse": "ellipse"
        };
        const shapeType = typeMap[this.activeTool] || "cloud";

        this._redlineDrag = {
          pointerId: e.pointerId,
          startClientX: e.clientX,
          startClientY: e.clientY,
          shape: {
            id: this._nextRedlineShapeId++,
            type: shapeType,
            color: this.redlineColor,
            thickness: this.redlineThickness,
            fontSize: this.redlineFontSize,
            x1: nx,
            y1: ny,
            x2: nx,
            y2: ny,
            points: shapeType === "freehand" ? [[nx, ny]] : undefined,
            text: ""
          }
        };

        if (typeof rlCanvas.setPointerCapture === "function") {
          try { rlCanvas.setPointerCapture(e.pointerId); } catch { /* ignore */ }
        }
        this._renderRedlineCanvas();
      });

      window.addEventListener("pointermove", (e) => {
        if (this.activeTool === "redline-erase" && !this._redlineDrag) {
          const [nx, ny] = this._clientToNormalizedViewport(e.clientX, e.clientY);
          const hitId = this._hitTestRedlineShape(nx, ny);
          if (hitId !== this._redlineHoveredShapeId) {
            this._redlineHoveredShapeId = hitId;
            this._renderRedlineCanvas();
          }
          return;
        }

        if (!this._redlineDrag || e.pointerId !== this._redlineDrag.pointerId) return;
        const [nx, ny] = this._clientToNormalizedViewport(e.clientX, e.clientY);
        const s = this._redlineDrag.shape;
        s.x2 = nx;
        s.y2 = ny;
        if (s.type === "freehand" && Array.isArray(s.points)) {
          const last = s.points[s.points.length - 1];
          if (!last || Math.hypot(nx - last[0], ny - last[1]) >= 0.0025) {
            s.points.push([nx, ny]);
          }
        }
        this._renderRedlineCanvas();
      });

      const finishRedlineDrag = (e) => {
        if (!this._redlineDrag) return;
        if (e && typeof e.pointerId === "number" && e.pointerId !== this._redlineDrag.pointerId) return;

        const drag = this._redlineDrag;
        this._redlineDrag = null;
        if (typeof rlCanvas.releasePointerCapture === "function") {
          try { rlCanvas.releasePointerCapture(drag.pointerId); } catch { /* ignore */ }
        }

        const s = drag.shape;
        const distNorm = Math.hypot(s.x2 - s.x1, s.y2 - s.y1);

        if (s.type === "callout") {
          // If user clicked without dragging far, offset the callout box slightly up-right
          if (distNorm < 0.015) {
            s.x2 = Math.min(0.92, s.x1 + 0.08);
            s.y2 = Math.max(0.08, s.y1 - 0.08);
          }
          this._openRedlineInlineTextEditor(s);
          return;
        }

        if (s.type === "freehand") {
          if (!s.points || s.points.length < 2) {
            this._renderRedlineCanvas();
            return;
          }
        } else if (distNorm < 0.008) {
          // Ignore accidental tiny zero-size drag
          this._renderRedlineCanvas();
          return;
        }

        this._appendRedlineShapeToActiveOwner(s);
      };

      window.addEventListener("pointerup", finishRedlineDrag);
      window.addEventListener("pointercancel", finishRedlineDrag);
    }

    _openRedlineInlineTextEditor(shapeDraft) {
      const wrap = document.getElementById("redline-inline-editor-wrap");
      const textarea = document.getElementById("redline-inline-textarea");
      const rlCanvas = document.getElementById("redline-canvas") || this.sceneMgr.canvas;
      if (!wrap || !textarea || !rlCanvas) return;

      const rect = rlCanvas.getBoundingClientRect();
      const anchorNx = shapeDraft.type === "callout" ? shapeDraft.x2 : shapeDraft.x1;
      const anchorNy = shapeDraft.type === "callout" ? shapeDraft.y2 : shapeDraft.y1;
      const px = Math.min(Math.max(10, anchorNx * rect.width), Math.max(10, rect.width - 230));
      const py = Math.min(Math.max(10, anchorNy * rect.height), Math.max(10, rect.height - 105));

      wrap.style.left = `${Math.round(px)}px`;
      wrap.style.top = `${Math.round(py)}px`;
      wrap.style.borderColor = shapeDraft.color || this.redlineColor;
      wrap.style.display = "block";
      textarea.value = shapeDraft.text || "";

      this._redlinePendingText = { shape: shapeDraft };
      this._renderRedlineCanvas();
      setTimeout(() => textarea.focus(), 10);
    }

    _commitRedlineInlineText() {
      const pending = this._redlinePendingText;
      const wrap = document.getElementById("redline-inline-editor-wrap");
      const textarea = document.getElementById("redline-inline-textarea");
      this._redlinePendingText = null;
      if (wrap) wrap.style.display = "none";
      if (!pending || !pending.shape) {
        this._renderRedlineCanvas();
        return;
      }

      const txt = (textarea ? textarea.value : (pending.shape.text || "")).trim();
      if (!txt) {
        this._renderRedlineCanvas();
        return;
      }

      pending.shape.id = pending.shape.id || this._nextRedlineShapeId++;
      pending.shape.text = txt;
      this._appendRedlineShapeToActiveOwner(pending.shape);
    }

    _cancelRedlineInlineText() {
      this._redlinePendingText = null;
      const wrap = document.getElementById("redline-inline-editor-wrap");
      const textarea = document.getElementById("redline-inline-textarea");
      if (textarea) textarea.value = "";
      if (wrap) wrap.style.display = "none";
      this._renderRedlineCanvas();
    }

    _getShapeAnchorClientCoords(shape) {
      const rlCanvas = document.getElementById("redline-canvas") || this.sceneMgr.canvas;
      const rect = rlCanvas.getBoundingClientRect();
      const w = Math.max(1, rect.width);
      const h = Math.max(1, rect.height);
      let nx = shape.x1 ?? 0.5;
      let ny = shape.y1 ?? 0.5;
      if (shape.type === "cloud" || shape.type === "box" || shape.type === "ellipse") {
        nx = 0.5 * ((shape.x1 ?? 0.5) + (shape.x2 ?? shape.x1 ?? 0.5));
        ny = 0.5 * ((shape.y1 ?? 0.5) + (shape.y2 ?? shape.y1 ?? 0.5));
      } else if (shape.type === "arrow") {
        nx = shape.x2 ?? shape.x1 ?? 0.5;
        ny = shape.y2 ?? shape.y1 ?? 0.5;
      } else if (shape.type === "freehand" && Array.isArray(shape.points) && shape.points.length > 0) {
        const mid = shape.points[Math.floor(shape.points.length * 0.5)];
        nx = mid[0];
        ny = mid[1];
      }
      return [rect.left + nx * w, rect.top + ny * h];
    }

    _appendRedlineShapeToActiveOwner(shape) {
      const [anchorClientX, anchorClientY] = this._getShapeAnchorClientCoords(shape);
      const owner = this._ensureActiveRedlineOwnerForCurrentView(anchorClientX, anchorClientY);
      if (!owner) return;
      if (!Array.isArray(owner.redlines)) owner.redlines = [];
      owner.redlines.push(shape);
      // Sync issue note preview if the pin had default note and this markup has text
      if (shape.text && this.activeRedlineOwner?.kind === "pin" &&
          (!owner.note || owner.note === "Redline markup view" || owner.note === "Verify routing / clearance")) {
        owner.note = shape.text;
      }
      this.redlineOverlayVisible = true;
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._persistReviewSession();
    }

    _undoLastRedline() {
      if (this._redlinePendingText) {
        this._cancelRedlineInlineText();
        return;
      }
      const owner = this._getActiveRedlineOwnerObject();
      if (!owner || !Array.isArray(owner.redlines) || owner.redlines.length === 0) return;
      owner.redlines.pop();
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._persistReviewSession();
    }

    _clearActiveRedlines() {
      if (this._redlinePendingText) {
        this._cancelRedlineInlineText();
      }
      const owner = this._getActiveRedlineOwnerObject();
      if (!owner || !Array.isArray(owner.redlines) || owner.redlines.length === 0) return;
      owner.redlines = [];
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._persistReviewSession();
    }

    _deleteRedlineShapeById(shapeId) {
      const owner = this._getActiveRedlineOwnerObject();
      if (!owner || !Array.isArray(owner.redlines)) return;
      let idx = -1;
      for (let i = owner.redlines.length - 1; i >= 0; i--) {
        if (owner.redlines[i].id === shapeId) {
          idx = i;
          break;
        }
      }
      if (idx < 0) return;
      owner.redlines.splice(idx, 1);
      this._redlineHoveredShapeId = null;
      this._renderViewpointsList();
      this._renderPinsList();
      this._syncRedlineHeaderBadge();
      this._renderRedlineCanvas();
      this._persistReviewSession();
    }

    _hitTestRedlineShape(nx, ny) {
      const owner = this._getActiveRedlineOwnerObject();
      if (!owner || !Array.isArray(owner.redlines) || !this.redlineOverlayVisible) return null;
      const rlCanvas = document.getElementById("redline-canvas") || this.sceneMgr.canvas;
      const ctx = typeof rlCanvas.getContext === "function" ? rlCanvas.getContext("2d") : null;
      const rect = rlCanvas.getBoundingClientRect();
      const w = Math.max(1, rect.width);
      const h = Math.max(1, rect.height);
      const px = nx * w;
      const py = ny * h;

      // Test top-most shape first
      for (let i = owner.redlines.length - 1; i >= 0; i--) {
        const s = owner.redlines[i];
        const x1 = (s.x1 || 0) * w, y1 = (s.y1 || 0) * h;
        const x2 = (s.x2 ?? s.x1 ?? 0) * w, y2 = (s.y2 ?? s.y1 ?? 0) * h;

        if (s.type === "cloud" || s.type === "box") {
          const minX = Math.min(x1, x2) - 10, maxX = Math.max(x1, x2) + 10;
          const minY = Math.min(y1, y2) - 10, maxY = Math.max(y1, y2) + 10;
          if (px >= minX && px <= maxX && py >= minY && py <= maxY) return s.id;
        } else if (s.type === "ellipse") {
          const cx = 0.5 * (x1 + x2), cy = 0.5 * (y1 + y2);
          const rx = Math.max(8, 0.5 * Math.abs(x2 - x1) + 10);
          const ry = Math.max(8, 0.5 * Math.abs(y2 - y1) + 10);
          const normEq = ((px - cx) * (px - cx)) / (rx * rx) + ((py - cy) * (py - cy)) / (ry * ry);
          if (normEq <= 1.0) return s.id;
        } else if (s.type === "arrow") {
          if (this._distPointToSegment2D(px, py, x1, y1, x2, y2) <= 12) return s.id;
        } else if (s.type === "callout") {
          const box = this._measureRedlineTextBox(s, w, h, ctx, 1);
          if (px >= box.x - 6 && px <= box.x + box.w + 6 && py >= box.y - 6 && py <= box.y + box.h + 6) return s.id;
          const boxCenterX = box.x + box.w * 0.5;
          const boxCenterY = box.y + box.h * 0.5;
          const attachX = x1 < boxCenterX ? box.x : (x1 > box.x + box.w ? box.x + box.w : boxCenterX);
          const attachY = y1 < boxCenterY ? box.y : (y1 > box.y + box.h ? box.y + box.h : boxCenterY);
          if (this._distPointToSegment2D(px, py, x1, y1, attachX, attachY) <= 12) return s.id;
        } else if (s.type === "text") {
          const box = this._measureRedlineTextBox(s, w, h, ctx, 1);
          if (px >= box.x - 6 && px <= box.x + box.w + 6 && py >= box.y - 6 && py <= box.y + box.h + 6) return s.id;
        } else if (s.type === "freehand" && Array.isArray(s.points)) {
          for (let k = 0; k < s.points.length - 1; k++) {
            const ax = s.points[k][0] * w, ay = s.points[k][1] * h;
            const bx = s.points[k + 1][0] * w, by = s.points[k + 1][1] * h;
            if (this._distPointToSegment2D(px, py, ax, ay, bx, by) <= 12) return s.id;
          }
        }
      }
      return null;
    }

    _distPointToSegment2D(px, py, x1, y1, x2, y2) {
      const vx = x2 - x1, vy = y2 - y1;
      const lenSq = vx * vx + vy * vy;
      if (lenSq < 1e-6) return Math.hypot(px - x1, py - y1);
      const t = Math.max(0, Math.min(1, ((px - x1) * vx + (py - y1) * vy) / lenSq));
      return Math.hypot(px - (x1 + t * vx), py - (y1 + t * vy));
    }

    _getRedlineStrokePx(thickness, scaleFactor = 1) {
      const base = thickness === "thin" ? 2.0 : (thickness === "thick" ? 5.0 : 3.2);
      return base * scaleFactor;
    }

    _getRedlineFontPx(fontSize, scaleFactor = 1) {
      const base = fontSize === "small" ? 12 : (fontSize === "large" ? 18 : 14.5);
      return Math.round(base * scaleFactor);
    }

    _measureRedlineTextBox(shape, viewportW, viewportH, ctx, scaleFactor = 1) {
      const fontPx = this._getRedlineFontPx(shape.fontSize, scaleFactor);
      const lines = String(shape.text || "").split(/\r?\n/);
      const padX = 9 * scaleFactor;
      const padY = 6 * scaleFactor;
      const lineH = fontPx * 1.28;
      let maxLineW = 40 * scaleFactor;

      if (ctx) {
        ctx.font = `bold ${fontPx}px "Segoe UI", Inter, sans-serif`;
        for (const ln of lines) {
          maxLineW = Math.max(maxLineW, ctx.measureText(ln).width);
        }
      } else {
        for (const ln of lines) {
          maxLineW = Math.max(maxLineW, ln.length * fontPx * 0.62);
        }
      }

      const boxW = maxLineW + padX * 2;
      const boxH = Math.max(lineH + padY * 2, lines.length * lineH + padY * 2);
      const margin = 4 * scaleFactor;
      const rawX = (shape.type === "callout" ? (shape.x2 ?? shape.x1) : shape.x1) * viewportW;
      const rawY = (shape.type === "callout" ? (shape.y2 ?? shape.y1) : shape.y1) * viewportH;
      const anchorX = Math.min(Math.max(margin, rawX), Math.max(margin, viewportW - boxW - margin));
      const anchorY = Math.min(Math.max(margin, rawY), Math.max(margin, viewportH - boxH - margin));
      return {
        x: anchorX,
        y: anchorY,
        w: boxW,
        h: boxH,
        padX,
        padY,
        lineH,
        fontPx,
        lines
      };
    }

    _renderRedlineCanvas() {
      const rlCanvas = document.getElementById("redline-canvas");
      if (!rlCanvas) return;
      const ctx = rlCanvas.getContext("2d");
      if (!ctx) return;

      ctx.clearRect(0, 0, rlCanvas.width, rlCanvas.height);

      const owner = this._getActiveRedlineOwnerObject();
      const shapes = (this.redlineOverlayVisible && owner && Array.isArray(owner.redlines))
        ? owner.redlines
        : [];
      const hasPreview = !!(this._redlineDrag && this._redlineDrag.shape);
      const hasPendingCallout = !!(this._redlinePendingText && this._redlinePendingText.shape && this._redlinePendingText.shape.type === "callout");

      if (shapes.length === 0 && !hasPreview && !hasPendingCallout) return;

      const dpr = window.devicePixelRatio || 1;
      this._drawRedlineShapesToContext(ctx, rlCanvas.width, rlCanvas.height, dpr, shapes, true);
    }

    _drawRedlineShapesToContext(ctx, pixelW, pixelH, scaleFactor, shapes, includeInteractivePreview) {
      ctx.save();
      ctx.lineCap = "round";
      ctx.lineJoin = "round";

      const allToDraw = [...shapes];
      if (includeInteractivePreview && this._redlineDrag && this._redlineDrag.shape) {
        allToDraw.push(this._redlineDrag.shape);
      }
      if (includeInteractivePreview && this._redlinePendingText && this._redlinePendingText.shape && this._redlinePendingText.shape.type === "callout") {
        allToDraw.push({ ...this._redlinePendingText.shape, text: "..." });
      }

      for (const s of allToDraw) {
        const isEraseHovered = includeInteractivePreview && this.activeTool === "redline-erase" && s.id === this._redlineHoveredShapeId;
        const color = isEraseHovered ? "#ffffff" : (s.color || "#ef4444");
        const lineW = this._getRedlineStrokePx(s.thickness, scaleFactor) * (isEraseHovered ? 1.35 : 1.0);

        ctx.strokeStyle = color;
        ctx.fillStyle = color;
        ctx.lineWidth = lineW;
        ctx.shadowColor = "rgba(0, 0, 0, 0.55)";
        ctx.shadowBlur = 4 * scaleFactor;

        const x1 = (s.x1 || 0) * pixelW;
        const y1 = (s.y1 || 0) * pixelH;
        const x2 = (s.x2 ?? s.x1 ?? 0) * pixelW;
        const y2 = (s.y2 ?? s.y1 ?? 0) * pixelH;

        if (s.type === "cloud") {
          this._drawRevisionCloud2D(ctx, x1, y1, x2, y2, scaleFactor, color);
        } else if (s.type === "box") {
          const rx = Math.min(x1, x2), ry = Math.min(y1, y2);
          const rw = Math.max(2, Math.abs(x2 - x1)), rh = Math.max(2, Math.abs(y2 - y1));
          ctx.fillStyle = this._hexWithAlpha(color, 0.08);
          ctx.fillRect(rx, ry, rw, rh);
          ctx.strokeRect(rx, ry, rw, rh);
        } else if (s.type === "ellipse") {
          const cx = 0.5 * (x1 + x2), cy = 0.5 * (y1 + y2);
          const rx = Math.max(2, 0.5 * Math.abs(x2 - x1));
          const ry = Math.max(2, 0.5 * Math.abs(y2 - y1));
          ctx.beginPath();
          ctx.ellipse(cx, cy, rx, ry, 0, 0, Math.PI * 2);
          ctx.fillStyle = this._hexWithAlpha(color, 0.08);
          ctx.fill();
          ctx.stroke();
        } else if (s.type === "arrow") {
          this._drawArrow2D(ctx, x1, y1, x2, y2, lineW, scaleFactor);
        } else if (s.type === "freehand" && Array.isArray(s.points) && s.points.length >= 2) {
          ctx.beginPath();
          ctx.moveTo(s.points[0][0] * pixelW, s.points[0][1] * pixelH);
          for (let i = 1; i < s.points.length; i++) {
            ctx.lineTo(s.points[i][0] * pixelW, s.points[i][1] * pixelH);
          }
          ctx.stroke();
        } else if (s.type === "callout") {
          const box = this._measureRedlineTextBox(s, pixelW, pixelH, ctx, scaleFactor);
          const boxCenterX = box.x + box.w * 0.5;
          const boxCenterY = box.y + box.h * 0.5;
          // Leader arrow from box edge/corner to target point (x1, y1)
          const attachX = x1 < boxCenterX ? box.x : (x1 > box.x + box.w ? box.x + box.w : boxCenterX);
          const attachY = y1 < boxCenterY ? box.y : (y1 > box.y + box.h ? box.y + box.h : boxCenterY);
          this._drawArrow2D(ctx, attachX, attachY, x1, y1, lineW, scaleFactor);
          this._drawTextBox2D(ctx, box, color, lineW, scaleFactor);
        } else if (s.type === "text" && s.text) {
          const box = this._measureRedlineTextBox(s, pixelW, pixelH, ctx, scaleFactor);
          this._drawTextBox2D(ctx, box, color, lineW, scaleFactor);
        }
      }

      ctx.restore();
    }

    _drawRevisionCloud2D(ctx, x1, y1, x2, y2, scaleFactor, color) {
      const minX = Math.min(x1, x2), maxX = Math.max(x1, x2);
      const minY = Math.min(y1, y2), maxY = Math.max(y1, y2);
      const w = Math.max(8 * scaleFactor, maxX - minX);
      const h = Math.max(8 * scaleFactor, maxY - minY);

      const targetBump = Math.max(14 * scaleFactor, Math.min(34 * scaleFactor, Math.min(w, h) * 0.25));
      const nx = Math.max(2, Math.round(w / targetBump));
      const ny = Math.max(2, Math.round(h / targetBump));
      const stepX = w / nx;
      const stepY = h / ny;

      ctx.beginPath();
      const addScallopEdge = (sx, sy, ex, ey, steps) => {
        const dx = (ex - sx) / steps;
        const dy = (ey - sy) / steps;
        const segLen = Math.hypot(dx, dy);
        if (segLen < 1e-3) return;
        // Outward normal for clockwise perimeter traversal
        const ox = dy / segLen;
        const oy = -dx / segLen;
        const bulge = segLen * 0.62;

        for (let i = 0; i < steps; i++) {
          const ax = sx + dx * i;
          const ay = sy + dy * i;
          const bx = sx + dx * (i + 1);
          const by = sy + dy * (i + 1);
          const cx = 0.5 * (ax + bx) + ox * bulge;
          const cy = 0.5 * (ay + by) + oy * bulge;
          ctx.quadraticCurveTo(cx, cy, bx, by);
        }
      };

      ctx.moveTo(minX, minY);
      addScallopEdge(minX, minY, maxX, minY, nx); // Top edge (left -> right)
      addScallopEdge(maxX, minY, maxX, maxY, ny); // Right edge (top -> bottom)
      addScallopEdge(maxX, maxY, minX, maxY, nx); // Bottom edge (right -> left)
      addScallopEdge(minX, maxY, minX, minY, ny); // Left edge (bottom -> top)
      ctx.closePath();

      ctx.fillStyle = this._hexWithAlpha(color, 0.08);
      ctx.fill();
      ctx.stroke();
    }

    _drawArrow2D(ctx, tailX, tailY, tipX, tipY, lineW, scaleFactor) {
      const dx = tipX - tailX;
      const dy = tipY - tailY;
      const len = Math.hypot(dx, dy);
      if (len < 1e-3) return;

      const angle = Math.atan2(dy, dx);
      const headLen = Math.min(len * 0.55, Math.max(11 * scaleFactor, lineW * 4.2));
      const headAng = 0.46; // ~26 degrees

      ctx.beginPath();
      ctx.moveTo(tailX, tailY);
      ctx.lineTo(tipX, tipY);
      ctx.stroke();

      ctx.beginPath();
      ctx.moveTo(tipX, tipY);
      ctx.lineTo(tipX - headLen * Math.cos(angle - headAng), tipY - headLen * Math.sin(angle - headAng));
      ctx.lineTo(tipX - headLen * Math.cos(angle + headAng), tipY - headLen * Math.sin(angle + headAng));
      ctx.closePath();
      ctx.fill();
    }

    _drawTextBox2D(ctx, box, color, lineW, scaleFactor) {
      const r = 5 * scaleFactor;
      ctx.save();
      ctx.beginPath();
      if (typeof ctx.roundRect === "function") {
        ctx.roundRect(box.x, box.y, box.w, box.h, r);
      } else {
        ctx.rect(box.x, box.y, box.w, box.h);
      }
      ctx.fillStyle = "rgba(15, 23, 42, 0.90)";
      ctx.fill();
      ctx.lineWidth = Math.max(1.5 * scaleFactor, lineW * 0.75);
      ctx.strokeStyle = color;
      ctx.stroke();

      ctx.shadowBlur = 0;
      ctx.fillStyle = "#f8fafc";
      ctx.font = `bold ${box.fontPx}px "Segoe UI", Inter, sans-serif`;
      ctx.textBaseline = "top";
      for (let i = 0; i < box.lines.length; i++) {
        ctx.fillText(box.lines[i], box.x + box.padX, box.y + box.padY + i * box.lineH);
      }
      ctx.restore();
    }

    _hexWithAlpha(hex, alpha) {
      if (typeof hex !== "string" || !/^#[0-9a-f]{6}$/i.test(hex)) {
        return `rgba(239, 68, 68, ${alpha})`;
      }
      const r = parseInt(hex.slice(1, 3), 16);
      const g = parseInt(hex.slice(3, 5), 16);
      const b = parseInt(hex.slice(5, 7), 16);
      return `rgba(${r}, ${g}, ${b}, ${alpha})`;
    }

    /* ==================== RIGHT PANEL: QUICK BOM & CSV EXPORT ==================== */

    _refreshQuickBom() {
      const scope = document.getElementById("select-bom-scope")?.value || "visible";
      const unit = this.getEffectiveUnit();
      const comps = this.store.components;

      const rowsMap = new Map();
      let totalParts = 0;
      let totalPipeMeters = 0;
      const linesSet = new Set();
      const modelVisible = new Map();
      for (const m of this.store.models) {
        modelVisible.set(m.id, m.visible !== false);
      }

      for (let i = 1; i < comps.length; i++) {
        const c = comps[i];
        if (scope === "selected") {
          if (!this.sceneMgr.selectedCompIds.has(i)) continue;
        } else {
          if (modelVisible.get(c.modelId) === false) continue;
          const st = this.sceneMgr.compStates[i];
          if (st === window.P3D.STATE_HIDDEN) continue;
          if (st !== window.P3D.STATE_NORMAL &&
              !this.sceneMgr.selectedCompIds.has(i)) continue;
        }

        totalParts++;
        if (c.lineNumber && c.lineNumber !== "Unassigned") linesSet.add(c.lineNumber);

        let lenMeters = 0;
        if (!Number.isNaN(c.pipeLength) && c.pipeLength > 0) {
          lenMeters = c.pipeLength * this.store.getModelMetersPerUnit(c.modelId);
          totalPipeMeters += lenMeters;
        }

        const key = `${c.lineNumber}||${c.size}||${c.spec}||${c.partType}`;
        let entry = rowsMap.get(key);
        if (!entry) {
          entry = {
            lineNumber: c.lineNumber,
            size: c.size || "-",
            spec: c.spec || "-",
            partType: c.partType,
            count: 0,
            lengthMeters: 0
          };
          rowsMap.set(key, entry);
        }
        entry.count++;
        entry.lengthMeters += lenMeters;
      }

      const setTxt = (id, val) => {
        const el = document.getElementById(id);
        if (el) el.textContent = val;
      };
      setTxt("bom-total-parts", totalParts.toLocaleString());
      setTxt("bom-total-length", this.store.formatLength(totalPipeMeters, unit));
      setTxt("bom-total-lines", linesSet.size.toLocaleString());

      this._currentBomRows = Array.from(rowsMap.values()).sort((a, b) =>
        a.lineNumber.localeCompare(b.lineNumber) || a.partType.localeCompare(b.partType)
      );

      const tbody = document.getElementById("bom-tbody");
      if (!tbody) return;
      tbody.innerHTML = "";

      const maxDisplay = Math.min(this._currentBomRows.length, 250);
      for (let i = 0; i < maxDisplay; i++) {
        const r = this._currentBomRows[i];
        const tr = document.createElement("tr");
        const lenStr = r.lengthMeters > 0 ? this.store.formatLength(r.lengthMeters, unit) : "-";
        tr.innerHTML = `
          <td>${this._escapeHtml(r.lineNumber)}</td>
          <td>${this._escapeHtml(r.partType)}</td>
          <td>${this._escapeHtml(r.size)}</td>
          <td>${r.count}</td>
          <td>${this._escapeHtml(lenStr)}</td>
        `;
        tbody.appendChild(tr);
      }
    }

    _exportBomCsv() {
      this._refreshQuickBom();
      const rows = this._currentBomRows || [];
      const csvLines = ["Line Number,Component Type,Nominal Size,Piping Spec,Quantity,Total Length (m)"];
      for (const r of rows) {
        const esc = (s) => `"${String(s || "").replace(/"/g, '""')}"`;
        csvLines.push(`${esc(r.lineNumber)},${esc(r.partType)},${esc(r.size)},${esc(r.spec)},${r.count},${r.lengthMeters.toFixed(3)}`);
      }
      const blob = new Blob([csvLines.join("\r\n")], { type: "text/csv;charset=utf-8;" });
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = "Plant3D_QuickBOM.csv";
      a.click();
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    }

    _updateColorLegend() {
      const box = document.getElementById("color-legend-box");
      if (!box) return;
      if (this.sceneMgr.colorMode === "original" || this.sceneMgr.colorLegend.length === 0) {
        box.classList.remove("visible");
        return;
      }
      box.classList.add("visible");
      box.innerHTML = `<div style="font-weight:700;font-size:11px;margin-bottom:5px;">Color By: ${this._escapeHtml(this.sceneMgr.colorMode.toUpperCase())}</div>`;
      for (const item of this.sceneMgr.colorLegend) {
        const row = document.createElement("div");
        row.className = "legend-item";
        row.innerHTML = `
          <span class="legend-swatch" style="background:rgb(${item.rgb[0]},${item.rgb[1]},${item.rgb[2]})"></span>
          <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${this._escapeHtml(item.label)}</span>
        `;
        box.appendChild(row);
      }
    }

    _update3DOverlayPositions() {
      const rect = this.sceneMgr.canvas.getBoundingClientRect();
      const w = rect.width;
      const h = rect.height;
      const cam = this.sceneMgr.camera;

      const projectToScreen = (pt3d, el) => {
        if (!el || !pt3d) return;
        const p = pt3d.clone().project(cam);
        if (!Number.isFinite(p.x) || !Number.isFinite(p.y) || !Number.isFinite(p.z) || p.z < -1 || p.z > 1) {
          el.style.display = "none";
          return;
        }
        el.style.display = "block";
        el.style.left = `${(p.x * 0.5 + 0.5) * w}px`;
        el.style.top = `${(-p.y * 0.5 + 0.5) * h}px`;
      };

      for (const m of this.measurements) {
        projectToScreen(m.midGl, m.labelEl);
        projectToScreen(m.pA, m.dotAEl);
        projectToScreen(m.pB, m.dotBEl);
      }
      if (this._measurePreview) {
        const prev = this._measurePreview;
        projectToScreen(prev.midGl, prev.labelEl);
        projectToScreen(prev.pA, prev.dotAEl);
        projectToScreen(prev.pB, prev.dotBEl);
      }
      for (const p of this.reviewPins) {
        if (!p.markerEl) continue;
        if (this._isPinHiddenIn3D(p)) {
          p.markerEl.style.display = "none";
          continue;
        }
        projectToScreen(p.pointGl, p.markerEl);
      }
      if (this._orbitPivotGl) {
        const pivotEl = this._ensureOrbitPivotEl();
        projectToScreen(this._orbitPivotGl, pivotEl);
      } else if (this._orbitPivotEl) {
        this._orbitPivotEl.style.display = "none";
      }
    }

    /* ==================== SHARED FOLDER SYNC (ZERO-SERVER) ==================== */

    _getSyncViewStorageKey() {
      const pathNorm = this._getNormalizedLocationPath();
      return `p3d_sync_view_v1_${fnv1a32(pathNorm, 2166136261)}_${fnv1a32(pathNorm, 3735928559)}`;
    }

    _peekSyncViewSnapshot() {
      const raw = safeSessionGet(this._getSyncViewStorageKey());
      if (!raw) return null;
      try {
        const snap = JSON.parse(raw);
        if (!snap || typeof snap !== "object") return null;
        const ageMs = Date.now() - Number(snap.savedAt);
        if (!Number.isFinite(ageMs) || ageMs < -5000 || ageMs > 60000) return null;
        return snap;
      } catch {
        return null;
      }
    }

    _reloadPageForSync() {
      window.location.reload();
    }

    _buildSyncViewSnapshot() {
      const sectionState = this.sceneMgr.getSectionStateSnapshot();
      const orig = Array.isArray(this.store.baseOriginCad) && this.store.baseOriginCad.length === 3
        ? this.store.baseOriginCad.map(Number)
        : [0, 0, 0];
      const leftPanel = document.getElementById("left-panel");
      const rightPanel = document.getElementById("right-panel");
      return {
        savedAt: Date.now(),
        exportId: this._getExportIdentity(),
        baseOriginCad: orig,
        baseMetersPerUnit: Number(this.store.baseMetersPerUnit) || 0.001,
        prevUpdatedAt: this._loadedDiskReviewUpdatedAt || 0,
        camera: this.cameraCtrl.getCameraState(),
        projection: this.sceneMgr.projectionMode === "orthographic" ? "orthographic" : "perspective",
        orthoHalfHeight: Number.isFinite(Number(this.sceneMgr.orthoHalfHeight)) ? Number(this.sceneMgr.orthoHalfHeight) : undefined,
        cameraMode: this.cameraCtrl.mode === "walk" ? "walk" : "orbit",
        walkSpeed: Number(this.cameraCtrl.walkSpeed) || 8,
        sectionState,
        sectionBoxEnabled: !!(sectionState && sectionState.enabled && sectionState.mode === "box"),
        sectionPlanesEnabled: !!(sectionState && sectionState.enabled && sectionState.mode === "planes"),
        sectionShowGizmo: this.sceneMgr.sectionShowGizmo !== false,
        sectionGizmoMode: this.sectionGizmo ? this.sectionGizmo.gizmoMode : "move",
        colorMode: this.sceneMgr.colorMode || "original",
        units: this.displayUnit || "",
        insulMode: this.sceneMgr.insulationMode || "translucent",
        insulOpacity: Math.round((this.sceneMgr.insulationOpacity ?? 0.35) * 100),
        theme: document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "classic",
        leftTab: document.querySelector('.tab-btn.active[data-group="left"]')?.dataset.target || "tab-filters",
        rightTab: document.querySelector('.tab-btn.active[data-group="right"]')?.dataset.target || "tab-props",
        leftCollapsed: !!leftPanel?.classList.contains("collapsed"),
        rightCollapsed: !!rightPanel?.classList.contains("collapsed")
      };
    }

    _flashSyncButtonBadge(label, tooltip) {
      const syncBtn = document.getElementById("btn-sync-topbar");
      if (!syncBtn) return;
      syncBtn.textContent = label;
      syncBtn.classList.add("synced");
      if (tooltip) syncBtn.title = tooltip;
      if (this._syncBtnResetTimer) clearTimeout(this._syncBtnResetTimer);
      this._syncBtnResetTimer = setTimeout(() => {
        this._syncBtnResetTimer = 0;
        const btn = document.getElementById("btn-sync-topbar");
        if (btn) {
          btn.textContent = "Sync";
          btn.classList.remove("synced");
        }
      }, 2500);
    }

    async _syncFromDesktopHost(wasDirty = false) {
      try {
        const res = await this.desktopBridge.sync();
        if (!res || typeof res !== "object") {
          throw new Error("Empty sync response from desktop host.");
        }
        const timeStr = new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });

        if (res.status === "new-model") {
          if (wasDirty) this._setReviewDirty(false);
          safeStorageRemove(this._computeReviewStorageKey());
          safeSessionSet(this._getSyncViewStorageKey(), JSON.stringify(this._buildSyncViewSnapshot()));
          this._reloadPageForSync();
          return true;
        }

        if (res.status === "updated") {
          let parsedReview = res.reviewData;
          if (typeof parsedReview === "string") {
            parsedReview = parsedReview.trim() ? JSON.parse(parsedReview) : null;
          }
          if (!parsedReview || typeof parsedReview !== "object") {
            parsedReview = { version: 2, updatedAt: res.updatedAt || Date.now(), viewpoints: [], reviewPins: [] };
          }
          const nextTs = Number(res.updatedAt || parsedReview.updatedAt) || Date.now();
          this._reviewUpdatedAt = nextTs;
          this._loadedDiskReviewUpdatedAt = nextTs;
          this._lastDiskReviewUpdatedAt = nextTs;

          // Apply review updates in-place without reloading 3D geometry!
          this.importReviewSessionData(parsedReview, {
            persist: false,
            syncDom: true,
            updatedAt: nextTs,
            preserveCamera: true
          });
          this._markReviewClean(this._buildReviewSessionPayload(nextTs));
          this._flashSyncButtonBadge(
            "Synced ✓",
            res.message || `Synced in-place at ${timeStr} (${this.reviewPins.length} pin(s), ${this.viewpoints.length} view(s))`
          );
          return true;
        }

        if (res.status === "up-to-date") {
          if (typeof res.updatedAt === "number" && res.updatedAt > 0) {
            this._loadedDiskReviewUpdatedAt = Math.max(this._loadedDiskReviewUpdatedAt || 0, res.updatedAt);
            this._lastDiskReviewUpdatedAt = this._loadedDiskReviewUpdatedAt;
          }
          if (wasDirty) {
            // User confirmed discarding unsaved edits while disk is unchanged: revert in-memory review state to disk
            let diskReview = null;
            try {
              diskReview = await this.desktopBridge.fetchReview();
            } catch {
              diskReview = null;
            }
            if (!diskReview || typeof diskReview !== "object") {
              diskReview = { version: 2, updatedAt: Number(res.updatedAt) || 0, viewpoints: [], reviewPins: [] };
            }
            const diskTs = Number(res.updatedAt || diskReview.updatedAt) || 0;
            this._reviewUpdatedAt = diskTs;
            this._loadedDiskReviewUpdatedAt = diskTs;
            this._lastDiskReviewUpdatedAt = diskTs;
            this.importReviewSessionData(diskReview, {
              persist: false,
              syncDom: true,
              updatedAt: diskTs,
              preserveCamera: true
            });
            safeStorageRemove(this._computeReviewStorageKey());
            this._markReviewClean(this._buildReviewSessionPayload(diskTs || 1));
          }
          this._flashSyncButtonBadge(
            wasDirty ? "Synced ✓" : "Up to Date",
            res.message || (wasDirty ? `Discarded local edits and synced with disk at ${timeStr}` : `Already up to date at ${timeStr}`)
          );
          return true;
        }

        const errMsg = res.message || "Desktop Sync failed.";
        this._updateReviewSaveStatus(errMsg, "error");
        alert(errMsg);
        return false;
      } catch (err) {
        const errMsg = `Desktop Sync failed: ${err?.message || err}`;
        this._updateReviewSaveStatus(errMsg, "error");
        alert(errMsg);
        return false;
      }
    }

    _syncFromDiskFile() {
      if (this._isSavingHtml) return false;
      if (this._redlinePendingText) {
        this._commitRedlineInlineText();
      }
      const wasDirty = !!this._isReviewDirty;
      if (wasDirty) {
        const proceed = window.confirm(
          "You have unsaved local changes (3D Pins, Viewpoints, or Redlines).\n\n" +
          "Sync will discard these unsaved edits and load the latest file from disk while keeping your current 3D view.\n\n" +
          "Click OK to discard local edits and Sync, or Cancel to keep editing (press Ctrl+S to save first)."
        );
        if (!proceed) return false;
      }

      if (this.desktopBridge && this.desktopBridge.isActive()) {
        // Keep _isReviewDirty intact until desktop sync succeeds (so error/up-to-date never leaves stale unsaved pins marked clean)
        return this._syncFromDesktopHost(wasDirty);
      }

      // Clear dirty flag so beforeunload does not prompt a second time during standalone reload
      if (wasDirty) {
        this._setReviewDirty(false);
      }

      // Clear cached localStorage draft so reload reads the latest embedded review data from disk
      safeStorageRemove(this._computeReviewStorageKey());

      safeSessionSet(this._getSyncViewStorageKey(), JSON.stringify(this._buildSyncViewSnapshot()));
      this._reloadPageForSync();
      return true;
    }

    _restoreSyncViewStateIfPresent() {
      const key = this._getSyncViewStorageKey();
      const snap = this._peekSyncViewSnapshot();
      safeSessionRemove(key);
      if (!snap) return false;

      if (snap.theme === "dark" || snap.theme === "classic") {
        document.documentElement.setAttribute("data-theme", snap.theme);
      }

      if (snap.colorMode && ALLOWED_COLOR_MODES.has(snap.colorMode)) {
        this.sceneMgr.applyColorMode(snap.colorMode);
        const colorSel = document.getElementById("select-color-by");
        if (colorSel) colorSel.value = this.sceneMgr.colorMode;
        this._updateColorLegend();
      }

      const allowedUnits = new Set(["", "mm", "cm", "m", "ft-in"]);
      if (typeof snap.units === "string" && allowedUnits.has(snap.units)) {
        this.displayUnit = snap.units;
        const unitSel = document.getElementById("select-units");
        if (unitSel) unitSel.value = snap.units;
        this._refreshInspector();
        this._refreshMeasurementLabels();
        this._refreshPreviewLabel();
        this._refreshQuickBom();
      }

      if (typeof snap.insulMode === "string") {
        const normIns = (snap.insulMode === "off" || snap.insulMode === "solid") ? snap.insulMode : "translucent";
        this.sceneMgr.setInsulationMode(normIns);
        const insSel = document.getElementById("select-insulation-mode");
        if (insSel) insSel.value = normIns;
        document.getElementById("insul-opacity-wrap")?.classList.toggle("hidden", normIns !== "translucent");
      }
      if (Number.isFinite(Number(snap.insulOpacity))) {
        const clamped = Math.max(10, Math.min(85, Math.round(Number(snap.insulOpacity))));
        this.sceneMgr.setInsulationOpacity(clamped / 100.0);
        const opSlider = document.getElementById("slider-insulation-opacity");
        if (opSlider) opSlider.value = String(clamped);
        const opVal = document.getElementById("insul-opacity-val");
        if (opVal) opVal.textContent = `${clamped}%`;
      }

      const leftPanel = document.getElementById("left-panel");
      const rightPanel = document.getElementById("right-panel");
      // Suppress 150ms panel width transition so sceneMgr.resize() immediately sees final collapsed layout
      if (leftPanel) {
        leftPanel.classList.add("resizing");
        leftPanel.classList.toggle("collapsed", !!snap.leftCollapsed);
        document.getElementById("resizer-left")?.classList.toggle("hidden", !!snap.leftCollapsed);
        void leftPanel.offsetWidth;
        leftPanel.classList.remove("resizing");
      }
      if (rightPanel) {
        rightPanel.classList.add("resizing");
        rightPanel.classList.toggle("collapsed", !!snap.rightCollapsed);
        document.getElementById("resizer-right")?.classList.toggle("hidden", !!snap.rightCollapsed);
        void rightPanel.offsetWidth;
        rightPanel.classList.remove("resizing");
      }

      const restoreTabGroup = (group, targetId) => {
        if (typeof targetId !== "string" || !/^[a-z0-9-]+$/i.test(targetId)) return;
        if (!document.querySelector(`.tab-btn[data-group="${group}"][data-target="${targetId}"]`)) return;
        document.querySelectorAll(`.tab-btn[data-group="${group}"]`).forEach((b) =>
          b.classList.toggle("active", b.dataset.target === targetId));
        document.querySelectorAll(`.tab-pane[data-group="${group}"]`).forEach((p) =>
          p.classList.toggle("active", p.id === targetId));
      };
      restoreTabGroup("left", snap.leftTab);
      restoreTabGroup("right", snap.rightTab);
      this.sceneMgr.resize();

      const currentExportId = this._getExportIdentity();
      const sameExportId = !!(snap.exportId && currentExportId && snap.exportId === currentExportId);
      const curOrigin = Array.isArray(this.store.baseOriginCad) && this.store.baseOriginCad.length === 3
        ? this.store.baseOriginCad
        : [0, 0, 0];
      const snapOrigin = Array.isArray(snap.baseOriginCad) && snap.baseOriginCad.length === 3
        ? snap.baseOriginCad
        : null;
      const curScale = Number(this.store.baseMetersPerUnit) || 0.001;
      const snapScale = Number(snap.baseMetersPerUnit) || curScale;
      const sameOrigin = !!snapOrigin &&
        Math.abs(Number(curOrigin[0]) * curScale - Number(snapOrigin[0]) * snapScale) < 1e-3 &&
        Math.abs(Number(curOrigin[1]) * curScale - Number(snapOrigin[1]) * snapScale) < 1e-3 &&
        Math.abs(Number(curOrigin[2]) * curScale - Number(snapOrigin[2]) * snapScale) < 1e-3;

      if (sameExportId || sameOrigin) {
        if (snap.sectionState && typeof snap.sectionState === "object") {
          this.sceneMgr.restoreSectionStateSnapshot(snap.sectionState);
          if (typeof snap.sectionShowGizmo === "boolean") {
            this.sceneMgr.sectionShowGizmo = snap.sectionShowGizmo;
          }
          if (this.sectionGizmo && typeof snap.sectionGizmoMode === "string") {
            this.sectionGizmo.setGizmoMode(snap.sectionGizmoMode);
          }
          this.sectionGizmo?.syncFromScene();
          this._syncSectionUIFromScene(false);
        }

        const desiredProj = (snap.projection === "orthographic" || snap.camera?.projection === "orthographic")
          ? "orthographic"
          : "perspective";
        const desiredOrthoH = Number.isFinite(Number(snap.orthoHalfHeight)) && Number(snap.orthoHalfHeight) > 0
          ? Number(snap.orthoHalfHeight)
          : (Number.isFinite(Number(snap.camera?.orthoHalfHeight)) && Number(snap.camera.orthoHalfHeight) > 0
            ? Number(snap.camera.orthoHalfHeight)
            : null);

        const cam = snap.camera;
        if (cam && Array.isArray(cam.position) && cam.position.length === 3 &&
            Array.isArray(cam.target) && cam.target.length === 3 &&
            cam.position.every(Number.isFinite) && cam.target.every(Number.isFinite)) {
          this.cameraCtrl._anim = null;
          if (desiredProj === "orthographic" && snap.cameraMode !== "walk") {
            if (typeof this.cameraCtrl.setProjectionMode === "function") {
              this.cameraCtrl.setProjectionMode("orthographic");
            }
          } else if (typeof this.cameraCtrl.setProjectionMode === "function" && this.sceneMgr.projectionMode !== "perspective") {
            this.cameraCtrl.setProjectionMode("perspective");
          }

          this.cameraCtrl.camera.position.set(cam.position[0], cam.position[1], cam.position[2]);
          this.cameraCtrl.target.set(cam.target[0], cam.target[1], cam.target[2]);

          const perspCam = this.sceneMgr.perspectiveCamera || this.cameraCtrl.camera;
          if (perspCam && perspCam.isPerspectiveCamera &&
              Number.isFinite(Number(cam.fov)) && Number(cam.fov) >= 10 && Number(cam.fov) <= 120) {
            perspCam.fov = Number(cam.fov);
            perspCam.updateProjectionMatrix();
          }
          if (this.sceneMgr.projectionMode === "orthographic" && desiredOrthoH !== null) {
            this.sceneMgr.orthoHalfHeight = desiredOrthoH;
            if (typeof this.sceneMgr.updateOrthoFrustum === "function") {
              this.sceneMgr.updateOrthoFrustum(desiredOrthoH);
            }
          }
          this.cameraCtrl._syncSphericalFromCamera();
          this.cameraCtrl._applyOrbitToCamera();
          this.cameraCtrl._syncWalkFromCamera();
        } else if (desiredProj === "orthographic" && snap.cameraMode !== "walk") {
          if (typeof this.cameraCtrl.setProjectionMode === "function") {
            this.cameraCtrl.setProjectionMode("orthographic");
          }
          if (desiredOrthoH !== null) {
            this.sceneMgr.orthoHalfHeight = desiredOrthoH;
            if (typeof this.sceneMgr.updateOrthoFrustum === "function") {
              this.sceneMgr.updateOrthoFrustum(desiredOrthoH);
            }
          }
        }

        if (snap.cameraMode === "walk" || snap.cameraMode === "orbit") {
          this.cameraCtrl.setMode(snap.cameraMode);
        }
        this._syncProjectionUI(this.sceneMgr.projectionMode);
        if (Number.isFinite(Number(snap.walkSpeed)) && Number(snap.walkSpeed) > 0) {
          this.cameraCtrl.setWalkSpeed(Number(snap.walkSpeed));
        }
        this.cameraCtrl.camera.updateMatrixWorld();
        this.cameraCtrl.camera.matrixWorldInverse.copy(this.cameraCtrl.camera.matrixWorld).invert();
      } else {
        this._syncSectionUIFromScene(false);
      }

      this._resizeRedlineCanvas();
      this._update3DOverlayPositions();
      this.sceneMgr.requestRender();

      const syncBtn = document.getElementById("btn-sync-topbar");
      if (syncBtn) {
        const modelChanged = !!(snap.exportId && currentExportId && snap.exportId !== currentExportId);
        const timeStr = new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
        const pinCount = this.reviewPins.length;
        const vpCount = this.viewpoints.length;
        syncBtn.textContent = modelChanged ? "New Model" : "Synced ✓";
        syncBtn.classList.add("synced");
        syncBtn.title = modelChanged
          ? `Synced new Plant 3D model export at ${timeStr} (${pinCount} pin(s), ${vpCount} view(s))`
          : `Synced at ${timeStr} (${pinCount} pin(s), ${vpCount} view(s)) — click to refresh from disk`;
        if (this._syncBtnResetTimer) clearTimeout(this._syncBtnResetTimer);
        this._syncBtnResetTimer = setTimeout(() => {
          this._syncBtnResetTimer = 0;
          const btn = document.getElementById("btn-sync-topbar");
          if (btn) {
            btn.textContent = "Sync";
            btn.classList.remove("synced");
          }
        }, 2500);
      }
      return true;
    }
  }

  /* ==================== BOOTLOADER ==================== */

  async function bootViewer() {
    // Scrub any pre-baked runtime DOM artifacts (e.g. if opened after browser Ctrl+S Save Page As)
    sanitizeHtmlDomTreeForCleanBoot(document, false);
    window.__P3D_INLINE_SAVE_CHUNKS__ = null;

    const store = new window.P3D.ModelStore();
    const canvas = document.getElementById("webgl-canvas");
    const vcCanvas = document.getElementById("viewcube-canvas");
    const sceneMgr = new window.P3D.SceneManager(canvas, store);
    const picker = new window.P3D.PickingEngine(sceneMgr, store);
    const cameraCtrl = new window.P3D.CameraController(sceneMgr, vcCanvas);
    const sectionGizmo = window.P3D.SectionGizmoController
      ? new window.P3D.SectionGizmoController(sceneMgr, cameraCtrl)
      : null;
    sceneMgr.sectionGizmo = sectionGizmo;
    const desktopBridge = new DesktopHostBridge();
    if (desktopBridge.isActive()) {
      document.documentElement.classList.add("desktop-host");
    }
    window.P3D.DesktopHostBridge = DesktopHostBridge;
    window.P3D_DESKTOP_BRIDGE = desktopBridge;
    const ui = new UIController(store, sceneMgr, picker, cameraCtrl, sectionGizmo, desktopBridge);

    window.P3D.app = { store, sceneMgr, picker, cameraCtrl, sectionGizmo, desktopBridge, ui };

    const overlay = document.getElementById("loading-overlay");
    const fill = document.getElementById("progress-fill");
    const txt = document.getElementById("progress-text");

    const setProgress = (pct, msg) => {
      if (fill) fill.style.width = `${Math.min(100, Math.max(5, pct))}%`;
      if (txt) txt.textContent = msg;
    };

    try {
      const boot = window.__P3D_BOOT__ || { mode: "inline", chunks: [] };
      if (Array.isArray(boot.worldOriginCad) && typeof store.setFixedBaseOrigin === "function") {
        store.setFixedBaseOrigin(boot.worldOriginCad, boot.sourceUnit);
      }
      const embeddedAppended = Array.isArray(window.__P3D_APPENDED_BOOT__)
        ? window.__P3D_APPENDED_BOOT__.filter((p) => p && typeof p.b64 === "string" && p.b64.length > 0)
        : [];
      let baseEmbeddedChars = 0;

      if (boot.mode === "desktop") {
        const total = Math.max(0, parseInt(boot.totalChunks, 10) || 0);
        const appendedCount = Math.max(0, parseInt(boot.appendedCount, 10) || 0);
        const totalSteps = Math.max(1, total + appendedCount);

        for (let i = 0; i < total; i++) {
          setProgress(((i + 0.4) / totalSteps) * 100, `Streaming binary chunk ${i + 1} of ${total}...`);
          const ab = await desktopBridge.fetchChunk(i);
          const delta = await store.loadArrayBufferPackage(
            ab,
            i === 0 ? (boot.modelTitle || undefined) : undefined,
            i === 0 ? { fallbackOnly: true } : undefined
          );
          sceneMgr.appendChunkDelta(delta, i === total - 1 && appendedCount === 0);
        }

        for (let i = 0; i < appendedCount; i++) {
          setProgress(((total + i + 0.4) / totalSteps) * 100, `Streaming appended area ${i + 1} of ${appendedCount}...`);
          const { arrayBuffer, title } = await desktopBridge.fetchAppended(i);
          const delta = await store.loadArrayBufferPackage(arrayBuffer, title);
          sceneMgr.appendChunkDelta(delta, i === appendedCount - 1);
        }

        const initialReview = await desktopBridge.fetchReview();
        if (initialReview) {
          ui._writeEmbeddedReviewScript(document, initialReview);
        }
      } else if (boot.mode === "inline" && Array.isArray(boot.chunks)) {
        const total = boot.chunks.length;
        for (let i = 0; i < total; i++) {
          setProgress(((i + 0.5) / total) * 100, `Decoding 3D geometry chunk ${i + 1} of ${total}...`);
          await new Promise((r) => setTimeout(r, 5));
          const b64 = boot.chunks[i];
          if (typeof b64 === "string") baseEmbeddedChars += b64.length;
          const delta = await store.loadBase64Chunk(
            b64,
            i === 0 ? (boot.modelTitle || undefined) : undefined,
            i === 0 ? { fallbackOnly: true } : undefined
          );
          sceneMgr.appendChunkDelta(delta, i === total - 1 && embeddedAppended.length === 0);
          boot.chunks[i] = null; // Free base64 string memory
        }
        ui.setBaseEmbeddedChars(baseEmbeddedChars);
      } else if (boot.mode === "chunked" && Array.isArray(boot.chunkFiles)) {
        const total = boot.chunkFiles.length;
        const cachedChunks = [];
        let totalChars = 0;
        let canCache = true;
        for (let i = 0; i < total; i++) {
          setProgress(((i + 0.3) / total) * 100, `Loading offline chunk ${i + 1} of ${total}...`);
          const b64 = await loadExternalScriptChunk(boot.chunkFiles[i], i);
          if (canCache) {
            totalChars += b64.length;
            if (totalChars <= MAX_INLINE_CHUNKED_SAVE_CHARS) {
              cachedChunks.push(b64);
            } else {
              canCache = false;
              cachedChunks.length = 0;
            }
          }
          const delta = await store.loadBase64Chunk(
            b64,
            i === 0 ? (boot.modelTitle || undefined) : undefined,
            i === 0 ? { fallbackOnly: true } : undefined
          );
          sceneMgr.appendChunkDelta(delta, i === total - 1 && embeddedAppended.length === 0);
        }
        if (canCache && cachedChunks.length === total) {
          window.__P3D_INLINE_SAVE_CHUNKS__ = cachedChunks;
          baseEmbeddedChars = totalChars;
        }
        ui.setBaseEmbeddedChars(baseEmbeddedChars);
      }

      // Replay any appended .p3dweb packages embedded inside this HTML (e.g. from Save HTML with Markups)
      if (embeddedAppended.length > 0) {
        for (let i = 0; i < embeddedAppended.length; i++) {
          const pkg = embeddedAppended[i];
          setProgress(
            90 + ((i + 0.5) / embeddedAppended.length) * 10,
            `Loading embedded appended model ${i + 1} of ${embeddedAppended.length}...`
          );
          await new Promise((r) => setTimeout(r, 5));
          const delta = await store.loadBase64Chunk(pkg.b64, pkg.title || undefined);
          sceneMgr.appendChunkDelta(delta, i === embeddedAppended.length - 1);
          ui.registerEmbeddedAppendedPackage(pkg.title || delta.model?.title || `Appended ${i + 1}`, pkg.b64);
          pkg.b64 = null;
        }
        window.__P3D_APPENDED_BOOT__ = null;
      }

      ui.onModelDataUpdated(true);

      // Restore persisted Viewpoints, 3D Review Pins, Comments & Redline Markups
      // (prefers freshest of embedded HTML data vs per-model localStorage)
      const pendingSyncSnap = ui._peekSyncViewSnapshot();
      ui.restorePersistedReviewSession({ preserveViewForSync: !!pendingSyncSnap });

      // Restore viewing state after a shared-folder Sync reload (one-shot, 60s TTL)
      ui._restoreSyncViewStateIfPresent();
    } catch (err) {
      console.error(err);
      setProgress(100, "Error loading model: " + err.message);
      return;
    }

    if (overlay) overlay.style.display = "none";

    // Reset FPS measurement window after initial chunk loading completes
    ui.setFpsCap(typeof ui.targetFps === "number" ? ui.targetFps : 15, false);

    // On-Demand / Idle-Aware WebGL2 Render Loop:
    // - Renders at native VSync (Auto) or drift-compensated 15 / 30 / 60 FPS lock while active
    // - Uses 0% GPU & 0% CPU when completely idle (stops scheduling rAF until an event calls requestRender())
    // - Schedules one full-resolution settle frame 260ms after interaction stops
    let rafId = 0;
    let lastRenderTime = performance.now();
    let nextRenderTime = lastRenderTime;
    let settleTimer = 0;
    let backToBackScheduled = false;

    function isContinuouslyAnimating() {
      return (
        cameraCtrl._anim !== null ||
        (cameraCtrl.mode === "walk" &&
          cameraCtrl.keysPressed.size > 0 &&
          (!cameraCtrl._isTextInputFocused || !cameraCtrl._isTextInputFocused()))
      );
    }

    function scheduleFrame(isContinuation = false) {
      if (isContinuation) backToBackScheduled = true;
      if (rafId !== 0) return;
      rafId = requestAnimationFrame(animate);
    }

    function scheduleSettleRender(delayMs = 260) {
      if (settleTimer) clearTimeout(settleTimer);
      settleTimer = setTimeout(() => {
        settleTimer = 0;
        if (!cameraCtrl.isInteracting()) {
          sceneMgr.restoreMotionCulledParts();
          if (sceneMgr.currentPixelRatio < sceneMgr.basePixelRatio) {
            sceneMgr.currentPixelRatio = sceneMgr.basePixelRatio;
            sceneMgr.renderer.setPixelRatio(sceneMgr.currentPixelRatio);
            sceneMgr.resize();
          }
          sceneMgr.requestRender();
        }
      }, delayMs);
    }

    sceneMgr._onRequestRender = () => scheduleFrame(false);
    cameraCtrl.onInteractionEnd = () => scheduleSettleRender(40);
    document.addEventListener("visibilitychange", () => {
      if (!document.hidden) sceneMgr.requestRender();
    });
    canvas.addEventListener("webglcontextrestored", () => {
      sceneMgr.requestRender();
    });

    function animate(now) {
      rafId = 0;
      const continuous = isContinuouslyAnimating();
      if (!sceneMgr._needsRender && !continuous) {
        backToBackScheduled = false;
        return; // Completely idle: 0% GPU / 0% CPU
      }

      const fpsCap = ui.targetFps; // 0 = Auto (VSync), 15 / 30 / 60 = FPS lock
      if (fpsCap > 0) {
        const targetIntervalMs = 1000.0 / fpsCap;
        if (now < nextRenderTime - 4.0) {
          scheduleFrame(backToBackScheduled);
          return;
        }
        nextRenderTime += targetIntervalMs;
        if (now > nextRenderTime + targetIntervalMs || nextRenderTime > now + targetIntervalMs * 2.0) {
          nextRenderTime = now + targetIntervalMs;
        }
      }

      const wasBackToBack = backToBackScheduled;
      backToBackScheduled = false;

      const elapsedMs = Math.max(1.0, now - lastRenderTime);
      const maxDt = wasBackToBack ? 0.15 : (fpsCap > 0 ? Math.min(0.05, 1.0 / fpsCap) : 0.02);
      const dt = Math.min(maxDt, elapsedMs * 0.001);
      lastRenderTime = now;

      sceneMgr._needsRender = false;
      const t0 = performance.now();
      cameraCtrl.update(dt);
      const interacting = cameraCtrl.isInteracting ? cameraCtrl.isInteracting() : false;
      sceneMgr.updateMotionSmallPartCulling(interacting);
      if (sectionGizmo) sectionGizmo.updateScaleForCamera();
      sceneMgr.render();
      const renderCostMs = performance.now() - t0;
      ui.updateFrame(renderCostMs, wasBackToBack);

      if (interacting) {
        scheduleSettleRender(260);
      }

      if (sceneMgr._needsRender || isContinuouslyAnimating()) {
        scheduleFrame(true);
      }
    }

    sceneMgr.requestRender();
  }

  function loadExternalScriptChunk(srcPath, expectedIdx) {
    return new Promise((resolve, reject) => {
      window.__P3D_RECEIVE_CHUNK__ = (idx, b64) => {
        resolve(b64);
      };
      const script = document.createElement("script");
      script.src = srcPath;
      script.onload = () => {
        script.remove();
      };
      script.onerror = () => {
        reject(new Error(`Failed to load chunk script: ${srcPath}`));
      };
      document.head.appendChild(script);
    });
  }

  window.addEventListener("DOMContentLoaded", bootViewer);
})();
