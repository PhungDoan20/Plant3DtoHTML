(function () {
  "use strict";

  const COLOR_X = 0xe11d2a;       // Navisworks Bold Red   (CAD Easting X / Plane U)
  const COLOR_Y = 0x16c60c;       // Navisworks Bold Green (CAD Northing Y / Plane V)
  const COLOR_Z = 0x1d4ed8;       // Navisworks Bold Blue  (CAD Elevation Z / Plane Normal)
  const COLOR_NORMAL = 0xfacc15;  // Uniform scale / tether highlight
  const COLOR_HOVER = 0xfef08a;   // Bright gold hover/active highlight

  class SectionGizmoController {
    constructor(sceneMgr, cameraCtrl) {
      this.sceneMgr = sceneMgr;
      this.cameraCtrl = cameraCtrl;
      this.canvas = sceneMgr.canvas;

      this.gizmoMode = "move";  // Box mode: "move" | "rotate" | "scale" | "faces"; Planes mode: "move" | "rotate"
      this.followView = true;   // Auto-Follow View: keep RGB gizmo anchored inside zoomed viewport
      this.gizmoOpacity = 0.85; // User-adjustable 3D Gizmo opacity (0.15 .. 1.0)
      this.customPivotGl = null; // Optional user-placed 3D pivot (Ctrl+Click or Place Gizmo)
      this._activeGizmoPos = new THREE.Vector3();
      this._tetherLine = null;
      this._lastTetherTarget = null;

      this.onChanged = null;    // Called whenever user drags gizmo to sync UI inputs
      this.onPlaneSelected = null; // Called when user clicks an inactive enabled cutting plane quad in 3D
      this.onDragHud = null;    // Called on every drag frame with live readout info, and null on drag end
      this.isInteractionAllowed = () => true; // False when Measure / Pin / Align tools are active

      this.raycaster = new THREE.Raycaster();
      this._hitMeshes = [];
      this._hoveredHandle = null;
      this._hoveredPlaneIdx = -1;
      this._dragState = null;
      this._lastDragEndTime = 0;

      // Scratch objects
      this._tmpV1 = new THREE.Vector3();
      this._tmpV2 = new THREE.Vector3();
      this._tmpV3 = new THREE.Vector3();
      this._tmpQ = new THREE.Quaternion();
      this._upZ = new THREE.Vector3(0, 0, 1);

      // Shared invisible hit material (visible=true so Raycaster hits it, colorWrite=false so invisible)
      this._hitMat = new THREE.MeshBasicMaterial({
        transparent: true,
        opacity: 0.0,
        depthWrite: false,
        colorWrite: false,
        side: THREE.DoubleSide
      });

      this._buildOverlayVisuals();
      this._buildGizmoHandles();
      this._bindEvents();
      this.syncFromScene();
    }

    get camera() {
      return this.sceneMgr.camera;
    }

    _getWorldHalfHeightAt(pos) {
      const cam = this.camera;
      if (cam.isOrthographicCamera) {
        const span = Math.abs(cam.top - cam.bottom);
        return Math.max(0.05, span / (2 * Math.max(1e-6, cam.zoom || 1)));
      }
      const dist = Math.max(0.5, cam.position.distanceTo(pos));
      const fov = Number.isFinite(cam.fov) ? cam.fov : 45;
      return Math.max(0.05, dist * Math.tan((fov * Math.PI) / 360));
    }

    setGizmoMode(mode) {
      if (this.sceneMgr.sectionMode === "planes") {
        this.gizmoMode = mode === "rotate" ? "rotate" : "move";
      } else {
        this.gizmoMode = (mode === "faces" || mode === "move" || mode === "rotate" || mode === "scale") ? mode : "move";
      }
      this._setHoveredHandle(null);
      this.syncFromScene();
    }

    setFollowView(enabled) {
      this.followView = !!enabled;
      if (this.sceneMgr) this.sceneMgr.sectionFollowView = this.followView;
      this.syncFromScene();
    }

    setCustomPivot(pointGl) {
      if (!pointGl) {
        this.clearCustomPivot();
        return;
      }
      const pt = Array.isArray(pointGl)
        ? new THREE.Vector3(pointGl[0], pointGl[1], pointGl[2])
        : pointGl.clone();
      if (!Number.isFinite(pt.x) || !Number.isFinite(pt.y) || !Number.isFinite(pt.z)) return;
      this.customPivotGl = pt;
      this.syncFromScene();
    }

    clearCustomPivot() {
      this.customPivotGl = null;
      this.syncFromScene();
    }

    _getLookFocusPoint() {
      const forward = new THREE.Vector3();
      this.camera.getWorldDirection(forward);
      if (this.cameraCtrl && this.cameraCtrl.mode === "walk") {
        const ws = Number(this.cameraCtrl.walkSpeed) || 8.0;
        const focusDist = Math.max(2.0, Math.min(12.0, ws * 1.2));
        return this.camera.position.clone().addScaledVector(forward, focusDist);
      }
      if (this.cameraCtrl && this.cameraCtrl.target) {
        if (this.camera.isOrthographicCamera) {
          return this.cameraCtrl.target.clone();
        }
        const toTarget = this._tmpV1.subVectors(this.cameraCtrl.target, this.camera.position);
        if (toTarget.dot(forward) > 0.05) {
          return this.cameraCtrl.target.clone();
        }
      }
      return this.camera.position.clone().addScaledVector(forward, 5.0);
    }

    _isPointInViewFrustum(pt, ndcLimit = 0.82) {
      if (!pt) return false;
      const cam = this.camera;
      if (!cam.isOrthographicCamera) {
        const viewPt = this._tmpV2.copy(pt).applyMatrix4(cam.matrixWorldInverse);
        const depth = -viewPt.z;
        if (depth < Math.max(0.05, cam.near) || depth > cam.far * 0.99) {
          return false;
        }
      }
      const ndc = this._tmpV3.copy(pt).project(cam);
      return (
        Number.isFinite(ndc.x) &&
        Number.isFinite(ndc.y) &&
        Number.isFinite(ndc.z) &&
        ndc.z >= -1.0 &&
        ndc.z <= 1.0 &&
        Math.abs(ndc.x) <= ndcLimit &&
        Math.abs(ndc.y) <= ndcLimit
      );
    }

    _computeDisplayAnchor() {
      const sm = this.sceneMgr;

      if (this.customPivotGl && (!this.followView || this._isPointInViewFrustum(this.customPivotGl))) {
        return { pos: this.customPivotGl.clone(), tetherTo: null };
      }

      if (sm.sectionMode === "planes") {
        const activePl = sm.sectionPlanes[sm.activeSectionPlaneIndex];
        if (!activePl) return { pos: new THREE.Vector3(), tetherTo: null };
        if (!this.followView) {
          return { pos: activePl.origin.clone(), tetherTo: null };
        }
        const focusPt = this._getLookFocusPoint();
        const n = activePl.normal.clone().normalize();
        const signedDist = this._tmpV1.subVectors(focusPt, activePl.origin).dot(n);
        const proj = focusPt.clone().addScaledVector(n, -signedDist);
        if (this._isPointInViewFrustum(proj)) {
          return { pos: proj, tetherTo: null };
        }
        return { pos: focusPt, tetherTo: proj };
      }

      // Box Mode (move / rotate / scale)
      if (!this.followView || this._isPointInViewFrustum(sm.sectionBoxCenter)) {
        return { pos: sm.sectionBoxCenter.clone(), tetherTo: null };
      }
      const focusPt = this._getLookFocusPoint();
      const invQ = this._tmpQ.copy(sm.sectionBoxQuaternion).invert();
      const rawLocalFocus = focusPt.clone().sub(sm.sectionBoxCenter).applyQuaternion(invQ);
      const hx = sm.sectionBoxHalfSize.x * 0.9;
      const hy = sm.sectionBoxHalfSize.y * 0.9;
      const hz = sm.sectionBoxHalfSize.z * 0.9;
      const insetLocal = new THREE.Vector3(
        Math.max(-hx, Math.min(hx, rawLocalFocus.x)),
        Math.max(-hy, Math.min(hy, rawLocalFocus.y)),
        Math.max(-hz, Math.min(hz, rawLocalFocus.z))
      );
      const clampedBoxPt = insetLocal.applyQuaternion(sm.sectionBoxQuaternion).add(sm.sectionBoxCenter);
      if (this._isPointInViewFrustum(clampedBoxPt)) {
        return { pos: clampedBoxPt, tetherTo: null };
      }
      // On large plants zoomed tightly into a corner still inside the Section Box,
      // stay anchored flush inside the box bounds without showing a false off-screen tether.
      const exactLocal = new THREE.Vector3(
        Math.max(-sm.sectionBoxHalfSize.x, Math.min(sm.sectionBoxHalfSize.x, rawLocalFocus.x)),
        Math.max(-sm.sectionBoxHalfSize.y, Math.min(sm.sectionBoxHalfSize.y, rawLocalFocus.y)),
        Math.max(-sm.sectionBoxHalfSize.z, Math.min(sm.sectionBoxHalfSize.z, rawLocalFocus.z))
      );
      const exactBoxPt = exactLocal.applyQuaternion(sm.sectionBoxQuaternion).add(sm.sectionBoxCenter);
      if (this._isPointInViewFrustum(exactBoxPt)) {
        return { pos: exactBoxPt, tetherTo: null };
      }
      return { pos: focusPt, tetherTo: exactBoxPt };
    }

    _updateTetherLine(fromPt, toPt) {
      if (!this._tetherLine) return;
      if (!fromPt || !toPt || fromPt.distanceToSquared(toPt) < 1e-4) {
        this._tetherLine.visible = false;
        this._lastTetherTarget = null;
        return;
      }
      this._lastTetherTarget = toPt.clone();
      const posAttr = this._tetherLine.geometry.getAttribute("position");
      posAttr.setXYZ(0, fromPt.x, fromPt.y, fromPt.z);
      posAttr.setXYZ(1, toPt.x, toPt.y, toPt.z);
      posAttr.needsUpdate = true;
      const halfH = this._getWorldHalfHeightAt(fromPt);
      const dashScale = Math.max(0.04, halfH * 0.045);
      this._tetherLine.material.dashSize = dashScale;
      this._tetherLine.material.gapSize = dashScale * 0.65;
      this._tetherLine.computeLineDistances();
      this._tetherLine.visible = true;
    }

    clearHover() {
      this._setHoveredHandle(null);
    }

    isDragging() {
      return this._dragState !== null;
    }

    consumeJustDragged() {
      const recent = (performance.now() - this._lastDragEndTime) < 120;
      this._lastDragEndTime = 0;
      return recent;
    }

    _buildOverlayVisuals() {
      // 1. Box Wireframe + Hover Face Quad in overlayScene
      this.boxOverlayGroup = new THREE.Group();
      this.boxOverlayGroup.visible = false;

      const unitBox = new THREE.BoxGeometry(2, 2, 2);
      const edgesGeo = new THREE.EdgesGeometry(unitBox);
      unitBox.dispose();
      const wireMat = new THREE.LineBasicMaterial({
        color: 0x38bdf8,
        transparent: true,
        opacity: 0.85
      });
      this.boxWireMesh = new THREE.LineSegments(edgesGeo, wireMat);
      this.boxOverlayGroup.add(this.boxWireMesh);

      const faceGeo = new THREE.PlaneGeometry(2, 2);
      this.boxFaceHighlightMat = new THREE.MeshBasicMaterial({
        color: 0x38bdf8,
        transparent: true,
        opacity: 0.16,
        side: THREE.DoubleSide,
        depthWrite: false
      });
      this.boxFaceHighlight = new THREE.Mesh(faceGeo, this.boxFaceHighlightMat);
      this.boxFaceHighlight.visible = false;
      this.boxOverlayGroup.add(this.boxFaceHighlight);

      this.sceneMgr.overlayScene.add(this.boxOverlayGroup);

      // 2. Six Independent Cutting Plane Previews in overlayScene
      this.planesOverlayGroup = new THREE.Group();
      this.planesOverlayGroup.visible = false;
      this.planeVisuals = [];

      const quadGeo = new THREE.PlaneGeometry(1, 1);
      const borderPts = [
        new THREE.Vector3(-0.5, -0.5, 0),
        new THREE.Vector3( 0.5, -0.5, 0),
        new THREE.Vector3( 0.5,  0.5, 0),
        new THREE.Vector3(-0.5,  0.5, 0)
      ];
      const borderGeo = new THREE.BufferGeometry().setFromPoints(borderPts);

      // 4x4 internal reference grid (3 interior vertical + 3 interior horizontal lines)
      const gridPts = [];
      for (const t of [-0.25, 0, 0.25]) {
        gridPts.push(new THREE.Vector3(t, -0.5, 0), new THREE.Vector3(t, 0.5, 0));
        gridPts.push(new THREE.Vector3(-0.5, t, 0), new THREE.Vector3(0.5, t, 0));
      }
      const gridGeo = new THREE.BufferGeometry().setFromPoints(gridPts);

      for (let i = 0; i < 6; i++) {
        const g = new THREE.Group();
        g.visible = false;

        const qMat = new THREE.MeshBasicMaterial({
          color: 0x38bdf8,
          transparent: true,
          opacity: 0.08,
          side: THREE.DoubleSide,
          depthWrite: false
        });
        const quad = new THREE.Mesh(quadGeo, qMat);
        quad.userData.sectionPlaneIndex = i;

        const bMat = new THREE.LineBasicMaterial({
          color: 0x38bdf8,
          transparent: true,
          opacity: 0.85
        });
        const border = new THREE.LineLoop(borderGeo, bMat);

        const gridMat = new THREE.LineBasicMaterial({
          color: 0xfacc15,
          transparent: true,
          opacity: 0.34
        });
        const grid = new THREE.LineSegments(gridGeo, gridMat);
        grid.visible = false;

        g.add(quad);
        g.add(border);
        g.add(grid);
        this.planesOverlayGroup.add(g);
        this.planeVisuals.push({ group: g, quad, qMat, border, bMat, grid, gridMat });
      }

      this.sceneMgr.overlayScene.add(this.planesOverlayGroup);

      // 3. Subtle dashed tether line shown only when gizmo floats as local proxy anchor
      const tetherGeo = new THREE.BufferGeometry().setFromPoints([
        new THREE.Vector3(0, 0, 0),
        new THREE.Vector3(0, 0, 0)
      ]);
      const tetherMat = new THREE.LineDashedMaterial({
        color: COLOR_NORMAL,
        dashSize: 0.25,
        gapSize: 0.16,
        transparent: true,
        opacity: 0.72,
        depthTest: false
      });
      this._tetherLine = new THREE.Line(tetherGeo, tetherMat);
      this._tetherLine.visible = false;
      this._tetherLine.renderOrder = 995;
      this._tetherLine.frustumCulled = false;
      this.sceneMgr.overlayScene.add(this._tetherLine);
    }

    _buildGizmoHandles() {
      // Crisp studio lighting on gizmoScene so Navisworks RGB arrows/cones have clean 3D depth shading
      const ambLight = new THREE.AmbientLight(0xffffff, 0.72);
      const keyLight = new THREE.DirectionalLight(0xffffff, 0.50);
      keyLight.position.set(1.2, 2.0, 1.5);
      const fillLight = new THREE.DirectionalLight(0xffffff, 0.30);
      fillLight.position.set(-1.5, -1.0, -1.2);
      this.sceneMgr.gizmoScene.add(ambLight, keyLight, fillLight);

      this.gizmoRoot = new THREE.Group();
      this.gizmoRoot.visible = false;
      this.sceneMgr.gizmoScene.add(this.gizmoRoot);

      // A. Box 6-Face Resize Handles (each anchored independently on its face center)
      this.boxFacesGroup = new THREE.Group();
      this.boxFaceHandles = [];
      const faceDefs = [
        { id: "face+x", axis: "x", sign:  1, localDir: new THREE.Vector3( 1,  0,  0), color: COLOR_X },
        { id: "face-x", axis: "x", sign: -1, localDir: new THREE.Vector3(-1,  0,  0), color: COLOR_X },
        { id: "face+y", axis: "y", sign:  1, localDir: new THREE.Vector3( 0,  1,  0), color: COLOR_Z }, // CAD Elevation +Z
        { id: "face-y", axis: "y", sign: -1, localDir: new THREE.Vector3( 0, -1,  0), color: COLOR_Z },
        { id: "face-z", axis: "z", sign: -1, localDir: new THREE.Vector3( 0,  0, -1), color: COLOR_Y }, // CAD Northing +Y
        { id: "face+z", axis: "z", sign:  1, localDir: new THREE.Vector3( 0,  0,  1), color: COLOR_Y }
      ];

      for (const def of faceDefs) {
        const handle = this._createFaceArrowHandle(def);
        this.boxFacesGroup.add(handle.group);
        this.boxFaceHandles.push(handle);
      }
      this.gizmoRoot.add(this.boxFacesGroup);

      // B. Box Move Triad (Navisworks bold RGB XYZ arrows + flush corner planar drag squares)
      this.boxMoveGroup = new THREE.Group();
      this.boxMoveHandles = [
        this._createAxisArrowHandle({
          id: "move-x", kind: "box-move", localDir: new THREE.Vector3(1, 0, 0), color: COLOR_X
        }),
        this._createAxisArrowHandle({
          id: "move-y", kind: "box-move", localDir: new THREE.Vector3(0, 0, -1), color: COLOR_Y // CAD +Y
        }),
        this._createAxisArrowHandle({
          id: "move-z", kind: "box-move", localDir: new THREE.Vector3(0, 1, 0), color: COLOR_Z // CAD +Z
        })
      ];
      this.boxMovePlaneHandles = [
        this._createPlanarSquareHandle({
          id: "move-xy",
          kind: "box-move-plane",
          localAxisA: new THREE.Vector3(1, 0, 0),
          localAxisB: new THREE.Vector3(0, 0, -1),
          localNormal: new THREE.Vector3(0, 1, 0),
          color: COLOR_Z,
          offset: 0.22,
          size: 0.44
        }),
        this._createPlanarSquareHandle({
          id: "move-yz",
          kind: "box-move-plane",
          localAxisA: new THREE.Vector3(0, 0, -1),
          localAxisB: new THREE.Vector3(0, 1, 0),
          localNormal: new THREE.Vector3(1, 0, 0),
          color: COLOR_X,
          offset: 0.22,
          size: 0.44
        }),
        this._createPlanarSquareHandle({
          id: "move-xz",
          kind: "box-move-plane",
          localAxisA: new THREE.Vector3(1, 0, 0),
          localAxisB: new THREE.Vector3(0, 1, 0),
          localNormal: new THREE.Vector3(0, 0, -1),
          color: COLOR_Y,
          offset: 0.22,
          size: 0.44
        })
      ];
      for (const h of this.boxMoveHandles) this.boxMoveGroup.add(h.group);
      for (const h of this.boxMovePlaneHandles) this.boxMoveGroup.add(h.group);
      this.gizmoRoot.add(this.boxMoveGroup);

      // B2. Box Scale Gizmo (3 colored axis rods with cube tips + yellow uniform center cube)
      this.boxScaleGroup = new THREE.Group();
      this.boxScaleHandles = [
        this._createScaleUniformHandle(),
        this._createScaleAxisHandle({
          id: "scale-x", axis: "x", localDir: new THREE.Vector3(1, 0, 0), color: COLOR_X
        }),
        this._createScaleAxisHandle({
          id: "scale-y", axis: "z", localDir: new THREE.Vector3(0, 0, -1), color: COLOR_Y // CAD +Y = WebGL -Z
        }),
        this._createScaleAxisHandle({
          id: "scale-z", axis: "y", localDir: new THREE.Vector3(0, 1, 0), color: COLOR_Z // CAD +Z = WebGL +Y
        })
      ];
      for (const h of this.boxScaleHandles) this.boxScaleGroup.add(h.group);
      this.gizmoRoot.add(this.boxScaleGroup);

      // C. Rotation Rings (shared between Box Rotate & Plane Rotate)
      this.rotateGroup = new THREE.Group();
      this.rotateHandles = [
        this._createRotateRingHandle({
          id: "rot-x", kind: "rotate", localAxis: new THREE.Vector3(1, 0, 0), color: COLOR_X
        }),
        this._createRotateRingHandle({
          id: "rot-y", kind: "rotate", localAxis: new THREE.Vector3(0, 0, -1), color: COLOR_Y // CAD +Y
        }),
        this._createRotateRingHandle({
          id: "rot-z", kind: "rotate", localAxis: new THREE.Vector3(0, 1, 0), color: COLOR_Z // CAD +Z
        })
      ];
      for (const h of this.rotateHandles) this.rotateGroup.add(h.group);
      this.gizmoRoot.add(this.rotateGroup);

      // D. Active Plane Move Gizmo (Absolute World CAD XYZ: Red=+X/E, Green=+Y/N, Blue=+Z/EL + flush corner planar squares)
      this.planeMoveGroup = new THREE.Group();
      this.planeMoveHandles = [
        this._createAxisArrowHandle({
          id: "plane-normal", kind: "plane-move", localDir: new THREE.Vector3(0, 1, 0), color: COLOR_Z // CAD +Z (EL)
        }),
        this._createAxisArrowHandle({
          id: "plane-u", kind: "plane-move", localDir: new THREE.Vector3(1, 0, 0), color: COLOR_X // CAD +X (E)
        }),
        this._createAxisArrowHandle({
          id: "plane-v", kind: "plane-move", localDir: new THREE.Vector3(0, 0, -1), color: COLOR_Y // CAD +Y (N)
        }),
        this._createPlanarSquareHandle({
          id: "plane-uv",
          kind: "plane-move-uv",
          localAxisA: new THREE.Vector3(1, 0, 0),
          localAxisB: new THREE.Vector3(0, 0, -1),
          localNormal: new THREE.Vector3(0, 1, 0),
          color: COLOR_Z,
          offset: 0.22,
          size: 0.44
        }),
        this._createPlanarSquareHandle({
          id: "plane-un",
          kind: "plane-move-uv",
          localAxisA: new THREE.Vector3(1, 0, 0),
          localAxisB: new THREE.Vector3(0, 1, 0),
          localNormal: new THREE.Vector3(0, 0, -1),
          color: COLOR_Y,
          offset: 0.22,
          size: 0.44
        }),
        this._createPlanarSquareHandle({
          id: "plane-vn",
          kind: "plane-move-uv",
          localAxisA: new THREE.Vector3(0, 0, -1),
          localAxisB: new THREE.Vector3(0, 1, 0),
          localNormal: new THREE.Vector3(1, 0, 0),
          color: COLOR_X,
          offset: 0.22,
          size: 0.44
        })
      ];
      for (const h of this.planeMoveHandles) this.planeMoveGroup.add(h.group);
      this.gizmoRoot.add(this.planeMoveGroup);
      this.setGizmoOpacity(this.gizmoOpacity);
    }

    _allGizmoHandles() {
      return [
        ...(this.boxFaceHandles || []),
        ...(this.boxMoveHandles || []),
        ...(this.boxMovePlaneHandles || []),
        ...(this.boxScaleHandles || []),
        ...(this.rotateHandles || []),
        ...(this.planeMoveHandles || [])
      ];
    }

    setGizmoOpacity(alpha) {
      const clamped = Math.max(0.15, Math.min(1.0, Number.isFinite(Number(alpha)) ? Number(alpha) : 0.85));
      this.gizmoOpacity = clamped;
      for (const h of this._allGizmoHandles()) {
        const isHoveredOrDragged = (h === this._hoveredHandle) || (this._dragState && this._dragState.handle === h);
        if (h.visualMat) {
          const base = typeof h.baseOpacity === "number" ? h.baseOpacity : 1.0;
          const effBase = (isHoveredOrDragged && typeof h.hoverOpacity === "number") ? h.hoverOpacity : base;
          h.visualMat.transparent = true;
          h.visualMat.opacity = Math.min(1.0, effBase * clamped);
          h.visualMat.depthWrite = (h.visualMat.opacity >= 0.99 && !h.disableDepthWrite);
        }
        if (h.borderMat) {
          const bBase = typeof h.borderBaseOpacity === "number" ? h.borderBaseOpacity : 0.95;
          h.borderMat.transparent = true;
          h.borderMat.opacity = Math.min(1.0, bBase * clamped);
        }
      }
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    _createFaceArrowHandle(def) {
      const group = new THREE.Group();
      const mat = new THREE.MeshLambertMaterial({ color: def.color });

      // Base disc flush on face + outward stem + cone tip
      const disc = new THREE.Mesh(new THREE.CylinderGeometry(0.16, 0.16, 0.04, 16), mat);
      disc.position.y = 0.02;

      const stem = new THREE.Mesh(new THREE.CylinderGeometry(0.044, 0.044, 0.48, 14), mat);
      stem.position.y = 0.26;

      const cone = new THREE.Mesh(new THREE.ConeGeometry(0.135, 0.30, 18), mat);
      cone.position.y = 0.63;

      const hit = new THREE.Mesh(new THREE.CylinderGeometry(0.28, 0.28, 0.90, 12), this._hitMat);
      hit.position.y = 0.38;

      group.add(disc, stem, cone, hit);

      const handle = {
        id: def.id,
        kind: "box-face",
        axis: def.axis,
        sign: def.sign,
        localDir: def.localDir.clone(),
        baseColor: def.color,
        visualMat: mat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    _createAxisArrowHandle(def) {
      const group = new THREE.Group();
      const mat = new THREE.MeshLambertMaterial({ color: def.color });
      const len = def.length || 1.0;

      const holder = new THREE.Group();
      const shaftLen = len * 0.78;
      const coneLen = 0.30 * len;
      const originOverlap = 0.026;

      const shaft = new THREE.Mesh(new THREE.CylinderGeometry(0.044, 0.044, shaftLen + originOverlap, 16), mat);
      shaft.position.y = (shaftLen - originOverlap) * 0.5;

      const cone = new THREE.Mesh(new THREE.ConeGeometry(0.135, coneLen, 20), mat);
      cone.position.y = shaftLen + coneLen * 0.46;

      // Narrow enough near origin so flush corner planar squares remain cleanly clickable
      const hit = new THREE.Mesh(new THREE.CylinderGeometry(0.115, 0.115, len + 0.14, 10), this._hitMat);
      hit.position.y = (len + 0.14) * 0.5;

      holder.add(shaft, cone, hit);
      holder.quaternion.setFromUnitVectors(new THREE.Vector3(0, 1, 0), def.localDir.clone().normalize());
      group.add(holder);

      const handle = {
        id: def.id,
        kind: def.kind,
        localDir: def.localDir.clone().normalize(),
        baseColor: def.color,
        visualMat: mat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    _createPlanarSquareHandle(def) {
      const group = new THREE.Group();
      const size = def.size || 0.44;
      const offset = def.offset || 0.22;
      const axA = def.localAxisA.clone().normalize();
      const axB = def.localAxisB.clone().normalize();
      const axN = new THREE.Vector3().crossVectors(axA, axB).normalize();

      const baseOpacity = 0.50;
      const mat = new THREE.MeshBasicMaterial({
        color: def.color,
        transparent: true,
        opacity: baseOpacity,
        side: THREE.DoubleSide,
        depthWrite: false
      });
      const borderMat = new THREE.LineBasicMaterial({
        color: def.color,
        transparent: true,
        opacity: 0.95
      });

      const half = size * 0.5;
      const quad = new THREE.Mesh(new THREE.PlaneGeometry(size, size), mat);
      const bPts = [
        new THREE.Vector3(-half, -half, 0),
        new THREE.Vector3( half, -half, 0),
        new THREE.Vector3( half,  half, 0),
        new THREE.Vector3(-half,  half, 0)
      ];
      const border = new THREE.LineLoop(new THREE.BufferGeometry().setFromPoints(bPts), borderMat);
      const hit = new THREE.Mesh(new THREE.PlaneGeometry(size, size), this._hitMat);

      const holder = new THREE.Group();
      holder.add(quad, border, hit);
      const basis = new THREE.Matrix4().makeBasis(axA, axB, axN);
      holder.quaternion.setFromRotationMatrix(basis);
      holder.position.copy(axA).multiplyScalar(offset).addScaledVector(axB, offset);
      group.add(holder);

      const handle = {
        id: def.id,
        kind: def.kind,
        localAxisA: axA,
        localAxisB: axB,
        localNormal: def.localNormal.clone().normalize(),
        baseColor: def.color,
        baseOpacity,
        hoverOpacity: 0.72,
        borderBaseOpacity: 0.95,
        disableDepthWrite: true,
        visualMat: mat,
        borderMat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    _createScaleAxisHandle(def) {
      const group = new THREE.Group();
      const mat = new THREE.MeshBasicMaterial({ color: def.color });
      const shaftLen = 0.80;

      const holder = new THREE.Group();
      const shaft = new THREE.Mesh(new THREE.CylinderGeometry(0.032, 0.032, shaftLen, 12), mat);
      shaft.position.y = shaftLen * 0.5;

      const tipCube = new THREE.Mesh(new THREE.BoxGeometry(0.18, 0.18, 0.18), mat);
      tipCube.position.y = shaftLen + 0.07;

      const hit = new THREE.Mesh(new THREE.CylinderGeometry(0.17, 0.17, 0.86, 10), this._hitMat);
      hit.position.y = 0.62;

      holder.add(shaft, tipCube, hit);
      holder.quaternion.setFromUnitVectors(new THREE.Vector3(0, 1, 0), def.localDir.clone().normalize());
      group.add(holder);

      const handle = {
        id: def.id,
        kind: "box-scale",
        axis: def.axis,
        localDir: def.localDir.clone().normalize(),
        baseColor: def.color,
        visualMat: mat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    _createScaleUniformHandle() {
      const group = new THREE.Group();
      const mat = new THREE.MeshBasicMaterial({ color: COLOR_NORMAL });
      const cube = new THREE.Mesh(new THREE.BoxGeometry(0.24, 0.24, 0.24), mat);
      const hit = new THREE.Mesh(new THREE.BoxGeometry(0.36, 0.36, 0.36), this._hitMat);
      group.add(cube, hit);

      const handle = {
        id: "scale-uniform",
        kind: "box-scale-uniform",
        baseColor: COLOR_NORMAL,
        visualMat: mat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    _createRotateRingHandle(def) {
      const group = new THREE.Group();
      const mat = new THREE.MeshBasicMaterial({
        color: def.color,
        transparent: true,
        opacity: 0.92
      });

      // Default TorusGeometry lies in XY plane (normal +Z)
      const torus = new THREE.Mesh(new THREE.TorusGeometry(1.0, 0.028, 12, 64), mat);
      const hit = new THREE.Mesh(new THREE.TorusGeometry(1.0, 0.14, 8, 32), this._hitMat);

      const holder = new THREE.Group();
      holder.add(torus, hit);
      holder.quaternion.setFromUnitVectors(new THREE.Vector3(0, 0, 1), def.localAxis.clone().normalize());
      group.add(holder);

      const handle = {
        id: def.id,
        kind: def.kind,
        localAxis: def.localAxis.clone().normalize(),
        baseColor: def.color,
        visualMat: mat,
        group,
        hitMesh: hit
      };
      hit.userData.gizmoHandle = handle;
      return handle;
    }

    syncFromScene() {
      const sm = this.sceneMgr;
      const enabled = !!sm.sectionEnabled;
      const isBox = enabled && sm.sectionMode === "box";
      const isPlanes = enabled && sm.sectionMode === "planes";
      const showGizmo = enabled && sm.sectionShowGizmo;

      this.boxOverlayGroup.visible = isBox;
      this.planesOverlayGroup.visible = isPlanes;
      this.gizmoRoot.visible = showGizmo;

      this._hitMeshes = [];

      if (isBox) {
        this.boxOverlayGroup.position.copy(sm.sectionBoxCenter);
        this.boxOverlayGroup.quaternion.copy(sm.sectionBoxQuaternion);
        this.boxWireMesh.scale.copy(sm.sectionBoxHalfSize);

        // Ensure valid gizmo mode for Box
        if (this.gizmoMode !== "faces" && this.gizmoMode !== "move" && this.gizmoMode !== "rotate" && this.gizmoMode !== "scale") {
          this.gizmoMode = "move";
        }

        this.boxFacesGroup.visible = showGizmo && this.gizmoMode === "faces";
        this.boxMoveGroup.visible = showGizmo && this.gizmoMode === "move";
        this.boxScaleGroup.visible = showGizmo && this.gizmoMode === "scale";
        this.rotateGroup.visible = showGizmo && this.gizmoMode === "rotate";
        this.planeMoveGroup.visible = false;

        if (this.boxFacesGroup.visible) {
          for (const h of this.boxFaceHandles) {
            this._hitMeshes.push(h.hitMesh);
          }
        } else if (this.boxMoveGroup.visible) {
          this.boxMoveGroup.quaternion.identity();
          for (const h of this.boxMoveHandles) this._hitMeshes.push(h.hitMesh);
          for (const h of this.boxMovePlaneHandles) this._hitMeshes.push(h.hitMesh);
        } else if (this.boxScaleGroup.visible) {
          this.boxScaleGroup.quaternion.copy(sm.sectionBoxQuaternion);
          for (const h of this.boxScaleHandles) this._hitMeshes.push(h.hitMesh);
        } else if (this.rotateGroup.visible) {
          this.rotateGroup.quaternion.identity();
          for (const h of this.rotateHandles) this._hitMeshes.push(h.hitMesh);
        }

        this._updateBoxFaceHighlight();
      } else if (isPlanes) {
        const bSize = new THREE.Vector3().subVectors(sm.sceneBoundsGl.max, sm.sceneBoundsGl.min);
        const planeDisplaySize = Math.max(4.0, bSize.length() * 0.48);

        for (let i = 0; i < 6; i++) {
          const pl = sm.sectionPlanes[i];
          const vis = this.planeVisuals[i];
          if (!pl || !pl.enabled) {
            vis.group.visible = false;
            continue;
          }
          const isActive = i === sm.activeSectionPlaneIndex;
          const isHovered = !isActive && i === this._hoveredPlaneIdx;
          vis.group.visible = true;
          vis.group.position.copy(pl.origin);
          vis.group.quaternion.setFromUnitVectors(this._upZ, pl.normal.clone().normalize());
          vis.group.scale.set(planeDisplaySize, planeDisplaySize, 1);
          vis.grid.visible = isActive;

          if (isActive) {
            vis.qMat.color.setHex(0x38bdf8);
            vis.qMat.opacity = 0.11;
            vis.bMat.color.setHex(0xfacc15);
            vis.bMat.opacity = 0.95;
          } else if (isHovered) {
            vis.qMat.color.setHex(0x38bdf8);
            vis.qMat.opacity = 0.12;
            vis.bMat.color.setHex(COLOR_HOVER);
            vis.bMat.opacity = 0.90;
          } else if (sm.sectionPlanesLinked) {
            vis.qMat.color.setHex(0x38bdf8);
            vis.qMat.opacity = 0.06;
            vis.bMat.color.setHex(0x38bdf8);
            vis.bMat.opacity = 0.72;
          } else {
            vis.qMat.color.setHex(0x94a3b8);
            vis.qMat.opacity = 0.04;
            vis.bMat.color.setHex(0x64748b);
            vis.bMat.opacity = 0.45;
          }
        }

        // Ensure valid gizmo mode for Planes
        if (this.gizmoMode !== "move" && this.gizmoMode !== "rotate") {
          this.gizmoMode = "move";
        }

        const activePlane = sm.sectionPlanes[sm.activeSectionPlaneIndex];
        const canShowPlaneGizmo = showGizmo && activePlane && activePlane.enabled;

        this.boxFacesGroup.visible = false;
        this.boxMoveGroup.visible = false;
        this.boxScaleGroup.visible = false;
        this.planeMoveGroup.visible = canShowPlaneGizmo && this.gizmoMode === "move";
        this.rotateGroup.visible = canShowPlaneGizmo && this.gizmoMode === "rotate";

        if (this.planeMoveGroup.visible) {
          this.planeMoveGroup.quaternion.identity();
          for (const h of this.planeMoveHandles) this._hitMeshes.push(h.hitMesh);
        } else if (this.rotateGroup.visible) {
          this.rotateGroup.quaternion.identity();
          for (const h of this.rotateHandles) this._hitMeshes.push(h.hitMesh);
        }
      } else {
        this.boxFacesGroup.visible = false;
        this.boxMoveGroup.visible = false;
        this.boxScaleGroup.visible = false;
        this.planeMoveGroup.visible = false;
        this.rotateGroup.visible = false;
        if (this._tetherLine) this._tetherLine.visible = false;
      }

      if (!showGizmo && this._hoveredHandle) {
        this._setHoveredHandle(null);
      }

      this.updateScaleForCamera();
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    _updateFaceHandlePositions() {
      const sm = this.sceneMgr;
      const hs = sm.sectionBoxHalfSize;
      const q = sm.sectionBoxQuaternion;
      const upY = new THREE.Vector3(0, 1, 0);

      let localFocus = null;
      if (!this._dragState && this.followView) {
        const focusPt = this._getLookFocusPoint();
        const invQ = this._tmpQ.copy(q).invert();
        localFocus = focusPt.sub(sm.sectionBoxCenter).applyQuaternion(invQ);
      }

      const frozenLocals = this._dragState && this._dragState.startFaceLocals ? this._dragState.startFaceLocals : null;

      for (let i = 0; i < this.boxFaceHandles.length; i++) {
        const h = this.boxFaceHandles[i];
        let lx = 0, ly = 0, lz = 0;
        if (frozenLocals && frozenLocals[i]) {
          lx = Math.max(-0.85 * hs.x, Math.min(0.85 * hs.x, frozenLocals[i].x));
          ly = Math.max(-0.85 * hs.y, Math.min(0.85 * hs.y, frozenLocals[i].y));
          lz = Math.max(-0.85 * hs.z, Math.min(0.85 * hs.z, frozenLocals[i].z));
        } else if (localFocus) {
          lx = Math.max(-0.85 * hs.x, Math.min(0.85 * hs.x, localFocus.x));
          ly = Math.max(-0.85 * hs.y, Math.min(0.85 * hs.y, localFocus.y));
          lz = Math.max(-0.85 * hs.z, Math.min(0.85 * hs.z, localFocus.z));
        }
        // Normal coordinate stays strictly pinned to its own face plane
        if (h.axis === "x") lx = h.sign * hs.x;
        else if (h.axis === "y") ly = h.sign * hs.y;
        else lz = h.sign * hs.z;

        const worldDir = h.localDir.clone().applyQuaternion(q).normalize();
        h.group.position.set(lx, ly, lz).applyQuaternion(q).add(sm.sectionBoxCenter);
        h.group.quaternion.setFromUnitVectors(upY, worldDir);
      }
    }

    _updateGizmoAnchorForCamera() {
      const sm = this.sceneMgr;
      this.camera.updateMatrixWorld();

      if (this.boxFacesGroup.visible) {
        this._updateTetherLine(null, null);
        this._updateFaceHandlePositions();
        return;
      }

      if (!this._dragState) {
        const anchor = this._computeDisplayAnchor();
        this._activeGizmoPos.copy(anchor.pos);
        this._updateTetherLine(anchor.pos, anchor.tetherTo);

        // In Planes Mode with Follow View, keep the active plane preview sheet centered near the zoomed cut
        if (sm.sectionMode === "planes" && this.planesOverlayGroup.visible) {
          const activeIdx = sm.activeSectionPlaneIndex;
          const activePl = sm.sectionPlanes[activeIdx];
          const vis = this.planeVisuals[activeIdx];
          if (activePl && activePl.enabled && vis && vis.group.visible) {
            if (this.followView && !this._isPointInViewFrustum(activePl.origin)) {
              const planePt = anchor.tetherTo || (!this.customPivotGl ? anchor.pos : null);
              if (planePt) {
                vis.group.position.copy(planePt);
              } else {
                const n = activePl.normal.clone().normalize();
                const d = this._tmpV1.subVectors(anchor.pos, activePl.origin).dot(n);
                vis.group.position.copy(anchor.pos).addScaledVector(n, -d);
              }
            } else {
              vis.group.position.copy(activePl.origin);
            }
          }
        }
      } else if (this._dragState.startTetherTarget && this._lastTetherTarget) {
        this._updateTetherLine(this._activeGizmoPos, this._lastTetherTarget);
      }

      if (this.boxMoveGroup.visible) {
        this.boxMoveGroup.position.copy(this._activeGizmoPos);
      }
      if (this.boxScaleGroup.visible) {
        this.boxScaleGroup.position.copy(this._activeGizmoPos);
      }
      if (this.planeMoveGroup.visible) {
        this.planeMoveGroup.position.copy(this._activeGizmoPos);
      }
      if (this.rotateGroup.visible) {
        this.rotateGroup.position.copy(this._activeGizmoPos);
      }
    }

    updateScaleForCamera() {
      if (!this.gizmoRoot.visible) {
        if (this._tetherLine) this._tetherLine.visible = false;
        return;
      }

      this._updateGizmoAnchorForCamera();

      const scaleForPos = (pos, factor) => {
        const worldHalfH = this._getWorldHalfHeightAt(pos);
        return Math.max(0.02, worldHalfH * factor);
      };

      if (this.boxFacesGroup.visible) {
        for (const h of this.boxFaceHandles) {
          const s = scaleForPos(h.group.position, 0.22);
          h.group.scale.setScalar(s);
        }
      }
      if (this.boxMoveGroup.visible) {
        const s = scaleForPos(this.boxMoveGroup.position, 0.30);
        this.boxMoveGroup.scale.setScalar(s);
      }
      if (this.boxScaleGroup.visible) {
        const s = scaleForPos(this.boxScaleGroup.position, 0.30);
        this.boxScaleGroup.scale.setScalar(s);
      }
      if (this.planeMoveGroup.visible) {
        const s = scaleForPos(this.planeMoveGroup.position, 0.30);
        this.planeMoveGroup.scale.setScalar(s);
      }
      if (this.rotateGroup.visible) {
        const s = scaleForPos(this.rotateGroup.position, 0.28);
        this.rotateGroup.scale.setScalar(s);
      }
    }

    _updateBoxFaceHighlight() {
      const h = (this._dragState && this._dragState.handle) || this._hoveredHandle;
      if (!h || h.kind !== "box-face" || !this.boxOverlayGroup.visible) {
        this.boxFaceHighlight.visible = false;
        return;
      }
      const hs = this.sceneMgr.sectionBoxHalfSize;
      this.boxFaceHighlight.visible = true;
      this.boxFaceHighlightMat.color.setHex(this._dragState ? COLOR_HOVER : h.baseColor);
      this.boxFaceHighlightMat.opacity = this._dragState ? 0.26 : 0.14;

      if (h.axis === "x") {
        this.boxFaceHighlight.position.set(h.sign * hs.x, 0, 0);
        this.boxFaceHighlight.rotation.set(0, Math.PI * 0.5, 0);
        this.boxFaceHighlight.scale.set(hs.z, hs.y, 1);
      } else if (h.axis === "y") {
        this.boxFaceHighlight.position.set(0, h.sign * hs.y, 0);
        this.boxFaceHighlight.rotation.set(Math.PI * 0.5, 0, 0);
        this.boxFaceHighlight.scale.set(hs.x, hs.z, 1);
      } else {
        this.boxFaceHighlight.position.set(0, 0, h.sign * hs.z);
        this.boxFaceHighlight.rotation.set(0, 0, 0);
        this.boxFaceHighlight.scale.set(hs.x, hs.y, 1);
      }
    }

    _setHoveredHandle(handle) {
      const prevPlaneIdx = this._hoveredPlaneIdx;
      const nextPlaneIdx = (handle && handle.kind === "plane-select") ? handle.planeIndex : -1;
      if (this._hoveredHandle === handle && prevPlaneIdx === nextPlaneIdx) return;

      if (this._hoveredHandle && (!this._dragState || this._dragState.handle !== this._hoveredHandle)) {
        if (this._hoveredHandle.visualMat) {
          this._hoveredHandle.visualMat.color.setHex(this._hoveredHandle.baseColor);
          const base = typeof this._hoveredHandle.baseOpacity === "number" ? this._hoveredHandle.baseOpacity : 1.0;
          this._hoveredHandle.visualMat.opacity = Math.min(1.0, base * this.gizmoOpacity);
        }
        if (this._hoveredHandle.borderMat) {
          this._hoveredHandle.borderMat.color.setHex(this._hoveredHandle.baseColor);
        }
      }

      this._hoveredHandle = handle;
      this._hoveredPlaneIdx = nextPlaneIdx;

      if (this._hoveredHandle) {
        if (this._hoveredHandle.kind === "plane-select") {
          this.canvas.style.cursor = "pointer";
        } else {
          if (this._hoveredHandle.visualMat) {
            this._hoveredHandle.visualMat.color.setHex(COLOR_HOVER);
            if (typeof this._hoveredHandle.hoverOpacity === "number") {
              this._hoveredHandle.visualMat.opacity = Math.min(1.0, this._hoveredHandle.hoverOpacity * this.gizmoOpacity);
            }
          }
          if (this._hoveredHandle.borderMat) {
            this._hoveredHandle.borderMat.color.setHex(COLOR_HOVER);
          }
          this.canvas.style.cursor = this._dragState ? "grabbing" : "grab";
        }
      } else if (!this._dragState) {
        if (this.canvas.style.cursor === "grab" ||
            this.canvas.style.cursor === "grabbing" ||
            this.canvas.style.cursor === "pointer") {
          this.canvas.style.cursor = "";
        }
      }

      if (prevPlaneIdx !== nextPlaneIdx && this.planesOverlayGroup.visible) {
        this.syncFromScene();
      }
      this._updateBoxFaceHighlight();
      if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
    }

    _rayFromClient(clientX, clientY) {
      const rect = this.canvas.getBoundingClientRect();
      const ndcX = ((clientX - rect.left) / rect.width) * 2 - 1;
      const ndcY = -((clientY - rect.top) / rect.height) * 2 + 1;
      const cam = this.camera;
      cam.updateMatrixWorld();
      this.raycaster.setFromCamera(new THREE.Vector2(ndcX, ndcY), cam);
      if (cam.isOrthographicCamera && cam.near < 0) {
        this.raycaster.ray.origin.addScaledVector(this.raycaster.ray.direction, cam.near);
      }
      return this.raycaster.ray;
    }

    _projectRayToAxisParam(ray, origin, worldAxis, maxRange) {
      const u = ray.direction;
      const v = worldAxis;
      const w = new THREE.Vector3().subVectors(ray.origin, origin);
      const a = u.dot(u);
      const b = u.dot(v);
      const c = v.dot(v);
      const d = u.dot(w);
      const e = v.dot(w);
      const denom = a * c - b * b;

      if (Math.abs(denom) >= 2e-3) {
        const sc = (b * e - c * d) / denom;
        const tc = (a * e - b * d) / denom;
        if (sc > 0.05 && Number.isFinite(tc) && Math.abs(tc) <= maxRange) {
          return tc;
        }
      }
      return null;
    }

    _computeScreenAxisDir(origin, worldAxis) {
      const rect = this.canvas.getBoundingClientRect();
      const cam = this.camera;
      const step = cam.isOrthographicCamera
        ? Math.max(0.01, this._getWorldHalfHeightAt(origin) * 0.15)
        : Math.max(0.5, cam.position.distanceTo(origin)) * 0.1;
      const p0 = origin.clone().project(cam);
      const p1 = origin.clone().addScaledVector(worldAxis, step).project(cam);
      const dx = (p1.x - p0.x) * 0.5 * rect.width;
      const dy = -(p1.y - p0.y) * 0.5 * rect.height;
      const len = Math.hypot(dx, dy);
      if (!Number.isFinite(len) || len < 1e-3) {
        const fallbackMetersPerPx = (this._getWorldHalfHeightAt(origin) * 2) / Math.max(100, rect.height);
        return { x: 1, y: 0, metersPerPx: fallbackMetersPerPx };
      }
      return { x: dx / len, y: dy / len, metersPerPx: step / len };
    }

    hitTest(clientX, clientY) {
      if (!this.gizmoRoot.visible && !this.planesOverlayGroup.visible) return null;
      if (this.isInteractionAllowed && !this.isInteractionAllowed()) return null;
      this._rayFromClient(clientX, clientY);

      // 1. Highest priority: 3D gizmo arrows, rings, scale handles, and planar move squares
      if (this.gizmoRoot.visible && this._hitMeshes.length > 0) {
        this.gizmoRoot.updateMatrixWorld(true);
        const hits = this.raycaster.intersectObjects(this._hitMeshes, false);
        if (hits.length > 0 && hits[0].object.userData.gizmoHandle) {
          return hits[0].object.userData.gizmoHandle;
        }
      }

      // 2. Lower priority: direct 3D click-to-select any enabled inactive cutting plane quad
      const sm = this.sceneMgr;
      if (this.planesOverlayGroup.visible && sm.sectionMode === "planes") {
        const planeQuads = [];
        for (let i = 0; i < this.planeVisuals.length; i++) {
          if (i === sm.activeSectionPlaneIndex) continue;
          const pl = sm.sectionPlanes[i];
          const vis = this.planeVisuals[i];
          if (pl && pl.enabled && vis && vis.group.visible) {
            planeQuads.push(vis.quad);
          }
        }
        if (planeQuads.length > 0) {
          this.planesOverlayGroup.updateMatrixWorld(true);
          const pHits = this.raycaster.intersectObjects(planeQuads, false);
          if (pHits.length > 0 && typeof pHits[0].object.userData.sectionPlaneIndex === "number") {
            const idx = pHits[0].object.userData.sectionPlaneIndex;
            return {
              id: `plane-select-${idx}`,
              kind: "plane-select",
              planeIndex: idx,
              baseColor: 0x38bdf8,
              visualMat: null
            };
          }
        }
      }

      return null;
    }

    _snapshotSectionPlanes() {
      return this.sceneMgr.sectionPlanes.map((p) => ({
        origin: p.origin.clone(),
        normal: p.normal.clone(),
        alignment: p.alignment
      }));
    }

    _restoreSectionPlanesFromSnapshot(snap) {
      if (!Array.isArray(snap)) return;
      const sm = this.sceneMgr;
      for (let i = 0; i < Math.min(sm.sectionPlanes.length, snap.length); i++) {
        sm.sectionPlanes[i].origin.copy(snap[i].origin);
        sm.sectionPlanes[i].normal.copy(snap[i].normal);
        sm.sectionPlanes[i].alignment = snap[i].alignment;
      }
    }

    _countActiveAffectedPlanes() {
      const sm = this.sceneMgr;
      if (sm.sectionMode !== "planes") return 0;
      if (!sm.sectionPlanesLinked) return 1;
      let n = 0;
      for (const pl of sm.sectionPlanes) {
        if (pl && pl.enabled) n++;
      }
      return Math.max(1, n);
    }

    onPointerDown(e) {
      if (e.button !== 0) return false;
      if (this.isInteractionAllowed && !this.isInteractionAllowed()) return false;
      const handle = this.hitTest(e.clientX, e.clientY);
      if (!handle) return false;

      const sm = this.sceneMgr;

      // Direct 3D click-to-select inactive cutting plane
      if (handle.kind === "plane-select") {
        sm.activeSectionPlaneIndex = handle.planeIndex;
        this._hoveredPlaneIdx = -1;
        this._setHoveredHandle(null);
        sm.updateClippingPlanes();
        this._lastDragEndTime = performance.now();
        if (this.onPlaneSelected) this.onPlaneSelected(handle.planeIndex);
        if (this.onChanged) this.onChanged();
        return true;
      }

      const ray = this._rayFromClient(e.clientX, e.clientY);
      this._setHoveredHandle(handle);
      this.canvas.style.cursor = "grabbing";

      const bSize = new THREE.Vector3().subVectors(sm.sceneBoundsGl.max, sm.sceneBoundsGl.min);
      const maxRange = Math.max(500, bSize.length() * 5);

      if (handle.kind === "box-face" || handle.kind === "box-move" || handle.kind === "box-scale" || handle.kind === "plane-move") {
        let origin;
        let worldAxis;
        let startFaceLocals = null;

        if (handle.kind === "box-face") {
          worldAxis = handle.localDir.clone().applyQuaternion(sm.sectionBoxQuaternion).normalize();
          origin = handle.group.position.clone();
          const invQ = sm.sectionBoxQuaternion.clone().invert();
          startFaceLocals = this.boxFaceHandles.map((fh) =>
            fh.group.position.clone().sub(sm.sectionBoxCenter).applyQuaternion(invQ)
          );
        } else if (handle.kind === "box-scale") {
          worldAxis = handle.localDir.clone().applyQuaternion(sm.sectionBoxQuaternion).normalize();
          origin = this._activeGizmoPos.clone();
        } else if (handle.kind === "box-move") {
          worldAxis = handle.localDir.clone().normalize();
          origin = this._activeGizmoPos.clone();
        } else {
          const pl = sm.sectionPlanes[sm.activeSectionPlaneIndex];
          if (!pl) return false;
          worldAxis = handle.localDir.clone().normalize();
          origin = this._activeGizmoPos.clone();
        }

        const startParam = this._projectRayToAxisParam(ray, origin, worldAxis, maxRange);
        const screenAxis = this._computeScreenAxisDir(origin, worldAxis);
        const activePl = sm.sectionPlanes[sm.activeSectionPlaneIndex];

        this._dragState = {
          type: "linear",
          handle,
          origin,
          worldAxis,
          maxRange,
          startParam,
          screenAxis,
          startClientX: e.clientX,
          startClientY: e.clientY,
          startBoxCenter: sm.sectionBoxCenter.clone(),
          startBoxHalfSize: sm.sectionBoxHalfSize.clone(),
          startPlaneOrigin: activePl ? activePl.origin.clone() : new THREE.Vector3(),
          startPlanes: this._snapshotSectionPlanes(),
          startGizmoPos: this._activeGizmoPos.clone(),
          startCustomPivot: this.customPivotGl ? this.customPivotGl.clone() : null,
          startTetherTarget: this._lastTetherTarget ? this._lastTetherTarget.clone() : null,
          startFaceLocals
        };
        this._updateBoxFaceHighlight();
        return true;
      }

      if (handle.kind === "box-move-plane" || handle.kind === "plane-move-uv") {
        if (handle.kind === "plane-move-uv" && !sm.sectionPlanes[sm.activeSectionPlaneIndex]) {
          return false;
        }
        const origin = this._activeGizmoPos.clone();
        const worldAxisA = handle.localAxisA.clone().normalize();
        const worldAxisB = handle.localAxisB.clone().normalize();
        const worldNormal = handle.localNormal.clone().normalize();
        const dragPlane = new THREE.Plane().setFromNormalAndCoplanarPoint(worldNormal, origin);

        const camDir = new THREE.Vector3();
        this.camera.getWorldDirection(camDir);
        const isEdgeOn = Math.abs(camDir.dot(worldNormal)) < 0.12;
        const startHit = new THREE.Vector3();
        const hasPlaneHit = !isEdgeOn && ray.intersectPlane(dragPlane, startHit) !== null &&
          startHit.distanceTo(origin) <= maxRange;

        this._dragState = {
          type: "planar",
          handle,
          origin,
          worldAxisA,
          worldAxisB,
          worldNormal,
          dragPlane,
          maxRange,
          startHit: hasPlaneHit ? startHit : null,
          screenAxisA: this._computeScreenAxisDir(origin, worldAxisA),
          screenAxisB: this._computeScreenAxisDir(origin, worldAxisB),
          startClientX: e.clientX,
          startClientY: e.clientY,
          startBoxCenter: sm.sectionBoxCenter.clone(),
          startPlanes: this._snapshotSectionPlanes(),
          startGizmoPos: this._activeGizmoPos.clone(),
          startCustomPivot: this.customPivotGl ? this.customPivotGl.clone() : null,
          startTetherTarget: this._lastTetherTarget ? this._lastTetherTarget.clone() : null
        };
        return true;
      }

      if (handle.kind === "box-scale-uniform") {
        this._dragState = {
          type: "scale-uniform",
          handle,
          origin: this._activeGizmoPos.clone(),
          startClientX: e.clientX,
          startClientY: e.clientY,
          startBoxHalfSize: sm.sectionBoxHalfSize.clone(),
          startGizmoPos: this._activeGizmoPos.clone(),
          startCustomPivot: this.customPivotGl ? this.customPivotGl.clone() : null,
          startTetherTarget: this._lastTetherTarget ? this._lastTetherTarget.clone() : null
        };
        return true;
      }

      if (handle.kind === "rotate") {
        const activePl = sm.sectionPlanes[sm.activeSectionPlaneIndex];
        const origin = this._activeGizmoPos.clone();
        const worldAxis = handle.localAxis.clone().normalize();
        const rotPlane = new THREE.Plane().setFromNormalAndCoplanarPoint(worldAxis, origin);

        const camDir = new THREE.Vector3();
        this.camera.getWorldDirection(camDir);
        const isEdgeOn = Math.abs(camDir.dot(worldAxis)) < 0.18;

        const startHit = new THREE.Vector3();
        const hasPlaneHit = !isEdgeOn && ray.intersectPlane(rotPlane, startHit) !== null && startHit.distanceToSquared(origin) > 1e-6;
        const startVec = hasPlaneHit ? startHit.clone().sub(origin).normalize() : null;

        this._dragState = {
          type: "rotate",
          handle,
          origin,
          worldAxis,
          rotPlane,
          startVec,
          startClientX: e.clientX,
          startBoxCenter: sm.sectionBoxCenter.clone(),
          startBoxQuat: sm.sectionBoxQuaternion.clone(),
          startPlaneNormal: activePl ? activePl.normal.clone() : new THREE.Vector3(0, -1, 0),
          startPlanes: this._snapshotSectionPlanes(),
          startGizmoPos: this._activeGizmoPos.clone(),
          startCustomPivot: this.customPivotGl ? this.customPivotGl.clone() : null,
          startTetherTarget: this._lastTetherTarget ? this._lastTetherTarget.clone() : null
        };
        return true;
      }

      return false;
    }

    _bindEvents() {
      window.addEventListener("mousemove", (e) => {
        if (this._dragState) {
          this._onDragMove(e);
          return;
        }
        if (this.cameraCtrl._isDragging) return;
        if ((!this.gizmoRoot.visible && !this.planesOverlayGroup.visible) ||
            (this.isInteractionAllowed && !this.isInteractionAllowed())) {
          if (this._hoveredHandle) this._setHoveredHandle(null);
          return;
        }
        const rect = this.canvas.getBoundingClientRect();
        if (e.clientX < rect.left || e.clientX > rect.right || e.clientY < rect.top || e.clientY > rect.bottom) {
          if (this._hoveredHandle) this._setHoveredHandle(null);
          return;
        }
        const hit = this.hitTest(e.clientX, e.clientY);
        this._setHoveredHandle(hit);
      });

      window.addEventListener("touchmove", (e) => {
        if (!this._dragState || e.touches.length !== 1) return;
        e.preventDefault();
        const t = e.touches[0];
        this._onDragMove({ clientX: t.clientX, clientY: t.clientY, shiftKey: false });
      }, { passive: false });

      const endDrag = () => {
        if (!this._dragState) return;
        const prevHandle = this._dragState.handle;
        this._dragState = null;
        this._lastDragEndTime = performance.now();
        if (prevHandle && prevHandle !== this._hoveredHandle) {
          if (prevHandle.visualMat) {
            prevHandle.visualMat.color.setHex(prevHandle.baseColor);
            if (typeof prevHandle.baseOpacity === "number") {
              prevHandle.visualMat.opacity = prevHandle.baseOpacity;
            }
          }
          if (prevHandle.borderMat) {
            prevHandle.borderMat.color.setHex(prevHandle.baseColor);
          }
        }
        if (this._hoveredHandle && (!this.isInteractionAllowed || this.isInteractionAllowed())) {
          this.canvas.style.cursor = this._hoveredHandle.kind === "plane-select" ? "pointer" : "grab";
        } else if (this.canvas.style.cursor === "grab" ||
                   this.canvas.style.cursor === "grabbing" ||
                   this.canvas.style.cursor === "pointer") {
          this.canvas.style.cursor = "";
        }
        this._updateBoxFaceHighlight();
        if (this.onDragHud) this.onDragHud(null);
        if (this.sceneMgr.requestRender) this.sceneMgr.requestRender();
      };

      window.addEventListener("mouseup", endDrag);
      window.addEventListener("touchend", endDrag);
      window.addEventListener("touchcancel", endDrag);
      window.addEventListener("blur", endDrag);
    }

    _onDragMove(e) {
      const ds = this._dragState;
      const sm = this.sceneMgr;
      const ray = this._rayFromClient(e.clientX, e.clientY);

      let hudMode = "move";
      let deltaVecGl = [0, 0, 0];
      let angleDeg = 0;
      let alreadyUpdatedClips = false;

      if (ds.type === "linear") {
        let delta = null;
        if (ds.startParam !== null) {
          const curParam = this._projectRayToAxisParam(ray, ds.origin, ds.worldAxis, ds.maxRange);
          if (curParam !== null) {
            delta = curParam - ds.startParam;
          }
        }
        if (delta === null || !Number.isFinite(delta)) {
          const pxDx = e.clientX - ds.startClientX;
          const pxDy = e.clientY - ds.startClientY;
          const projPx = pxDx * ds.screenAxis.x + pxDy * ds.screenAxis.y;
          delta = projPx * ds.screenAxis.metersPerPx;
        }
        if (!Number.isFinite(delta)) return;
        delta = Math.max(-ds.maxRange, Math.min(ds.maxRange, delta));

        if (ds.handle.kind === "box-face") {
          hudMode = "face";
          const axis = ds.handle.axis;
          const startHalf = ds.startBoxHalfSize[axis];
          const minSize = 0.1;
          let effectiveDelta = Math.max(minSize - 2.0 * startHalf, delta);
          if (e.shiftKey) {
            effectiveDelta = Math.max(minSize - 2.0 * startHalf, Math.round(effectiveDelta * 10) / 10);
          }
          sm.sectionBoxHalfSize.copy(ds.startBoxHalfSize);
          sm.sectionBoxHalfSize[axis] = startHalf + effectiveDelta * 0.5;
          sm.sectionBoxCenter.copy(ds.startBoxCenter).addScaledVector(ds.worldAxis, effectiveDelta * 0.5);
          const dv = ds.worldAxis.clone().multiplyScalar(effectiveDelta);
          deltaVecGl = [dv.x, dv.y, dv.z];
        } else if (ds.handle.kind === "box-move") {
          hudMode = "move";
          if (e.shiftKey) delta = Math.round(delta * 10) / 10;
          const dv = ds.worldAxis.clone().multiplyScalar(delta);
          sm.sectionBoxCenter.copy(ds.startBoxCenter).add(dv);
          if (ds.startGizmoPos) this._activeGizmoPos.copy(ds.startGizmoPos).add(dv);
          else this._activeGizmoPos.copy(sm.sectionBoxCenter);
          if (ds.startCustomPivot && this.customPivotGl) this.customPivotGl.copy(ds.startCustomPivot).add(dv);
          if (ds.startTetherTarget && this._lastTetherTarget) this._lastTetherTarget.copy(ds.startTetherTarget).add(dv);
          deltaVecGl = [dv.x, dv.y, dv.z];
        } else if (ds.handle.kind === "box-scale") {
          hudMode = "scale";
          const axis = ds.handle.axis;
          const startHalf = ds.startBoxHalfSize[axis];
          let nextHalf = Math.max(0.05, startHalf + delta);
          if (e.shiftKey) {
            nextHalf = Math.max(0.1, Math.round(nextHalf * 10) / 10);
          }
          sm.sectionBoxHalfSize.copy(ds.startBoxHalfSize);
          sm.sectionBoxHalfSize[axis] = nextHalf;
          const dv = ds.worldAxis.clone().multiplyScalar((nextHalf - startHalf) * 2.0);
          deltaVecGl = [dv.x, dv.y, dv.z];
        } else if (ds.handle.kind === "plane-move") {
          hudMode = "plane-move";
          if (e.shiftKey) delta = Math.round(delta * 10) / 10;
          const dv = ds.worldAxis.clone().multiplyScalar(delta);
          if (ds.startGizmoPos) this._activeGizmoPos.copy(ds.startGizmoPos).add(dv);
          else if (ds.startPlaneOrigin) this._activeGizmoPos.copy(ds.startPlaneOrigin).add(dv);
          if (ds.startCustomPivot && this.customPivotGl) this.customPivotGl.copy(ds.startCustomPivot).add(dv);
          if (ds.startTetherTarget && this._lastTetherTarget) this._lastTetherTarget.copy(ds.startTetherTarget).add(dv);
          this._restoreSectionPlanesFromSnapshot(ds.startPlanes);
          sm.translateSectionPlanes(dv, sm.sectionPlanesLinked);
          alreadyUpdatedClips = true;
          deltaVecGl = [dv.x, dv.y, dv.z];
        }
      } else if (ds.type === "planar") {
        const deltaVec = new THREE.Vector3();
        const curHit = new THREE.Vector3();
        if (ds.startHit && ray.intersectPlane(ds.dragPlane, curHit) && curHit.distanceTo(ds.origin) <= ds.maxRange) {
          deltaVec.subVectors(curHit, ds.startHit);
        } else {
          const pxDx = e.clientX - ds.startClientX;
          const pxDy = e.clientY - ds.startClientY;
          const dA = (pxDx * ds.screenAxisA.x + pxDy * ds.screenAxisA.y) * ds.screenAxisA.metersPerPx;
          const dB = (pxDx * ds.screenAxisB.x + pxDy * ds.screenAxisB.y) * ds.screenAxisB.metersPerPx;
          deltaVec.addScaledVector(ds.worldAxisA, dA).addScaledVector(ds.worldAxisB, dB);
        }
        if (e.shiftKey) {
          const a = Math.round(deltaVec.dot(ds.worldAxisA) * 10) / 10;
          const b = Math.round(deltaVec.dot(ds.worldAxisB) * 10) / 10;
          deltaVec.copy(ds.worldAxisA).multiplyScalar(a).addScaledVector(ds.worldAxisB, b);
        }
        if (deltaVec.length() > ds.maxRange) {
          deltaVec.setLength(ds.maxRange);
        }
        deltaVecGl = [deltaVec.x, deltaVec.y, deltaVec.z];

        if (ds.handle.kind === "box-move-plane") {
          hudMode = "move-plane";
          sm.sectionBoxCenter.copy(ds.startBoxCenter).add(deltaVec);
          if (ds.startGizmoPos) this._activeGizmoPos.copy(ds.startGizmoPos).add(deltaVec);
          else this._activeGizmoPos.copy(sm.sectionBoxCenter);
          if (ds.startCustomPivot && this.customPivotGl) this.customPivotGl.copy(ds.startCustomPivot).add(deltaVec);
          if (ds.startTetherTarget && this._lastTetherTarget) this._lastTetherTarget.copy(ds.startTetherTarget).add(deltaVec);
        } else if (ds.handle.kind === "plane-move-uv") {
          hudMode = "plane-move-uv";
          if (ds.startGizmoPos) this._activeGizmoPos.copy(ds.startGizmoPos).add(deltaVec);
          else if (ds.origin) this._activeGizmoPos.copy(ds.origin).add(deltaVec);
          if (ds.startCustomPivot && this.customPivotGl) this.customPivotGl.copy(ds.startCustomPivot).add(deltaVec);
          if (ds.startTetherTarget && this._lastTetherTarget) this._lastTetherTarget.copy(ds.startTetherTarget).add(deltaVec);
          this._restoreSectionPlanesFromSnapshot(ds.startPlanes);
          sm.translateSectionPlanes(deltaVec, sm.sectionPlanesLinked);
          alreadyUpdatedClips = true;
        }
      } else if (ds.type === "scale-uniform") {
        hudMode = "scale-uniform";
        const dragPx = (e.clientX - ds.startClientX) - (e.clientY - ds.startClientY);
        let factor = Math.max(0.05, Math.min(20.0, 1.0 + dragPx * 0.005));
        if (e.shiftKey) {
          factor = Math.max(0.1, Math.round(factor * 10) / 10);
        }
        sm.sectionBoxHalfSize.set(
          Math.max(0.05, ds.startBoxHalfSize.x * factor),
          Math.max(0.05, ds.startBoxHalfSize.y * factor),
          Math.max(0.05, ds.startBoxHalfSize.z * factor)
        );
      } else if (ds.type === "rotate") {
        let angle = 0;
        const curHit = new THREE.Vector3();
        if (ds.startVec && ray.intersectPlane(ds.rotPlane, curHit) && curHit.distanceToSquared(ds.origin) > 1e-6) {
          const curVec = curHit.sub(ds.origin).normalize();
          const cross = new THREE.Vector3().crossVectors(ds.startVec, curVec);
          angle = Math.atan2(cross.dot(ds.worldAxis), ds.startVec.dot(curVec));
        } else {
          angle = (e.clientX - ds.startClientX) * 0.01;
        }
        if (e.shiftKey) {
          const snap = Math.PI / 36; // 5-degree snap
          angle = Math.round(angle / snap) * snap;
        }
        angleDeg = (angle * 180) / Math.PI;

        const qDelta = new THREE.Quaternion().setFromAxisAngle(ds.worldAxis, angle);
        if (sm.sectionMode === "box") {
          hudMode = "rotate";
          sm.sectionBoxQuaternion.copy(qDelta).multiply(ds.startBoxQuat).normalize();
          if (ds.startBoxCenter) {
            sm.sectionBoxCenter
              .copy(ds.startBoxCenter)
              .sub(ds.origin)
              .applyQuaternion(qDelta)
              .add(ds.origin);
          }
        } else {
          hudMode = "plane-rotate";
          this._restoreSectionPlanesFromSnapshot(ds.startPlanes);
          sm.rotateSectionPlanes(qDelta, ds.origin, sm.sectionPlanesLinked);
          alreadyUpdatedClips = true;
        }
      }

      if (!alreadyUpdatedClips) {
        sm.updateClippingPlanes();
      }
      if (this.onDragHud) {
        this.onDragHud({
          mode: hudMode,
          handleId: ds.handle.id,
          deltaVecGl,
          angleDeg,
          boxSizeGl: sm.sectionMode === "box"
            ? [sm.sectionBoxHalfSize.x * 2, sm.sectionBoxHalfSize.y * 2, sm.sectionBoxHalfSize.z * 2]
            : null,
          linkedCount: this._countActiveAffectedPlanes(),
          clientX: e.clientX,
          clientY: e.clientY,
          snapped: !!e.shiftKey
        });
      }
      if (this.onChanged) this.onChanged();
    }
  }

  window.P3D = window.P3D || {};
  window.P3D.SectionGizmoController = SectionGizmoController;
})();
