(function () {
  "use strict";

  const WALK_KEY_CODES = new Set([
    "KeyW", "KeyA", "KeyS", "KeyD",
    "KeyQ", "KeyE", "KeyC",
    "Space", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
    "PageUp", "PageDown"
  ]);

  const WALK_KEY_BY_NAME = {
    w: "KeyW",
    a: "KeyA",
    s: "KeyS",
    d: "KeyD",
    q: "KeyQ",
    e: "KeyE",
    c: "KeyC",
    " ": "Space",
    arrowup: "ArrowUp",
    arrowdown: "ArrowDown",
    arrowleft: "ArrowLeft",
    arrowright: "ArrowRight",
    pageup: "PageUp",
    pagedown: "PageDown"
  };

  const WORLD_UP = new THREE.Vector3(0, 1, 0);
  const MAX_PIVOT_ORBIT_ELEV = (88 * Math.PI) / 180;
  const ORBIT_PIVOT_DRAG_THRESHOLD_PX = 2.5;

  class CameraController {
    constructor(sceneMgr, viewCubeCanvas) {
      this.sceneMgr = sceneMgr;
      this.domElement = sceneMgr.canvas;
      this.viewCubeCanvas = viewCubeCanvas;
      this.vcCtx = viewCubeCanvas ? viewCubeCanvas.getContext("2d") : null;

      this.mode = "orbit"; // "orbit" | "walk"
      this.target = new THREE.Vector3(0, 0, 0);

      // Optional callbacks for UI synchronization and interactive 3D gizmos
      this.onModeChange = null;
      this.onWalkSpeedChange = null;
      this.onBeforePointerDown = null;
      this.onInteractionEnd = null;
      this.onUserCameraManipulate = null;
      this.onProjectionChange = null;
      this.onPickOrbitPivot = null;
      this.onOrbitPivotChange = null;

      // Spherical coordinates for Orbit mode
      this.spherical = new THREE.Spherical(30, Math.PI / 3, Math.PI / 4);

      // First-person Euler angles for Walk mode (YXZ order)
      this.walkYaw = 0;
      this.walkPitch = 0;
      this.walkSpeed = 8.0; // meters per second
      this.keysPressed = new Set();
      this._shiftHeld = false;

      // Mouse / Touch interaction tracking
      this._isDragging = false;
      this._dragButton = -1;
      this._startX = 0;
      this._startY = 0;
      this._lastX = 0;
      this._lastY = 0;
      this._movedDistance = 0;
      this._lastWheelTime = 0;

      // Cursor-pivot orbit drag state (lazy-picked once drag >= 2.5px)
      this._orbitPivotState = null;
      this._orbitPivotChecked = false;

      // Smooth camera transition animation
      this._anim = null;

      // ViewCube clickable face polygons
      this._vcPolygons = [];

      this._bindEvents();
      this._syncSphericalFromCamera();
      this._syncWalkFromCamera();
    }

    get camera() {
      return this.sceneMgr.camera;
    }

    setProjectionMode(mode) {
      const normalized = mode === "orthographic" ? "orthographic" : "perspective";
      if (normalized === "orthographic" && this.mode === "walk") {
        this.setMode("orbit");
      }
      this._anim = null;
      this._clearOrbitPivot();
      const activeMode = this.sceneMgr.setProjectionMode(normalized, this.target);
      this._syncSphericalFromCamera();
      this._syncWalkFromCamera();
      if (this.onProjectionChange) this.onProjectionChange(activeMode);
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
      return activeMode;
    }

    toggleProjectionMode() {
      const next = this.sceneMgr.projectionMode === "orthographic" ? "perspective" : "orthographic";
      return this.setProjectionMode(next);
    }

    _clearOrbitPivot() {
      const hadPivot = this._orbitPivotState !== null;
      this._orbitPivotState = null;
      this._orbitPivotChecked = false;
      if (hadPivot && this.onOrbitPivotChange) {
        this.onOrbitPivotChange(null);
      }
    }

    _beginOrbitPivotAt(clientX, clientY) {
      this._orbitPivotChecked = true;
      if (!this.onPickOrbitPivot) return false;
      const picked = this.onPickOrbitPivot(clientX, clientY);
      if (!picked || !Number.isFinite(picked.x) || !Number.isFinite(picked.y) || !Number.isFinite(picked.z)) {
        return false;
      }

      const pivot = picked.clone();
      const cam = this.camera;
      cam.updateMatrixWorld();

      const startCamPos = cam.position.clone();
      const startTarget = this.target.clone();
      const camOffset = startCamPos.clone().sub(pivot);
      const targetOffset = startTarget.clone().sub(pivot);

      let viewBack = startCamPos.clone().sub(startTarget);
      if (viewBack.lengthSq() < 1e-10) {
        const fwd = new THREE.Vector3();
        cam.getWorldDirection(fwd);
        viewBack = fwd.negate();
      }
      if (viewBack.lengthSq() < 1e-10) viewBack.set(0, 0, 1);
      else viewBack.normalize();

      const startElev = Math.asin(Math.max(-1, Math.min(1, viewBack.y)));
      const minElev = Math.min(-MAX_PIVOT_ORBIT_ELEV, startElev);
      const maxElev = Math.max(MAX_PIVOT_ORBIT_ELEV, startElev);

      const startRight = new THREE.Vector3();
      const tmpUp = new THREE.Vector3();
      const tmpBack = new THREE.Vector3();
      cam.matrixWorld.extractBasis(startRight, tmpUp, tmpBack);
      startRight.y = 0;
      if (startRight.lengthSq() < 1e-8) startRight.set(1, 0, 0);
      else startRight.normalize();

      this._orbitPivotState = {
        pivot,
        startCamPos,
        startTarget,
        camOffset,
        targetOffset,
        startRight,
        startElev,
        minElev,
        maxElev,
        totalDx: 0,
        totalDy: 0
      };

      if (this.onOrbitPivotChange) {
        this.onOrbitPivotChange(pivot.clone());
      }
      return true;
    }

    _applyOrbitPivotDelta(dx, dy) {
      const st = this._orbitPivotState;
      if (!st) return;

      st.totalDx += dx;
      st.totalDy += dy;

      const rawElev = st.startElev + st.totalDy * 0.0065;
      const clampedElev = Math.max(st.minElev, Math.min(st.maxElev, rawElev));
      const effectiveDeltaElev = clampedElev - st.startElev;
      st.totalDy = effectiveDeltaElev / 0.0065;

      const qPitch = new THREE.Quaternion().setFromAxisAngle(st.startRight, -effectiveDeltaElev);
      const qYaw = new THREE.Quaternion().setFromAxisAngle(WORLD_UP, -st.totalDx * 0.0065);
      const q = qYaw.multiply(qPitch);

      const cam = this.camera;
      cam.position.copy(st.camOffset).applyQuaternion(q).add(st.pivot);
      this.target.copy(st.targetOffset).applyQuaternion(q).add(st.pivot);
      cam.up.set(0, 1, 0);
      cam.lookAt(this.target);
      this._syncSphericalFromCamera();
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    setMode(newMode) {
      const normalized = newMode === "walk" ? "walk" : "orbit";
      if (normalized === "walk" && this.sceneMgr.projectionMode === "orthographic") {
        this.setProjectionMode("perspective");
      }
      if (normalized === this.mode) {
        if (this.mode === "walk") this._syncWalkFromCamera();
        else this._syncSphericalFromCamera();
        if (this.onModeChange) this.onModeChange(this.mode);
        return;
      }
      this.mode = normalized;
      this._anim = null;
      this._clearOrbitPivot();
      const forward = new THREE.Vector3();
      this.camera.getWorldDirection(forward);

      if (this.mode === "walk") {
        this._syncWalkFromCamera();
      } else {
        const hadKeys = this.keysPressed.size > 0;
        this.keysPressed.clear();
        this._shiftHeld = false;
        const dist = Math.max(2.0, this.camera.position.distanceTo(this.target));
        this.target.copy(this.camera.position).addScaledVector(forward, dist);
        this._syncSphericalFromCamera();
        if (hadKeys && this.onInteractionEnd) this.onInteractionEnd();
      }
      if (this.onModeChange) this.onModeChange(this.mode);
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    setWalkSpeed(speedMetersPerSec) {
      if (!Number.isFinite(speedMetersPerSec)) return;
      this.walkSpeed = Math.max(0.1, Math.min(500, speedMetersPerSec));
      if (this.onWalkSpeedChange) this.onWalkSpeedChange(this.walkSpeed);
    }

    adjustWalkSpeedByWheel(deltaY) {
      if (!Number.isFinite(deltaY) || deltaY === 0) return;
      const factor = deltaY < 0 ? 1.18 : 0.85;
      this.setWalkSpeed(this.walkSpeed * factor);
    }

    _resolveWalkKey(e) {
      if (e && WALK_KEY_CODES.has(e.code)) return e.code;
      const key = e && typeof e.key === "string" ? e.key.toLowerCase() : "";
      return WALK_KEY_BY_NAME[key] || null;
    }

    _syncWalkFromCamera() {
      const forward = new THREE.Vector3();
      this.camera.getWorldDirection(forward);
      this.walkPitch = Math.asin(Math.max(-0.99, Math.min(0.99, forward.y)));
      this.walkYaw = Math.atan2(-forward.x, -forward.z);
    }

    _isTextInputFocused() {
      const el = document.activeElement;
      if (!el) return false;
      if (el.isContentEditable) return true;
      const tag = el.tagName;
      if (tag === "TEXTAREA") return true;
      if (tag === "INPUT") {
        const t = (el.type || "text").toLowerCase();
        return ![
          "checkbox", "radio", "range", "color",
          "button", "submit", "reset", "file"
        ].includes(t);
      }
      return false;
    }

    _syncSphericalFromCamera() {
      const offset = new THREE.Vector3().subVectors(this.camera.position, this.target);
      this.spherical.setFromVector3(offset);
      this.spherical.phi = Math.max(0.02, Math.min(Math.PI - 0.02, this.spherical.phi));
      this.spherical.radius = Math.max(0.1, this.spherical.radius);
    }

    _applyOrbitToCamera() {
      const offset = new THREE.Vector3().setFromSpherical(this.spherical);
      this.camera.position.copy(this.target).add(offset);
      this.camera.up.set(0, 1, 0);
      this.camera.lookAt(this.target);
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    _applyWalkToCamera() {
      const euler = new THREE.Euler(this.walkPitch, this.walkYaw, 0, "YXZ");
      this.camera.quaternion.setFromEuler(euler);
      const forward = new THREE.Vector3(0, 0, -1).applyQuaternion(this.camera.quaternion);
      this.target.copy(this.camera.position).addScaledVector(forward, 5.0);
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    fitToBounds(minVec, maxVec, viewPreset) {
      const bMin = minVec || this.sceneMgr.sceneBoundsGl.min;
      const bMax = maxVec || this.sceneMgr.sceneBoundsGl.max;

      const center = new THREE.Vector3().addVectors(bMin, bMax).multiplyScalar(0.5);
      const size = new THREE.Vector3().subVectors(bMax, bMin);
      const maxDim = Math.max(1.0, size.length());
      const persp = this.sceneMgr.perspectiveCamera;
      const fovRad = ((persp ? persp.fov : 45) * Math.PI) / 180;
      const dist = Math.max(1.5, (maxDim * 0.58) / Math.tan(fovRad * 0.5));

      let dir = new THREE.Vector3(1, 0.72, 1).normalize();
      if (viewPreset === "TOP") dir.set(0, 1, 0.001).normalize();
      else if (viewPreset === "BOTTOM") dir.set(0, -1, 0.001).normalize();
      else if (viewPreset === "FRONT" || viewPreset === "SOUTH") dir.set(0, 0, 1);
      else if (viewPreset === "BACK" || viewPreset === "NORTH") dir.set(0, 0, -1);
      else if (viewPreset === "RIGHT" || viewPreset === "EAST") dir.set(1, 0, 0);
      else if (viewPreset === "LEFT" || viewPreset === "WEST") dir.set(-1, 0, 0);
      else if (viewPreset === "ISO") dir.set(1, 0.72, 1).normalize();
      else if (!viewPreset) {
        // Keep current viewing angle if valid
        const curDir = new THREE.Vector3().subVectors(this.camera.position, this.target);
        if (curDir.lengthSq() > 1e-4) dir = curDir.normalize();
      }

      if (persp) {
        persp.near = Math.max(0.02, maxDim * 0.00025);
        persp.far = Math.max(2000, maxDim * 18);
        persp.updateProjectionMatrix();
      }

      let destOrthoHalfHeight = null;
      if (this.camera.isOrthographicCamera) {
        const aspect = Math.max(0.05, persp ? persp.aspect : 1);
        let halfH = Math.max(0.5, maxDim * 0.56);
        if (aspect < 1) {
          halfH = halfH / aspect;
        }
        destOrthoHalfHeight = Math.max(0.05, Math.min(50000, halfH));
        const ortho = this.sceneMgr.orthoCamera;
        if (ortho) {
          ortho.near = -Math.max(2000, maxDim * 2, dist * 1.5);
          ortho.far = Math.max(5000, maxDim * 6, dist * 3);
          ortho.updateProjectionMatrix();
        }
      }

      const destPos = center.clone().addScaledVector(dir, dist);
      this.flyToState(destPos, center, 280, destOrthoHalfHeight);
    }

    setPresetOrientation(presetName) {
      const dist = Math.max(1.0, this.camera.position.distanceTo(this.target));
      let dir = new THREE.Vector3(1, 0.72, 1).normalize();
      if (presetName === "TOP") dir.set(0, 1, 0.0005).normalize();
      else if (presetName === "BOTTOM") dir.set(0, -1, 0.0005).normalize();
      else if (presetName === "FRONT" || presetName === "SOUTH") dir.set(0, 0, 1);
      else if (presetName === "BACK" || presetName === "NORTH") dir.set(0, 0, -1);
      else if (presetName === "RIGHT" || presetName === "EAST") dir.set(1, 0, 0);
      else if (presetName === "LEFT" || presetName === "WEST") dir.set(-1, 0, 0);
      else if (presetName === "ISO") dir.set(1, 0.72, 1).normalize();

      const destPos = this.target.clone().addScaledVector(dir, dist);
      this.flyToState(destPos, this.target.clone(), 250);
    }

    flyToState(destPos, destTarget, durationMs = 280, destOrthoHalfHeight = null) {
      // Preserve current navigation mode (never force-exit Walk mode on Fit/Zoom/ViewCube/Viewpoint!)
      this._anim = {
        startPos: this.camera.position.clone(),
        startTarget: this.target.clone(),
        endPos: destPos.clone(),
        endTarget: destTarget.clone(),
        startOrthoHalfHeight: this.sceneMgr.orthoHalfHeight,
        endOrthoHalfHeight: (Number.isFinite(destOrthoHalfHeight) && destOrthoHalfHeight > 0)
          ? destOrthoHalfHeight
          : null,
        startTime: performance.now(),
        duration: Math.max(10, durationMs)
      };
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    getCameraState() {
      const persp = this.sceneMgr.perspectiveCamera;
      return {
        position: [this.camera.position.x, this.camera.position.y, this.camera.position.z],
        target: [this.target.x, this.target.y, this.target.z],
        fov: persp ? persp.fov : (this.camera.fov || 45),
        projection: this.sceneMgr.projectionMode || "perspective",
        orthoHalfHeight: this.sceneMgr.orthoHalfHeight
      };
    }

    restoreCameraState(state) {
      if (!state || !state.position || !state.target) return;
      const targetProj = state.projection === "orthographic" ? "orthographic" : "perspective";
      if (this.sceneMgr.projectionMode !== targetProj) {
        this.setProjectionMode(targetProj);
      }
      if (Number.isFinite(Number(state.fov)) && Number(state.fov) >= 10 && Number(state.fov) <= 120) {
        const persp = this.sceneMgr.perspectiveCamera;
        if (persp) {
          persp.fov = Number(state.fov);
          persp.updateProjectionMatrix();
        }
      }
      const destPos = new THREE.Vector3(...state.position);
      const destTarget = new THREE.Vector3(...state.target);
      let destHalfH = null;
      if (targetProj === "orthographic") {
        const destDist = Math.max(0.15, destPos.distanceTo(destTarget));
        if (Number.isFinite(Number(state.orthoHalfHeight)) && Number(state.orthoHalfHeight) > 0) {
          destHalfH = Number(state.orthoHalfHeight);
        } else {
          const persp = this.sceneMgr.perspectiveCamera;
          destHalfH = destDist * Math.tan((((persp ? persp.fov : 45) * Math.PI) / 360));
        }
        const ortho = this.sceneMgr.orthoCamera;
        if (ortho) {
          ortho.near = Math.min(ortho.near, -Math.max(2000, destDist * 1.5));
          ortho.far = Math.max(ortho.far, 5000, destDist * 3);
          ortho.updateProjectionMatrix();
        }
      }
      this.flyToState(destPos, destTarget, 300, destHalfH);
    }

    update(dtSeconds) {
      // 1. Handle smooth camera transition (works in BOTH Orbit and Walk modes)
      if (this._anim) {
        const now = performance.now();
        let t = Math.min(1.0, (now - this._anim.startTime) / this._anim.duration);
        // Smooth easeOutCubic
        const ease = 1 - Math.pow(1 - t, 3);
        this.camera.position.lerpVectors(this._anim.startPos, this._anim.endPos, ease);
        this.target.lerpVectors(this._anim.startTarget, this._anim.endTarget, ease);
        if (this.camera.isOrthographicCamera && this._anim.endOrthoHalfHeight !== null) {
          const nextHalfH = this._anim.startOrthoHalfHeight +
            (this._anim.endOrthoHalfHeight - this._anim.startOrthoHalfHeight) * ease;
          this.sceneMgr.updateOrthoFrustum(nextHalfH);
        }
        this._syncSphericalFromCamera();
        this._applyOrbitToCamera();
        this._syncWalkFromCamera();
        if (t >= 1.0) this._anim = null;
      }

      // 2. Handle WASD + Q/E Walk / Fly movement (synchronized 1:1 speed across horizontal and vertical axes)
      if (this.mode === "walk" && this.keysPressed.size > 0 && !this._isTextInputFocused()) {
        const mult = (this._shiftHeld || this.keysPressed.has("ShiftLeft") || this.keysPressed.has("ShiftRight")) ? 3.0 : 1.0;
        const step = this.walkSpeed * mult * dtSeconds;

        const forward = new THREE.Vector3(0, 0, -1).applyQuaternion(this.camera.quaternion);
        const right = new THREE.Vector3(1, 0, 0).applyQuaternion(this.camera.quaternion);
        const up = new THREE.Vector3(0, 1, 0);
        const moveDir = new THREE.Vector3();

        if (this.keysPressed.has("KeyW") || this.keysPressed.has("ArrowUp")) {
          moveDir.add(forward);
        }
        if (this.keysPressed.has("KeyS") || this.keysPressed.has("ArrowDown")) {
          moveDir.sub(forward);
        }
        if (this.keysPressed.has("KeyD") || this.keysPressed.has("ArrowRight")) {
          moveDir.add(right);
        }
        if (this.keysPressed.has("KeyA") || this.keysPressed.has("ArrowLeft")) {
          moveDir.sub(right);
        }
        if (this.keysPressed.has("KeyE") || this.keysPressed.has("Space") || this.keysPressed.has("PageUp")) {
          moveDir.add(up);
        }
        if (this.keysPressed.has("KeyQ") || this.keysPressed.has("KeyC") || this.keysPressed.has("PageDown")) {
          moveDir.sub(up);
        }
        if (moveDir.lengthSq() > 1e-8) {
          moveDir.normalize();
          this.camera.position.addScaledVector(moveDir, step);
          this._anim = null;
          if (this.onUserCameraManipulate) this.onUserCameraManipulate();
          this._applyWalkToCamera();
        }
      }

      // 3. Render interactive 3D ViewCube
      if (this.vcCtx) {
        this._renderViewCube();
      }
    }

    wasClickWithoutDrag() {
      return this._movedDistance < 5;
    }

    isInteracting() {
      return !!(
        this._isDragging ||
        this._anim !== null ||
        this.keysPressed.size > 0 ||
        (performance.now() - this._lastWheelTime < 220)
      );
    }

    _bindEvents() {
      const el = this.domElement;
      el.addEventListener("contextmenu", (e) => e.preventDefault());

      el.addEventListener("mousedown", (e) => {
        // Release focus from side-panel inputs/selects/buttons so Walk WASD works immediately on viewport return
        const activeEl = document.activeElement;
        if (activeEl && activeEl !== el && activeEl !== document.body && typeof activeEl.blur === "function") {
          activeEl.blur();
        }

        // Allow interactive 3D widgets (e.g., Section Gizmo) to claim this pointer drag before camera moves
        if (this.onBeforePointerDown && this.onBeforePointerDown(e)) {
          this._isDragging = false;
          this._dragButton = -1;
          this._movedDistance = 999;
          return;
        }

        this._isDragging = true;
        this._dragButton = e.button;
        this._startX = e.clientX;
        this._startY = e.clientY;
        this._lastX = e.clientX;
        this._lastY = e.clientY;
        this._movedDistance = 0;
        this._anim = null;
        this._clearOrbitPivot();
      });

      window.addEventListener("mousemove", (e) => {
        if (!this._isDragging) return;
        const dx = e.clientX - this._lastX;
        const dy = e.clientY - this._lastY;
        this._lastX = e.clientX;
        this._lastY = e.clientY;
        this._movedDistance += Math.hypot(dx, dy);
        if (this._movedDistance > 1.5 && this.onUserCameraManipulate) {
          this.onUserCameraManipulate();
        }

        if (this.mode === "walk") {
          this.walkYaw -= dx * 0.0038;
          this.walkPitch = Math.max(-1.52, Math.min(1.52, this.walkPitch - dy * 0.0038));
          this._applyWalkToCamera();
          return;
        }

        const isPan = this._dragButton === 1 || this._dragButton === 2 || e.shiftKey;
        if (!isPan && this._dragButton === 0) {
          // Orbit: defer cursor-pivot GPU pick until drag >= 2.5 px so clicks incur 0 extra picks
          if (!this._orbitPivotChecked) {
            if (this._movedDistance < ORBIT_PIVOT_DRAG_THRESHOLD_PX) return;
            this._beginOrbitPivotAt(this._startX, this._startY);
          }

          if (this._orbitPivotState) {
            this._applyOrbitPivotDelta(dx, dy);
          } else {
            this.spherical.theta -= dx * 0.0065;
            this.spherical.phi = Math.max(0.02, Math.min(Math.PI - 0.02, this.spherical.phi - dy * 0.0065));
            this._applyOrbitToCamera();
          }
        } else {
          // Pan (1:1 pixel-locked in both Perspective and Orthographic)
          if (this._orbitPivotState || this._orbitPivotChecked) {
            this._clearOrbitPivot();
          }
          const rect = el.getBoundingClientRect();
          const cam = this.camera;
          const worldHeight = cam.isOrthographicCamera
            ? (this.sceneMgr.orthoHalfHeight * 2)
            : (2 * this.spherical.radius * Math.tan((cam.fov * Math.PI) / 360));
          const panScale = worldHeight / Math.max(100, rect.height);

          const right = new THREE.Vector3(1, 0, 0).applyQuaternion(cam.quaternion);
          const up = new THREE.Vector3(0, 1, 0).applyQuaternion(cam.quaternion);

          this.target.addScaledVector(right, -dx * panScale);
          this.target.addScaledVector(up, dy * panScale);
          this._applyOrbitToCamera();
        }
      });

      window.addEventListener("mouseup", () => {
        const wasDragging = this._isDragging;
        this._isDragging = false;
        this._dragButton = -1;
        this._clearOrbitPivot();
        if (wasDragging) {
          this._syncSphericalFromCamera();
          if (this.onInteractionEnd) this.onInteractionEnd();
        }
      });

      el.addEventListener("wheel", (e) => {
        e.preventDefault();
        this._anim = null;
        this._lastWheelTime = performance.now();
        if (this.mode === "walk") {
          this.adjustWalkSpeedByWheel(e.deltaY);
          return;
        }
        if (this.onUserCameraManipulate) this.onUserCameraManipulate();

        const zoomFactor = e.deltaY < 0 ? 0.86 : 1.16;
        const rect = el.getBoundingClientRect();
        const cam = this.camera;

        if (cam.isOrthographicCamera) {
          const oldHalfH = this.sceneMgr.orthoHalfHeight;
          const newHalfH = Math.max(0.05, Math.min(50000, oldHalfH * zoomFactor));
          const persp = this.sceneMgr.perspectiveCamera;
          const aspect = Math.max(
            0.05,
            (persp && Number.isFinite(persp.aspect) && persp.aspect > 0)
              ? persp.aspect
              : (rect.width / Math.max(1, rect.height))
          );
          if (rect.width > 0 && rect.height > 0) {
            const ndcX = ((e.clientX - rect.left) / rect.width) * 2 - 1;
            const ndcY = -((e.clientY - rect.top) / rect.height) * 2 + 1;
            const oldHalfW = oldHalfH * aspect;
            const newHalfW = newHalfH * aspect;
            const right = new THREE.Vector3(1, 0, 0).applyQuaternion(cam.quaternion);
            const up = new THREE.Vector3(0, 1, 0).applyQuaternion(cam.quaternion);
            this.target.addScaledVector(right, ndcX * (oldHalfW - newHalfW));
            this.target.addScaledVector(up, ndcY * (oldHalfH - newHalfH));
          }
          this.sceneMgr.updateOrthoFrustum(newHalfH);
          this._applyOrbitToCamera();
          return;
        }

        const oldRadius = this.spherical.radius;
        const newRadius = Math.max(0.15, Math.min(50000, oldRadius * zoomFactor));

        // Subtle zoom-toward-cursor shift (Navisworks style)
        if (e.deltaY < 0 && rect.width > 0 && rect.height > 0) {
          const ndcX = ((e.clientX - rect.left) / rect.width) * 2 - 1;
          const ndcY = -((e.clientY - rect.top) / rect.height) * 2 + 1;
          const ray = new THREE.Raycaster();
          ray.setFromCamera(new THREE.Vector2(ndcX, ndcY), cam);
          const pointAtTargetDist = ray.ray.origin.clone().addScaledVector(ray.ray.direction, oldRadius);
          this.target.lerp(pointAtTargetDist, 0.14);
        }

        this.spherical.radius = newRadius;
        this._applyOrbitToCamera();
      }, { passive: false });

      // Touch support for tablets & phones
      let lastTouchDist = 0;
      el.addEventListener("touchstart", (e) => {
        if (e.touches.length === 1) {
          const t = e.touches[0];
          if (this.onBeforePointerDown && this.onBeforePointerDown({ button: 0, clientX: t.clientX, clientY: t.clientY, isTouch: true })) {
            this._isDragging = false;
            this._movedDistance = 999;
            return;
          }
          this._isDragging = true;
          this._dragButton = 0;
          this._startX = t.clientX;
          this._startY = t.clientY;
          this._lastX = t.clientX;
          this._lastY = t.clientY;
          this._movedDistance = 0;
          this._anim = null;
          this._clearOrbitPivot();
        } else if (e.touches.length === 2) {
          this._isDragging = false;
          this._clearOrbitPivot();
          lastTouchDist = Math.hypot(
            e.touches[0].clientX - e.touches[1].clientX,
            e.touches[0].clientY - e.touches[1].clientY
          );
        }
      }, { passive: true });

      el.addEventListener("touchmove", (e) => {
        if (e.touches.length === 1 && this._isDragging) {
          const dx = e.touches[0].clientX - this._lastX;
          const dy = e.touches[0].clientY - this._lastY;
          this._lastX = e.touches[0].clientX;
          this._lastY = e.touches[0].clientY;
          this._movedDistance += Math.hypot(dx, dy);
          if (this._movedDistance > 1.5 && this.onUserCameraManipulate) {
            this.onUserCameraManipulate();
          }
          if (this.mode === "walk") {
            this.walkYaw -= dx * 0.004;
            this.walkPitch = Math.max(-1.52, Math.min(1.52, this.walkPitch - dy * 0.004));
            this._applyWalkToCamera();
          } else {
            this.spherical.theta -= dx * 0.007;
            this.spherical.phi = Math.max(0.02, Math.min(Math.PI - 0.02, this.spherical.phi - dy * 0.007));
            this._applyOrbitToCamera();
          }
        } else if (e.touches.length === 2) {
          const dist = Math.hypot(
            e.touches[0].clientX - e.touches[1].clientX,
            e.touches[0].clientY - e.touches[1].clientY
          );
          if (lastTouchDist > 10) {
            if (this.onUserCameraManipulate) this.onUserCameraManipulate();
            if (this.mode === "walk") {
              const forward = new THREE.Vector3(0, 0, -1).applyQuaternion(this.camera.quaternion);
              const step = ((dist - lastTouchDist) / 40) * Math.max(0.5, this.walkSpeed * 0.25);
              this.camera.position.addScaledVector(forward, step);
              this._applyWalkToCamera();
            } else if (this.camera.isOrthographicCamera) {
              this.sceneMgr.updateOrthoFrustum(this.sceneMgr.orthoHalfHeight * (lastTouchDist / dist));
              this._applyOrbitToCamera();
            } else {
              this.spherical.radius = Math.max(0.2, this.spherical.radius * (lastTouchDist / dist));
              this._applyOrbitToCamera();
            }
          }
          lastTouchDist = dist;
        }
      }, { passive: true });

      const endTouch = () => {
        const wasDragging = this._isDragging;
        this._isDragging = false;
        this._dragButton = -1;
        this._clearOrbitPivot();
        if (wasDragging) {
          this._syncSphericalFromCamera();
          if (this.onInteractionEnd) this.onInteractionEnd();
        }
      };
      el.addEventListener("touchend", endTouch, { passive: true });
      el.addEventListener("touchcancel", endTouch, { passive: true });

      window.addEventListener("keydown", (e) => {
        if (e.code === "ShiftLeft" || e.code === "ShiftRight" || e.key === "Shift") {
          this._shiftHeld = true;
        } else if (typeof e.shiftKey === "boolean") {
          this._shiftHeld = e.shiftKey;
        }
        if (e.ctrlKey || e.metaKey || e.altKey) return;
        if (this.mode !== "walk") return;
        if (this._isTextInputFocused()) return;
        const walkCode = this._resolveWalkKey(e);
        if (!walkCode) return;
        this.keysPressed.add(walkCode);
        this._anim = null;
        e.preventDefault();
        if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
      });

      window.addEventListener("keyup", (e) => {
        if (e.code === "ShiftLeft" || e.code === "ShiftRight" || e.key === "Shift") {
          this._shiftHeld = false;
        } else if (typeof e.shiftKey === "boolean") {
          this._shiftHeld = e.shiftKey;
        }
        const walkCode = this._resolveWalkKey(e);
        const hadKey = walkCode ? this.keysPressed.delete(walkCode) : this.keysPressed.delete(e.code);
        if (hadKey && this.keysPressed.size === 0 && this.onInteractionEnd) {
          this.onInteractionEnd();
        }
      });

      const clearTransientInput = () => {
        const wasActive = this._isDragging || this.keysPressed.size > 0;
        this.keysPressed.clear();
        this._shiftHeld = false;
        this._isDragging = false;
        this._dragButton = -1;
        this._clearOrbitPivot();
        if (wasActive) {
          this._syncSphericalFromCamera();
          if (this.onInteractionEnd) this.onInteractionEnd();
        }
      };
      window.addEventListener("blur", clearTransientInput);
      document.addEventListener("visibilitychange", () => {
        if (document.hidden) clearTransientInput();
      });

      // ViewCube face click detection
      if (this.viewCubeCanvas) {
        this.viewCubeCanvas.addEventListener("click", (e) => {
          const rect = this.viewCubeCanvas.getBoundingClientRect();
          const x = ((e.clientX - rect.left) / rect.width) * this.viewCubeCanvas.width;
          const y = ((e.clientY - rect.top) / rect.height) * this.viewCubeCanvas.height;

          // Check front-most face polygon first (reverse painter order)
          for (let i = this._vcPolygons.length - 1; i >= 0; i--) {
            const poly = this._vcPolygons[i];
            if (this._pointInPolygon(x, y, poly.pts)) {
              if (this.onUserCameraManipulate) this.onUserCameraManipulate();
              this.setPresetOrientation(poly.preset);
              break;
            }
          }
        });
      }
    }

    _renderViewCube() {
      const ctx = this.vcCtx;
      const w = this.viewCubeCanvas.width;
      const h = this.viewCubeCanvas.height;
      ctx.clearRect(0, 0, w, h);

      const invRot = new THREE.Matrix4().makeRotationFromQuaternion(this.camera.quaternion.clone().invert());
      const s = 26;
      const verts = [
        new THREE.Vector3(-1, -1, -1),
        new THREE.Vector3( 1, -1, -1),
        new THREE.Vector3( 1,  1, -1),
        new THREE.Vector3(-1,  1, -1),
        new THREE.Vector3(-1, -1,  1),
        new THREE.Vector3( 1, -1,  1),
        new THREE.Vector3( 1,  1,  1),
        new THREE.Vector3(-1,  1,  1)
      ].map((v) => v.applyMatrix4(invRot));

      const faces = [
        { idx: [3, 2, 6, 7], label: "TOP",   preset: "TOP",    color: "#2563eb" },
        { idx: [0, 4, 5, 1], label: "BOT",   preset: "BOTTOM", color: "#1e293b" },
        { idx: [4, 7, 6, 5], label: "SOUTH", preset: "SOUTH",  color: "#334155" },
        { idx: [1, 2, 3, 0], label: "NORTH", preset: "NORTH",  color: "#334155" },
        { idx: [1, 5, 6, 2], label: "EAST",  preset: "EAST",   color: "#475569" },
        { idx: [4, 0, 3, 7], label: "WEST",  preset: "WEST",   color: "#475569" }
      ];

      const cx = w * 0.5;
      const cy = h * 0.5;

      const sorted = faces.map((f) => {
        const p3d = f.idx.map((k) => verts[k]);
        const avgZ = (p3d[0].z + p3d[1].z + p3d[2].z + p3d[3].z) * 0.25;
        const pts = p3d.map((v) => {
          const persp = 1 / (1 - v.z * 0.16);
          return [cx + v.x * s * persp, cy - v.y * s * persp];
        });
        return { ...f, avgZ, pts };
      }).sort((a, b) => a.avgZ - b.avgZ);

      this._vcPolygons = [];

      for (const f of sorted) {
        if (f.avgZ < -0.15) continue; // backface
        this._vcPolygons.push(f);

        ctx.beginPath();
        ctx.moveTo(f.pts[0][0], f.pts[0][1]);
        for (let i = 1; i < 4; i++) ctx.lineTo(f.pts[i][0], f.pts[i][1]);
        ctx.closePath();

        ctx.fillStyle = f.color;
        ctx.globalAlpha = 0.88;
        ctx.fill();
        ctx.globalAlpha = 1.0;
        ctx.lineWidth = 1.3;
        ctx.strokeStyle = "#94a3b8";
        ctx.stroke();

        // Label at face center
        const lx = (f.pts[0][0] + f.pts[1][0] + f.pts[2][0] + f.pts[3][0]) * 0.25;
        const ly = (f.pts[0][1] + f.pts[1][1] + f.pts[2][1] + f.pts[3][1]) * 0.25;
        ctx.fillStyle = "#f8fafc";
        ctx.font = "bold 9.5px Segoe UI, sans-serif";
        ctx.textAlign = "center";
        ctx.textBaseline = "middle";
        ctx.fillText(f.label, lx, ly);
      }
    }

    _pointInPolygon(x, y, pts) {
      let inside = false;
      for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
        const xi = pts[i][0], yi = pts[i][1];
        const xj = pts[j][0], yj = pts[j][1];
        const intersect = ((yi > y) !== (yj > y)) &&
          (x < ((xj - xi) * (y - yi)) / (yj - yi + 1e-9) + xi);
        if (intersect) inside = !inside;
      }
      return inside;
    }
  }

  window.P3D = window.P3D || {};
  window.P3D.CameraController = CameraController;
})();
