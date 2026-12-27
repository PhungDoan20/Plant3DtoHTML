(function () {
  "use strict";

  const STATE_HIDDEN = 0;
  const STATE_GHOST = 64;
  const STATE_NORMAL = 192;
  const STATE_SELECTED = 255;
  const ALLOWED_COLOR_MODES = new Set(["original", "line", "service", "spec", "category", "sourceModel", "size"]);

  const VERTEX_SHADER = `
    attribute float aCompId;
    uniform sampler2D uStateTex;
    uniform float uTexHeight;
    uniform float uPassMode; // 0 = Opaque, 1 = Ghost, 2 = Picking, 3 = Insul Translucent, 4 = Insul Depth PrePass, 5 = Insul Solid Cladding

    varying vec3 vWorldPos;
    varying vec3 vNormal;
    varying vec3 vColor;
    varying float vStateByte;
    varying float vCompId;

    mat3 cofactor3(mat3 m) {
      return mat3(
        cross(m[1], m[2]),
        cross(m[2], m[0]),
        cross(m[0], m[1])
      );
    }

    void main() {
      float cid = floor(aCompId + 0.5);
      float row = floor(cid / 1024.0);
      float col = cid - row * 1024.0;
      vec2 sUv = vec2((col + 0.5) / 1024.0, (row + 0.5) / uTexHeight);
      vec4 state = texture2D(uStateTex, sUv);
      float stateByte = floor(state.a * 255.0 + 0.5);

      // Filter visibility per pass
      bool visible = true;
      if (stateByte < 10.0) {
        visible = false; // Hidden
      } else if (uPassMode < 0.5) {
        // Opaque pass: render NORMAL (192) and SELECTED (255)
        if (stateByte < 128.0) visible = false;
      } else if (uPassMode < 1.5) {
        // Ghost pass: render only GHOST (64)
        if (stateByte > 128.0) visible = false;
      } else if (uPassMode < 2.5) {
        // GPU Picking pass: pick only visible non-ghosted components
        if (stateByte < 128.0) visible = false;
      } else {
        // Insulation passes (3 = Translucent, 4 = Depth PrePass, 5 = Solid Cladding): render on visible non-ghosted components
        if (stateByte < 128.0) visible = false;
      }

      if (!visible) {
        gl_Position = vec4(2.0, 2.0, 2.0, 0.0);
        return;
      }

      vec4 localPos = vec4(position, 1.0);
      vec3 localNorm = normal;

      #ifdef USE_INSTANCING
        localPos = instanceMatrix * localPos;
        mat3 instMat3 = mat3(instanceMatrix);
        localNorm = cofactor3(instMat3) * localNorm;
      #endif

      vec4 worldPos = modelMatrix * localPos;
      vWorldPos = worldPos.xyz;
      vec3 worldNorm = mat3(modelMatrix) * localNorm;
      float nLenSq = dot(worldNorm, worldNorm);
      vNormal = nLenSq > 1e-12 ? (worldNorm * inversesqrt(nLenSq)) : vec3(0.0, 1.0, 0.0);
      vColor = state.rgb;
      vStateByte = stateByte;
      vCompId = cid;

      gl_Position = projectionMatrix * viewMatrix * worldPos;
    }
  `;

  const FRAGMENT_SHADER = `
    uniform float uPassMode; // 0 = Opaque, 1 = Ghost, 2 = Picking, 3 = Insul Translucent, 4 = Insul Depth PrePass, 5 = Insul Solid Cladding
    uniform int uClipCount;
    uniform vec4 uClipPlanes[7];
    uniform float uHoveredCompId;
    uniform vec3 uSelectionColor;
    uniform float uInsulationOpacity;
    uniform float uColorByActive;
    uniform float uSectionCutTint;

    varying vec3 vWorldPos;
    varying vec3 vNormal;
    varying vec3 vColor;
    varying float vStateByte;
    varying float vCompId;

    void main() {
      float minClipDist = 1e6;
      for (int i = 0; i < 7; i++) {
        if (i < uClipCount) {
          float cd = dot(vWorldPos, uClipPlanes[i].xyz) + uClipPlanes[i].w;
          if (cd < -0.0005) {
            discard;
          }
          minClipDist = min(minClipDist, cd);
        }
      }

      // PassMode 4: Insulation Depth Pre-Pass (colorWrite = false, clip-aware depth write only)
      if (uPassMode > 3.5 && uPassMode < 4.5) {
        gl_FragColor = vec4(0.0);
        return;
      }

      // PassMode 2: 24-bit GPU Component ID Picking
      if (uPassMode > 1.5 && uPassMode < 2.5) {
        float id = floor(vCompId + 0.5);
        float r = floor(id / 65536.0);
        float rem = id - r * 65536.0;
        float g = floor(rem / 256.0);
        float b = rem - g * 256.0;
        gl_FragColor = vec4(r / 255.0, g / 255.0, b / 255.0, 1.0);
        return;
      }

      vec3 N = normalize(gl_FrontFacing ? vNormal : -vNormal);
      vec3 V = isOrthographic
        ? normalize(vec3(viewMatrix[0][2], viewMatrix[1][2], viewMatrix[2][2]))
        : normalize(cameraPosition - vWorldPos);

      // Studio 3-point CAD Engineering Lighting
      vec3 L1 = normalize(vec3(0.55, 0.78, 0.42));
      vec3 L2 = normalize(vec3(-0.62, 0.35, -0.58));
      float diff1 = max(dot(N, L1), 0.0);
      float diff2 = max(dot(N, L2), 0.0);
      float hemi = 0.5 * N.y + 0.5;
      float ambient = mix(0.26, 0.42, hemi);
      float ndotv = max(dot(N, V), 0.0);

      // PassMode 1: Ghost / X-Ray Pass
      if (uPassMode > 0.5 && uPassMode < 1.5) {
        float rim = pow(1.0 - ndotv, 1.8);
        vec3 ghostCol = mix(vec3(0.45, 0.58, 0.75), vColor, 0.25) + vec3(0.22, 0.32, 0.45) * rim;
        gl_FragColor = vec4(ghostCol, 0.14 + 0.14 * rim);
        return;
      }

      // PassMode 3: Translucent Pipe & Fitting Insulation (seam-free 2-pass depth pre-pass + Fresnel rim)
      if (uPassMode > 2.5 && uPassMode < 3.5) {
        float fresnel = pow(1.0 - ndotv, 2.2);
        vec3 H = normalize(L1 + V);
        float spec = pow(max(dot(N, H), 0.0), 32.0) * 0.22;
        vec3 insBase = mix(vec3(0.84, 0.90, 0.96), vColor, mix(0.08, 0.32, uColorByActive));
        vec3 insCol = insBase * (ambient + 0.52 * diff1 + 0.18 * diff2) + vec3(spec) + vec3(0.30, 0.38, 0.48) * fresnel;
        float alpha = clamp(uInsulationOpacity + fresnel * 0.36, 0.08, 0.92);

        if (vStateByte > 240.0) {
          insCol = mix(insCol, uSelectionColor, 0.58) + (uSelectionColor * 0.45 + vec3(0.08)) * fresnel;
          alpha = clamp(alpha + 0.16, 0.25, 0.92);
        } else if (abs(vCompId - uHoveredCompId) < 0.25 && uHoveredCompId > 0.5) {
          insCol = mix(insCol, mix(uSelectionColor, vec3(1.0), 0.35), 0.32);
          alpha = clamp(alpha + 0.08, 0.16, 0.92);
        }

        gl_FragColor = vec4(insCol, alpha);
        return;
      }

      // PassMode 5: Solid Metallic Cladding Jacket (Plant 3D / Navisworks satin aluminum finish)
      if (uPassMode > 4.5) {
        vec3 H1 = normalize(L1 + V);
        vec3 H2 = normalize(L2 + V);
        float satinSpec = pow(max(dot(N, H1), 0.0), 14.0) * 0.26 +
                          pow(max(dot(N, H1), 0.0), 48.0) * 0.32 +
                          pow(max(dot(N, H2), 0.0), 18.0) * 0.10;
        float rim = pow(1.0 - ndotv, 2.4);
        vec3 metalBase = mix(vec3(0.75, 0.79, 0.84), vColor, mix(0.10, 0.48, uColorByActive));

        if (vStateByte > 240.0) {
          metalBase = mix(metalBase, uSelectionColor, 0.62) + (uSelectionColor * 0.45 + vec3(0.08)) * rim;
        } else if (abs(vCompId - uHoveredCompId) < 0.25 && uHoveredCompId > 0.5) {
          metalBase = mix(metalBase, mix(uSelectionColor, vec3(1.0), 0.35), 0.28);
        }

        vec3 lit = metalBase * (ambient * 0.92 + 0.60 * diff1 + 0.26 * diff2) +
                   vec3(0.92, 0.95, 1.0) * satinSpec +
                   vec3(0.12, 0.14, 0.17) * rim;
        if (uClipCount > 0 && !gl_FrontFacing && uSectionCutTint > 0.5) {
          vec3 cutBase = mix(metalBase * 0.60, vec3(0.76, 0.42, 0.18), 0.42);
          lit = cutBase * (ambient * 0.92 + 0.48 * diff1 + 0.20 * diff2);
          if (minClipDist < 0.015) {
            float cutRim = 1.0 - (minClipDist / 0.015);
            lit = mix(lit, vec3(0.98, 0.68, 0.25), 0.38 + 0.42 * cutRim);
          }
        }
        gl_FragColor = vec4(lit, 1.0);
        return;
      }

      // PassMode 0: Opaque CAD Shaded + Specular + Selection / Hover Highlight
      vec3 H = normalize(L1 + V);
      float spec = pow(max(dot(N, H), 0.0), 28.0) * 0.24;
      vec3 baseCol = vColor;

      if (vStateByte > 240.0) {
        // Selected highlight (user-customizable color)
        float rim = pow(1.0 - ndotv, 2.0);
        baseCol = mix(baseCol, uSelectionColor, 0.65) + (uSelectionColor * 0.48 + vec3(0.10)) * rim;
      } else if (abs(vCompId - uHoveredCompId) < 0.25 && uHoveredCompId > 0.5) {
        baseCol = mix(baseCol, mix(uSelectionColor, vec3(1.0), 0.35), 0.30);
      }

      vec3 lit = baseCol * (ambient + 0.62 * diff1 + 0.24 * diff2) + vec3(spec);
      if (uClipCount > 0 && !gl_FrontFacing && uSectionCutTint > 0.5) {
        vec3 cutBase = mix(baseCol * 0.60, vec3(0.76, 0.42, 0.18), 0.42);
        lit = cutBase * (ambient * 0.92 + 0.48 * diff1 + 0.20 * diff2);
        if (minClipDist < 0.015) {
          float cutRim = 1.0 - (minClipDist / 0.015);
          lit = mix(lit, vec3(0.98, 0.68, 0.25), 0.38 + 0.42 * cutRim);
        }
      }
      gl_FragColor = vec4(lit, 1.0);
    }
  `;

  function hashStringColor(str) {
    if (!str || str === "Unassigned") return [128, 145, 165];
    let h = 2166136261 >>> 0;
    for (let i = 0; i < str.length; i++) {
      h ^= str.charCodeAt(i);
      h = Math.imul(h, 16777619) >>> 0;
    }
    // Golden-angle HSL palette for distinct engineering line/service colors
    const hue = ((h % 360) + (h >> 8) * 137.508) % 360;
    const sat = 0.68 + ((h & 0xff) / 255) * 0.22;
    const light = 0.48 + (((h >> 16) & 0xff) / 255) * 0.16;
    const c = (1 - Math.abs(2 * light - 1)) * sat;
    const x = c * (1 - Math.abs(((hue / 60) % 2) - 1));
    const m = light - c / 2;
    let r = 0, g = 0, b = 0;
    if (hue < 60) { r = c; g = x; }
    else if (hue < 120) { r = x; g = c; }
    else if (hue < 180) { g = c; b = x; }
    else if (hue < 240) { g = x; b = c; }
    else if (hue < 300) { r = x; b = c; }
    else { r = c; b = x; }
    return [
      Math.round((r + m) * 255),
      Math.round((g + m) * 255),
      Math.round((b + m) * 255)
    ];
  }

  class SceneManager {
    constructor(canvas, store) {
      this.canvas = canvas;
      this.store = store;

      this.renderer = new THREE.WebGLRenderer({
        canvas,
        antialias: true,
        stencil: true,
        preserveDrawingBuffer: false,
        powerPreference: "high-performance"
      });
      this.basePixelRatio = Math.min(window.devicePixelRatio || 1, 1.5);
      this.currentPixelRatio = this.basePixelRatio;
      this.renderer.setPixelRatio(this.currentPixelRatio);
      this.renderer.autoClear = false;

      this.sceneOpaque = new THREE.Scene();
      this.sceneInsulation = new THREE.Scene();

      this.perspectiveCamera = new THREE.PerspectiveCamera(45, 1, 0.05, 10000);
      this.perspectiveCamera.position.set(25, 18, 25);
      this.orthoCamera = new THREE.OrthographicCamera(-20, 20, 20, -20, -5000, 10000);
      this.orthoCamera.position.copy(this.perspectiveCamera.position);
      this.projectionMode = "perspective";
      this.orthoHalfHeight = 20;
      this.camera = this.perspectiveCamera;

      // Scene bounding box in WebGL meters
      this.sceneBoundsGl = {
        min: new THREE.Vector3(-10, -5, -10),
        max: new THREE.Vector3(10, 10, 10)
      };

      // Shared Uniforms across all draw calls
      this.clipPlanes = [];
      for (let i = 0; i < 7; i++) {
        this.clipPlanes.push(new THREE.Vector4(0, 1, 0, 1e9));
      }

      this.stateTexData = null;
      this.stateTexture = null;
      this.texHeight = 1;

      this.selectionColorHex = "#26c7ff";
      const initSelCol = new THREE.Color().setRGB(0x26 / 255, 0xc7 / 255, 0xff / 255);

      this.sharedUniforms = {
        uStateTex: { value: null },
        uTexHeight: { value: 1.0 },
        uPassMode: { value: 0.0 },
        uClipCount: { value: 0 },
        uClipPlanes: { value: this.clipPlanes },
        uHoveredCompId: { value: 0.0 },
        uSelectionColor: { value: initSelCol },
        uInsulationOpacity: { value: 0.35 },
        uColorByActive: { value: 0.0 },
        uSectionCutTint: { value: 1.0 }
      };

      this.opaqueMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.FrontSide,
        depthTest: true,
        depthWrite: true,
        transparent: false
      });

      this.ghostMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.DoubleSide,
        depthTest: true,
        depthWrite: false,
        transparent: true
      });

      // Pass 2A: Depth pre-pass for Translucent insulation (eliminates overlapping joint seams & inner caps)
      this.insulationDepthMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.FrontSide,
        depthTest: true,
        depthWrite: true,
        colorWrite: false,
        transparent: false
      });

      // Pass 2B: Single-blend stencil-guarded translucent insulation with Fresnel rim
      this.insulationMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.FrontSide,
        depthTest: true,
        depthWrite: false,
        depthFunc: THREE.LessEqualDepth,
        transparent: true,
        stencilWrite: true,
        stencilRef: 1,
        stencilFunc: THREE.NotEqualStencilFunc,
        stencilFail: THREE.KeepStencilOp,
        stencilZFail: THREE.KeepStencilOp,
        stencilZPass: THREE.ReplaceStencilOp
      });

      // Mode "solid": Opaque satin metallic cladding jacket (Plant 3D / Navisworks style)
      this.insulationSolidMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.FrontSide,
        depthTest: true,
        depthWrite: true,
        transparent: false
      });

      // Keep pickingMaterial.side synchronized with opaqueMaterial.side so back-culled geometry cannot be picked
      this.pickingMaterial = new THREE.ShaderMaterial({
        vertexShader: VERTEX_SHADER,
        fragmentShader: FRAGMENT_SHADER,
        uniforms: this.sharedUniforms,
        side: THREE.FrontSide,
        depthTest: true,
        depthWrite: true,
        transparent: false
      });

      // Helper overlay scene (Section wireframe/planes, Measure lines, Rubber-band preview)
      this.overlayScene = new THREE.Scene();
      this.gizmoScene = new THREE.Scene(); // Depth-cleared top-layer 3D Gizmo scene
      this.sectionBoxHelper = null;
      this.measureGroup = new THREE.Group();
      this.measurePreviewGroup = new THREE.Group();
      this.overlayScene.add(this.measureGroup);
      this.overlayScene.add(this.measurePreviewGroup);

      // Component Visibility & Selection Arrays
      this.compStates = new Uint8Array(1);   // STATE_NORMAL, STATE_GHOST, STATE_HIDDEN
      this.selectedCompIds = new Set();
      this.colorMode = "original"; // original, line, service, spec, category, sourceModel, size
      this.colorLegend = [];
      this.insulationMode = "translucent"; // "off" | "translucent" | "solid"
      this.insulationOpacity = 0.35;
      this.hasGhostItems = false;

      // On-Demand / Idle-Aware Render Flag
      this._needsRender = true;
      this._onRequestRender = null;

      // Full Navisworks Sectioning State (Box Mode + 6 Independent Cutting Planes)
      this.sectionEnabled = false;
      this.sectionMode = "box"; // "box" | "planes"
      this.sectionShowGizmo = true;
      this.sectionFollowView = true;
      this.sectionPlanesLinked = false;
      this.sectionCutTint = true;
      this.sectionBoxCenter = new THREE.Vector3(0, 2.5, 0);
      this.sectionBoxHalfSize = new THREE.Vector3(10, 7.5, 10);
      this.sectionBoxQuaternion = new THREE.Quaternion();
      this.sectionBoxMin = new THREE.Vector3(-10, -5, -10);
      this.sectionBoxMax = new THREE.Vector3(10, 10, 10);
      this.activeSectionPlaneIndex = 0;
      this.sectionPlanes = this._createDefaultSectionPlanes(new THREE.Vector3(0, 2.5, 0));
      this._sectionInitializedFromBounds = false;
      this.sectionGizmo = null;

      this.drawCallCount = 0;
      this._protoGeometries = new Map();
      this._pendingProtoInstances = new Map(); // protoId -> array of inst
      this._protoInstancedMeshes = [];
      this._insulProtoGeometries = new Map();
      this._pendingInsulProtoInstances = new Map();
      this._insulInstancedMeshes = [];
      this.motionCullAngularThreshold = 0.0;
      this._hasMotionCulledMeshes = false;

      this.onResize = null;
      this.resize();
      window.addEventListener("resize", () => this.resize());
      if (typeof ResizeObserver !== "undefined" && this.canvas.parentElement) {
        this._resizeObserver = new ResizeObserver(() => this.resize());
        this._resizeObserver.observe(this.canvas.parentElement);
      }
    }

    get showInsulation() {
      return this.insulationMode !== "off";
    }

    set showInsulation(val) {
      this.setInsulationMode(val ? "translucent" : "off");
    }

    requestRender() {
      this._needsRender = true;
      if (this._onRequestRender) this._onRequestRender();
    }

    setHoveredCompId(compId) {
      const next = compId > 0 ? compId : 0;
      if (this.sharedUniforms.uHoveredCompId.value !== next) {
        this.sharedUniforms.uHoveredCompId.value = next;
        this.requestRender();
      }
    }

    setInsulationMode(mode) {
      const normalized = (mode === "off" || mode === "solid") ? mode : "translucent";
      if (this.insulationMode === normalized) return;
      this.insulationMode = normalized;
      this.requestRender();
    }

    setInsulationOpacity(opacity01) {
      if (!Number.isFinite(opacity01)) return;
      const clamped = Math.max(0.10, Math.min(0.85, opacity01));
      this.insulationOpacity = clamped;
      this.sharedUniforms.uInsulationOpacity.value = clamped;
      this.requestRender();
    }

    _getSceneRadius() {
      const size = new THREE.Vector3().subVectors(this.sceneBoundsGl.max, this.sceneBoundsGl.min);
      return Math.max(10, size.length() * 0.5);
    }

    updateOrthoFrustum(halfHeight) {
      if (Number.isFinite(halfHeight) && halfHeight > 0) {
        this.orthoHalfHeight = Math.max(0.05, Math.min(50000, halfHeight));
      }
      const h = this.orthoHalfHeight;
      const aspect = Math.max(0.05, this.perspectiveCamera ? this.perspectiveCamera.aspect : 1);
      const w = h * aspect;
      this.orthoCamera.left = -w;
      this.orthoCamera.right = w;
      this.orthoCamera.top = h;
      this.orthoCamera.bottom = -h;
      this.orthoCamera.zoom = 1;
      this.orthoCamera.updateProjectionMatrix();
    }

    setProjectionMode(mode, targetVec3) {
      const nextMode = mode === "orthographic" ? "orthographic" : "perspective";
      if (nextMode === this.projectionMode) {
        this.camera = nextMode === "orthographic" ? this.orthoCamera : this.perspectiveCamera;
        return this.projectionMode;
      }

      const target = (targetVec3 && typeof targetVec3.clone === "function")
        ? targetVec3.clone()
        : new THREE.Vector3(0, 0, 0);
      const persp = this.perspectiveCamera;
      const ortho = this.orthoCamera;
      const tanHalfFov = Math.tan(((persp.fov || 45) * Math.PI) / 360);
      const sceneRadius = this._getSceneRadius();

      if (nextMode === "orthographic") {
        persp.updateMatrixWorld();
        const dist = Math.max(0.15, persp.position.distanceTo(target));
        const halfH = Math.max(0.05, dist * tanHalfFov);

        ortho.position.copy(persp.position);
        ortho.up.copy(persp.up);
        ortho.quaternion.copy(persp.quaternion);
        ortho.near = -Math.max(2000, sceneRadius * 4, dist * 1.5);
        ortho.far = Math.max(5000, sceneRadius * 12, dist * 3);
        ortho.zoom = 1;
        this.updateOrthoFrustum(halfH);
        ortho.updateMatrixWorld(true);
        ortho.matrixWorldInverse.copy(ortho.matrixWorld).invert();

        this.projectionMode = "orthographic";
        this.camera = ortho;
      } else {
        ortho.updateMatrixWorld();
        const dist = Math.max(0.15, this.orthoHalfHeight / Math.max(1e-6, tanHalfFov));
        const forward = new THREE.Vector3();
        ortho.getWorldDirection(forward);
        let backDir = forward.lengthSq() > 1e-8
          ? forward.negate().normalize()
          : new THREE.Vector3().subVectors(ortho.position, target).normalize();
        if (backDir.lengthSq() < 1e-8) backDir.set(0, 0, 1);

        persp.position.copy(target).addScaledVector(backDir, dist);
        persp.up.copy(ortho.up);
        if (persp.up.lengthSq() < 1e-8) persp.up.set(0, 1, 0);
        if (Math.abs(backDir.dot(persp.up)) >= 0.9999) {
          persp.quaternion.copy(ortho.quaternion);
        } else {
          persp.lookAt(target);
        }
        persp.near = Math.max(0.02, Math.min(persp.near || 0.05, dist * 0.002));
        persp.far = Math.max(persp.far || 10000, sceneRadius * 24, dist * 10);
        persp.updateProjectionMatrix();
        persp.updateMatrixWorld(true);
        persp.matrixWorldInverse.copy(persp.matrixWorld).invert();

        this.projectionMode = "perspective";
        this.camera = persp;
      }

      this.requestRender();
      return this.projectionMode;
    }

    resize() {
      const parent = this.canvas.parentElement;
      if (!parent) return;
      const rect = parent.getBoundingClientRect();
      const w = Math.max(1, Math.round(rect.width));
      const h = Math.max(1, Math.round(rect.height));
      this.renderer.setSize(w, h, false);
      this.perspectiveCamera.aspect = w / h;
      this.perspectiveCamera.updateProjectionMatrix();
      this.updateOrthoFrustum(this.orthoHalfHeight);
      if (this.onResize) this.onResize(w, h);
      this.requestRender();
    }

    /**
     * Incrementally integrates newly decoded chunk data into the 3D scene.
     */
    appendChunkDelta(delta, isFinalChunk) {
      this._ensureStateTextureCapacity(this.store.components.length + 16);

      // 1. Register new prototypes
      for (const proto of delta.newPrototypes) {
        const geo = new THREE.BufferGeometry();
        geo.setAttribute("position", new THREE.BufferAttribute(proto.positions, 3));
        geo.setAttribute("normal", new THREE.BufferAttribute(proto.normals, 3));
        geo.setIndex(new THREE.BufferAttribute(proto.indices, 1));
        geo.computeBoundingSphere();
        proto.normals = null; // Release duplicate CPU normal buffer after BufferAttribute creation
        this._protoGeometries.set(proto.protoId, geo);
      }

      // 2. Build InstancedMesh for new straight pipes & insulation
      if (delta.newPipes.length > 0) {
        this._addPipeInstances(delta.newPipes);
      }

      // 3. Buffer new instances by protoId and flush when final chunk arrives (or per chunk)
      for (const inst of delta.newInstances) {
        let list = this._pendingProtoInstances.get(inst.protoId);
        if (!list) {
          list = [];
          this._pendingProtoInstances.set(inst.protoId, list);
        }
        list.push(inst);
      }

      if (isFinalChunk && this._pendingProtoInstances.size > 0) {
        this._flushPendingInstances();
      }

      // 4. Build Batched Meshes
      for (const batch of delta.newBatches) {
        this._addBatchMesh(batch);
      }

      // 5. Register curved fitting / bend insulation prototypes, instances, and batches
      if (delta.newInsulPrototypes && delta.newInsulPrototypes.length > 0) {
        for (const proto of delta.newInsulPrototypes) {
          const geo = new THREE.BufferGeometry();
          geo.setAttribute("position", new THREE.BufferAttribute(proto.positions, 3));
          geo.setAttribute("normal", new THREE.BufferAttribute(proto.normals, 3));
          geo.setIndex(new THREE.BufferAttribute(proto.indices, 1));
          geo.computeBoundingSphere();
          proto.normals = null;
          this._insulProtoGeometries.set(proto.protoId, geo);
        }
      }

      if (delta.newInsulInstances && delta.newInsulInstances.length > 0) {
        for (const inst of delta.newInsulInstances) {
          let list = this._pendingInsulProtoInstances.get(inst.protoId);
          if (!list) {
            list = [];
            this._pendingInsulProtoInstances.set(inst.protoId, list);
          }
          list.push(inst);
        }
      }

      if (isFinalChunk && this._pendingInsulProtoInstances.size > 0) {
        this._flushPendingInsulInstances();
      }

      if (delta.newInsulBatches && delta.newInsulBatches.length > 0) {
        for (const batch of delta.newInsulBatches) {
          this._addInsulBatchMesh(batch);
        }
      }

      if (isFinalChunk) {
        this._recomputeSceneBounds();
        this.applyColorMode(this.colorMode);
      }
      this.requestRender();
    }

    _ensureStateTextureCapacity(minComponents) {
      const neededRows = Math.max(1, Math.ceil((minComponents + 1) / 1024));
      if (this.stateTexture && neededRows <= this.texHeight) {
        if (this.compStates.length < minComponents + 1) {
          const nextStates = new Uint8Array(neededRows * 1024);
          nextStates.fill(STATE_NORMAL);
          nextStates.set(this.compStates);
          this.compStates = nextStates;
        }
        return;
      }

      this.texHeight = neededRows;
      const totalTexels = 1024 * this.texHeight;
      const nextTexData = new Uint8Array(totalTexels * 4);
      const nextStates = new Uint8Array(totalTexels);
      nextStates.fill(STATE_NORMAL);

      if (this.stateTexData) {
        nextTexData.set(this.stateTexData);
        nextStates.set(this.compStates);
        this.stateTexture.dispose();
      }

      this.stateTexData = nextTexData;
      this.compStates = nextStates;
      this.stateTexture = new THREE.DataTexture(
        this.stateTexData,
        1024,
        this.texHeight,
        THREE.RGBAFormat,
        THREE.UnsignedByteType
      );
      this.stateTexture.magFilter = THREE.NearestFilter;
      this.stateTexture.minFilter = THREE.NearestFilter;
      this.stateTexture.generateMipmaps = false;
      this.stateTexture.needsUpdate = true;

      this.sharedUniforms.uStateTex.value = this.stateTexture;
      this.sharedUniforms.uTexHeight.value = this.texHeight;
    }

    _addPipeInstances(pipes) {
      const segs = this.store.cylinderSegments || 16;
      const unitCyl = new THREE.CylinderGeometry(1, 1, 1, segs, 1, false);
      const mesh = new THREE.InstancedMesh(unitCyl, this.opaqueMaterial, pipes.length);

      const compIds = new Float32Array(pipes.length);
      const up = new THREE.Vector3(0, 1, 0);
      const p0 = new THREE.Vector3();
      const p1 = new THREE.Vector3();
      const dir = new THREE.Vector3();
      const mid = new THREE.Vector3();
      const quat = new THREE.Quaternion();
      const scale = new THREE.Vector3();
      const mat4 = new THREE.Matrix4();

      const insulatedPipes = [];
      let minX = Infinity, minY = Infinity, minZ = Infinity;
      let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;

      for (let i = 0; i < pipes.length; i++) {
        const p = pipes[i];
        compIds[i] = p.compId;
        p0.set(p.start[0], p.start[1], p.start[2]);
        p1.set(p.end[0], p.end[1], p.end[2]);
        dir.subVectors(p1, p0);
        const len = Math.max(1e-5, dir.length());
        dir.divideScalar(len);
        mid.addVectors(p0, p1).multiplyScalar(0.5);
        quat.setFromUnitVectors(up, dir);
        scale.set(p.outerR, len, p.outerR);
        mat4.compose(mid, quat, scale);
        mesh.setMatrixAt(i, mat4);

        const r = Math.max(p.outerR, p.insulR || 0);
        const x0 = Math.min(p0.x, p1.x) - r, x1 = Math.max(p0.x, p1.x) + r;
        const y0 = Math.min(p0.y, p1.y) - r, y1 = Math.max(p0.y, p1.y) + r;
        const z0 = Math.min(p0.z, p1.z) - r, z1 = Math.max(p0.z, p1.z) + r;
        if (x0 < minX) minX = x0;
        if (y0 < minY) minY = y0;
        if (z0 < minZ) minZ = z0;
        if (x1 > maxX) maxX = x1;
        if (y1 > maxY) maxY = y1;
        if (z1 > maxZ) maxZ = z1;

        if (p.insulR > p.outerR + 1e-4) {
          insulatedPipes.push({ compId: p.compId, mid: mid.clone(), quat: quat.clone(), len, insulR: p.insulR });
        }
      }

      const pipeSphere = this._createWorldSphereFromBounds(minX, minY, minZ, maxX, maxY, maxZ);
      mesh.boundingSphere = pipeSphere;
      unitCyl.boundingSphere = pipeSphere.clone();
      mesh.frustumCulled = true;

      mesh.instanceMatrix.needsUpdate = true;
      unitCyl.setAttribute("aCompId", new THREE.InstancedBufferAttribute(compIds, 1));
      this.sceneOpaque.add(mesh);
      this.drawCallCount++;

      if (insulatedPipes.length > 0) {
        // Capped ends (openEnded = false) with matching radial smoothness; overlapping caps are cleanly hidden by 2-pass depth pre-pass
        const insCyl = new THREE.CylinderGeometry(1, 1, 1, segs, 1, false);
        const insMesh = new THREE.InstancedMesh(insCyl, this.insulationMaterial, insulatedPipes.length);
        const insCompIds = new Float32Array(insulatedPipes.length);

        for (let i = 0; i < insulatedPipes.length; i++) {
          const ip = insulatedPipes[i];
          insCompIds[i] = ip.compId;
          scale.set(ip.insulR, ip.len, ip.insulR);
          mat4.compose(ip.mid, ip.quat, scale);
          insMesh.setMatrixAt(i, mat4);
        }
        insMesh.boundingSphere = pipeSphere.clone();
        insCyl.boundingSphere = pipeSphere.clone();
        insMesh.frustumCulled = true;
        insMesh.instanceMatrix.needsUpdate = true;
        insCyl.setAttribute("aCompId", new THREE.InstancedBufferAttribute(insCompIds, 1));
        this.sceneInsulation.add(insMesh);
      }
    }

    _flushPendingInstances() {
      const mat4 = new THREE.Matrix4();
      for (const [protoId, list] of this._pendingProtoInstances.entries()) {
        const baseGeo = this._protoGeometries.get(protoId);
        if (!baseGeo || list.length === 0) continue;

        if (!baseGeo.boundingSphere) baseGeo.computeBoundingSphere();
        const localSphere = baseGeo.boundingSphere;
        const localCx = localSphere ? localSphere.center.x : 0;
        const localCy = localSphere ? localSphere.center.y : 0;
        const localCz = localSphere ? localSphere.center.z : 0;
        const localR = localSphere ? Math.max(0.05, localSphere.radius) : 1.0;

        const instGeo = baseGeo.clone();
        const mesh = new THREE.InstancedMesh(instGeo, this.opaqueMaterial, list.length);
        const compIds = new Float32Array(list.length);

        let minX = Infinity, minY = Infinity, minZ = Infinity;
        let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
        let maxInstanceRadius = localR;

        for (let i = 0; i < list.length; i++) {
          const item = list[i];
          compIds[i] = item.compId;
          const m = item.mat12;
          mat4.set(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            0, 0, 0, 1
          );
          mesh.setMatrixAt(i, mat4);

          const wx = m[0] * localCx + m[1] * localCy + m[2] * localCz + m[3];
          const wy = m[4] * localCx + m[5] * localCy + m[6] * localCz + m[7];
          const wz = m[8] * localCx + m[9] * localCy + m[10] * localCz + m[11];
          const sxSq = m[0] * m[0] + m[4] * m[4] + m[8] * m[8];
          const sySq = m[1] * m[1] + m[5] * m[5] + m[9] * m[9];
          const szSq = m[2] * m[2] + m[6] * m[6] + m[10] * m[10];
          const maxScale = Math.sqrt(Math.max(1.0, sxSq, sySq, szSq));
          const r = localR * maxScale;
          if (r > maxInstanceRadius) maxInstanceRadius = r;

          if (wx - r < minX) minX = wx - r;
          if (wy - r < minY) minY = wy - r;
          if (wz - r < minZ) minZ = wz - r;
          if (wx + r > maxX) maxX = wx + r;
          if (wy + r > maxY) maxY = wy + r;
          if (wz + r > maxZ) maxZ = wz + r;
        }

        const worldSphere = this._createWorldSphereFromBounds(minX, minY, minZ, maxX, maxY, maxZ);
        mesh.boundingSphere = worldSphere;
        instGeo.boundingSphere = worldSphere.clone();
        mesh.frustumCulled = true;
        mesh.userData = {
          instanceRadius: maxInstanceRadius,
          worldCenter: worldSphere.center,
          worldRadius: worldSphere.radius
        };
        this._protoInstancedMeshes.push(mesh);

        mesh.instanceMatrix.needsUpdate = true;
        instGeo.setAttribute("aCompId", new THREE.InstancedBufferAttribute(compIds, 1));
        this.sceneOpaque.add(mesh);
        this.drawCallCount++;
      }
      this._pendingProtoInstances.clear();
    }

    _flushPendingInsulInstances() {
      const mat4 = new THREE.Matrix4();
      for (const [protoId, list] of this._pendingInsulProtoInstances.entries()) {
        const baseGeo = this._insulProtoGeometries.get(protoId);
        if (!baseGeo || list.length === 0) continue;

        if (!baseGeo.boundingSphere) baseGeo.computeBoundingSphere();
        const localSphere = baseGeo.boundingSphere;
        const localCx = localSphere ? localSphere.center.x : 0;
        const localCy = localSphere ? localSphere.center.y : 0;
        const localCz = localSphere ? localSphere.center.z : 0;
        const localR = localSphere ? Math.max(0.05, localSphere.radius) : 1.0;

        const instGeo = baseGeo.clone();
        const mesh = new THREE.InstancedMesh(instGeo, this.insulationMaterial, list.length);
        const compIds = new Float32Array(list.length);

        let minX = Infinity, minY = Infinity, minZ = Infinity;
        let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
        let maxInstanceRadius = localR;

        for (let i = 0; i < list.length; i++) {
          const item = list[i];
          compIds[i] = item.compId;
          const m = item.mat12;
          mat4.set(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            0, 0, 0, 1
          );
          mesh.setMatrixAt(i, mat4);

          const wx = m[0] * localCx + m[1] * localCy + m[2] * localCz + m[3];
          const wy = m[4] * localCx + m[5] * localCy + m[6] * localCz + m[7];
          const wz = m[8] * localCx + m[9] * localCy + m[10] * localCz + m[11];
          const sxSq = m[0] * m[0] + m[4] * m[4] + m[8] * m[8];
          const sySq = m[1] * m[1] + m[5] * m[5] + m[9] * m[9];
          const szSq = m[2] * m[2] + m[6] * m[6] + m[10] * m[10];
          const maxScale = Math.sqrt(Math.max(1.0, sxSq, sySq, szSq));
          const r = localR * maxScale;
          if (r > maxInstanceRadius) maxInstanceRadius = r;

          if (wx - r < minX) minX = wx - r;
          if (wy - r < minY) minY = wy - r;
          if (wz - r < minZ) minZ = wz - r;
          if (wx + r > maxX) maxX = wx + r;
          if (wy + r > maxY) maxY = wy + r;
          if (wz + r > maxZ) maxZ = wz + r;
        }

        const worldSphere = this._createWorldSphereFromBounds(minX, minY, minZ, maxX, maxY, maxZ);
        mesh.boundingSphere = worldSphere;
        instGeo.boundingSphere = worldSphere.clone();
        mesh.frustumCulled = true;
        mesh.userData = {
          instanceRadius: maxInstanceRadius,
          worldCenter: worldSphere.center,
          worldRadius: worldSphere.radius
        };
        this._insulInstancedMeshes.push(mesh);

        mesh.instanceMatrix.needsUpdate = true;
        instGeo.setAttribute("aCompId", new THREE.InstancedBufferAttribute(compIds, 1));
        this.sceneInsulation.add(mesh);
      }
      this._pendingInsulProtoInstances.clear();
    }

    _addInsulBatchMesh(batch) {
      const geo = new THREE.BufferGeometry();
      geo.setAttribute("position", new THREE.BufferAttribute(batch.positions, 3));
      geo.setAttribute("normal", new THREE.BufferAttribute(batch.normals, 3));
      batch.normals = null;
      const f32CompIds = new Float32Array(batch.vertexCompIds.length);
      for (let i = 0; i < batch.vertexCompIds.length; i++) {
        f32CompIds[i] = batch.vertexCompIds[i];
      }
      geo.setAttribute("aCompId", new THREE.BufferAttribute(f32CompIds, 1));
      geo.setIndex(new THREE.BufferAttribute(batch.indices, 1));
      geo.computeBoundingSphere();

      const mesh = new THREE.Mesh(geo, this.insulationMaterial);
      mesh.frustumCulled = true;
      this.sceneInsulation.add(mesh);
    }

    _createWorldSphereFromBounds(minX, minY, minZ, maxX, maxY, maxZ) {
      if (!Number.isFinite(minX)) {
        return new THREE.Sphere(new THREE.Vector3(0, 0, 0), 1000);
      }
      const cx = 0.5 * (minX + maxX);
      const cy = 0.5 * (minY + maxY);
      const cz = 0.5 * (minZ + maxZ);
      const dx = maxX - cx;
      const dy = maxY - cy;
      const dz = maxZ - cz;
      const radius = Math.max(0.1, Math.sqrt(dx * dx + dy * dy + dz * dz));
      return new THREE.Sphere(new THREE.Vector3(cx, cy, cz), radius);
    }

    _addBatchMesh(batch) {
      const geo = new THREE.BufferGeometry();
      geo.setAttribute("position", new THREE.BufferAttribute(batch.positions, 3));
      geo.setAttribute("normal", new THREE.BufferAttribute(batch.normals, 3));
      batch.normals = null; // Free duplicate CPU normal array after BufferAttribute creation
      const f32CompIds = new Float32Array(batch.vertexCompIds.length);
      for (let i = 0; i < batch.vertexCompIds.length; i++) {
        f32CompIds[i] = batch.vertexCompIds[i];
      }
      geo.setAttribute("aCompId", new THREE.BufferAttribute(f32CompIds, 1));
      geo.setIndex(new THREE.BufferAttribute(batch.indices, 1));
      geo.computeBoundingSphere();

      const mesh = new THREE.Mesh(geo, this.opaqueMaterial);
      mesh.frustumCulled = true;
      this.sceneOpaque.add(mesh);
      this.drawCallCount++;
    }

    _createDefaultSectionPlanes(centerVec) {
      const c = centerVec || new THREE.Vector3(0, 0, 0);
      const presets = [
        { alignment: "Top",    normal: [0, -1, 0], enabled: true },
        { alignment: "Front",  normal: [0, 0, -1], enabled: false },
        { alignment: "Right",  normal: [-1, 0, 0], enabled: false },
        { alignment: "Bottom", normal: [0, 1, 0],  enabled: false },
        { alignment: "Back",   normal: [0, 0, 1],  enabled: false },
        { alignment: "Left",   normal: [1, 0, 0],  enabled: false }
      ];
      return presets.map((p, idx) => ({
        id: idx + 1,
        enabled: p.enabled,
        origin: c.clone(),
        normal: new THREE.Vector3(p.normal[0], p.normal[1], p.normal[2]),
        alignment: p.alignment
      }));
    }

    get sectionBoxEnabled() {
      return this.sectionEnabled && this.sectionMode === "box";
    }

    set sectionBoxEnabled(val) {
      if (val) {
        this.sectionEnabled = true;
        this.sectionMode = "box";
      } else if (this.sectionMode === "box") {
        this.sectionEnabled = false;
      }
    }

    setSelectionColor(hexColor) {
      if (typeof hexColor !== "string") return;
      let raw = hexColor.trim().toLowerCase();
      if (/^#[0-9a-f]{3}$/.test(raw)) {
        raw = "#" + raw[1] + raw[1] + raw[2] + raw[2] + raw[3] + raw[3];
      }
      if (!/^#[0-9a-f]{6}$/.test(raw)) return;
      // Store raw sRGB [0..1] to match stateTexture bytes in our un-tonemapped custom ShaderMaterial
      const r = parseInt(raw.slice(1, 3), 16) / 255.0;
      const g = parseInt(raw.slice(3, 5), 16) / 255.0;
      const b = parseInt(raw.slice(5, 7), 16) / 255.0;
      this.selectionColorHex = raw;
      this.sharedUniforms.uSelectionColor.value.setRGB(r, g, b);
      this.requestRender();
    }

    _recomputeSceneBounds() {
      let minX = Infinity, minY = Infinity, minZ = Infinity;
      let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;

      const comps = this.store.components;
      for (let i = 1; i < comps.length; i++) {
        const b = comps[i].bboxGl;
        if (!b) continue;
        if (b[0] < minX) minX = b[0];
        if (b[1] < minY) minY = b[1];
        if (b[2] < minZ) minZ = b[2];
        if (b[3] > maxX) maxX = b[3];
        if (b[4] > maxY) maxY = b[4];
        if (b[5] > maxZ) maxZ = b[5];
      }

      if (!Number.isFinite(minX)) {
        minX = -10; minY = -5; minZ = -10;
        maxX = 10; maxY = 10; maxZ = 10;
      }

      // Add small 2% padding for section box limits
      const padX = Math.max(0.5, (maxX - minX) * 0.02);
      const padY = Math.max(0.5, (maxY - minY) * 0.02);
      const padZ = Math.max(0.5, (maxZ - minZ) * 0.02);

      this.sceneBoundsGl.min.set(minX - padX, minY - padY, minZ - padZ);
      this.sceneBoundsGl.max.set(maxX + padX, maxY + padY, maxZ + padZ);

      const sceneRadius = this._getSceneRadius();
      this.orthoCamera.near = -Math.max(2000, sceneRadius * 4);
      this.orthoCamera.far = Math.max(5000, sceneRadius * 12);
      this.orthoCamera.updateProjectionMatrix();

      if (!this._sectionInitializedFromBounds || !this.sectionEnabled) {
        this.resetSectionBox(false);
        const center = new THREE.Vector3()
          .addVectors(this.sceneBoundsGl.min, this.sceneBoundsGl.max)
          .multiplyScalar(0.5);
        for (const pl of this.sectionPlanes) {
          pl.origin.copy(center);
        }
        this._sectionInitializedFromBounds = true;
      }
    }

    syncSectionBoxMinMaxFromTransform() {
      this.sectionBoxMin.set(
        this.sectionBoxCenter.x - this.sectionBoxHalfSize.x,
        this.sectionBoxCenter.y - this.sectionBoxHalfSize.y,
        this.sectionBoxCenter.z - this.sectionBoxHalfSize.z
      );
      this.sectionBoxMax.set(
        this.sectionBoxCenter.x + this.sectionBoxHalfSize.x,
        this.sectionBoxCenter.y + this.sectionBoxHalfSize.y,
        this.sectionBoxCenter.z + this.sectionBoxHalfSize.z
      );
    }

    setSectionBoxFromMinMax(minVec, maxVec, resetRotation) {
      const x0 = Math.min(minVec.x, maxVec.x);
      const x1 = Math.max(minVec.x, maxVec.x);
      const y0 = Math.min(minVec.y, maxVec.y);
      const y1 = Math.max(minVec.y, maxVec.y);
      const z0 = Math.min(minVec.z, maxVec.z);
      const z1 = Math.max(minVec.z, maxVec.z);

      this.sectionBoxCenter.set(0.5 * (x0 + x1), 0.5 * (y0 + y1), 0.5 * (z0 + z1));
      this.sectionBoxHalfSize.set(
        Math.max(0.05, 0.5 * (x1 - x0)),
        Math.max(0.05, 0.5 * (y1 - y0)),
        Math.max(0.05, 0.5 * (z1 - z0))
      );
      if (resetRotation) {
        this.sectionBoxQuaternion.identity();
      }
      this.syncSectionBoxMinMaxFromTransform();
    }

    resetSectionBox(updateClips = true) {
      this.setSectionBoxFromMinMax(this.sceneBoundsGl.min, this.sceneBoundsGl.max, true);
      if (updateClips) this.updateClippingPlanes();
    }

    resetSectionPlanes(updateClips = true) {
      const center = new THREE.Vector3()
        .addVectors(this.sceneBoundsGl.min, this.sceneBoundsGl.max)
        .multiplyScalar(0.5);
      this.sectionPlanes = this._createDefaultSectionPlanes(center);
      this.activeSectionPlaneIndex = 0;
      if (updateClips) this.updateClippingPlanes();
    }

    fitSectionToComponents(compIdSet) {
      const box = (compIdSet && compIdSet.size > 0)
        ? this.getBoundingBoxForComponents(compIdSet)
        : { min: this.sceneBoundsGl.min.clone(), max: this.sceneBoundsGl.max.clone() };

      const size = new THREE.Vector3().subVectors(box.max, box.min);
      const pad = Math.max(0.25, size.length() * 0.05);

      if (this.sectionMode === "planes") {
        const center = new THREE.Vector3().addVectors(box.min, box.max).multiplyScalar(0.5);
        const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
        if (pl) {
          pl.origin.copy(center);
          pl.enabled = true;
        }
      } else {
        const minP = new THREE.Vector3(box.min.x - pad, box.min.y - pad, box.min.z - pad);
        const maxP = new THREE.Vector3(box.max.x + pad, box.max.y + pad, box.max.z + pad);
        this.setSectionBoxFromMinMax(minP, maxP, true);
      }

      this.sectionEnabled = true;
      this.updateClippingPlanes();
    }

    fitSectionToView(focusPointGl, viewRadiusMeters) {
      const focus = Array.isArray(focusPointGl)
        ? new THREE.Vector3(focusPointGl[0], focusPointGl[1], focusPointGl[2])
        : (focusPointGl && typeof focusPointGl.clone === "function"
          ? focusPointGl.clone()
          : new THREE.Vector3().addVectors(this.sceneBoundsGl.min, this.sceneBoundsGl.max).multiplyScalar(0.5));

      if (!Number.isFinite(focus.x) || !Number.isFinite(focus.y) || !Number.isFinite(focus.z)) return;

      if (this.sectionMode === "planes") {
        const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
        if (pl) {
          pl.origin.copy(focus);
          pl.enabled = true;
        }
      } else {
        const modelDiag = Math.max(
          2.0,
          new THREE.Vector3().subVectors(this.sceneBoundsGl.max, this.sceneBoundsGl.min).length()
        );
        const radius = Number.isFinite(viewRadiusMeters) && viewRadiusMeters > 0 ? viewRadiusMeters : 5.0;
        const maxHalf = Math.max(1.5, modelDiag * 0.45);
        const half = Math.max(1.5, Math.min(maxHalf, radius * 0.65));

        this.sectionBoxCenter.copy(focus);
        this.sectionBoxHalfSize.set(half, half, half);
        this.sectionBoxQuaternion.identity();
        this.syncSectionBoxMinMaxFromTransform();
      }

      this.sectionEnabled = true;
      this.updateClippingPlanes();
    }

    setSectionPlaneAlignment(planeIdx, preset, cameraForwardGl) {
      const pl = this.sectionPlanes[planeIdx];
      if (!pl) return;
      if (preset === "Top")         pl.normal.set(0, -1, 0);
      else if (preset === "Bottom") pl.normal.set(0, 1, 0);
      else if (preset === "Front")  pl.normal.set(0, 0, -1);
      else if (preset === "Back")   pl.normal.set(0, 0, 1);
      else if (preset === "Left")   pl.normal.set(1, 0, 0);
      else if (preset === "Right")  pl.normal.set(-1, 0, 0);
      else if (preset === "View" && cameraForwardGl) {
        pl.normal.copy(cameraForwardGl).normalize();
      }
      pl.alignment = preset;
      pl.enabled = true;
      this.sectionEnabled = true;
      this.updateClippingPlanes();
    }

    flipSectionPlane(planeIdx) {
      const pl = this.sectionPlanes[planeIdx];
      if (!pl) return;
      pl.normal.negate().normalize();
      const flipMap = {
        Top: "Bottom", Bottom: "Top",
        Front: "Back", Back: "Front",
        Left: "Right", Right: "Left"
      };
      pl.alignment = flipMap[pl.alignment] || pl.alignment;
      this.updateClippingPlanes();
    }

    setSectionCutTint(enabled) {
      this.sectionCutTint = !!enabled;
      this.sharedUniforms.uSectionCutTint.value = this.sectionCutTint ? 1.0 : 0.0;
      this.requestRender();
    }

    translateSectionPlanes(deltaGl, linked) {
      const dx = Array.isArray(deltaGl) ? Number(deltaGl[0]) : Number(deltaGl?.x);
      const dy = Array.isArray(deltaGl) ? Number(deltaGl[1]) : Number(deltaGl?.y);
      const dz = Array.isArray(deltaGl) ? Number(deltaGl[2]) : Number(deltaGl?.z);
      if (!Number.isFinite(dx) || !Number.isFinite(dy) || !Number.isFinite(dz)) return;
      const useLinked = (linked !== undefined) ? !!linked : !!this.sectionPlanesLinked;

      if (useLinked) {
        let movedAny = false;
        for (let i = 0; i < this.sectionPlanes.length; i++) {
          const pl = this.sectionPlanes[i];
          if (!pl || !pl.enabled) continue;
          pl.origin.x += dx;
          pl.origin.y += dy;
          pl.origin.z += dz;
          movedAny = true;
        }
        if (!movedAny) {
          const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
          if (pl) {
            pl.origin.x += dx;
            pl.origin.y += dy;
            pl.origin.z += dz;
          }
        }
      } else {
        const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
        if (pl) {
          pl.origin.x += dx;
          pl.origin.y += dy;
          pl.origin.z += dz;
        }
      }
      this.updateClippingPlanes();
    }

    rotateSectionPlanes(qDelta, pivotGl, linked) {
      if (!qDelta) return;
      const q = Array.isArray(qDelta)
        ? new THREE.Quaternion(qDelta[0], qDelta[1], qDelta[2], qDelta[3]).normalize()
        : qDelta.clone().normalize();
      const activePl = this.sectionPlanes[this.activeSectionPlaneIndex];
      const pivot = pivotGl
        ? (Array.isArray(pivotGl) ? new THREE.Vector3(pivotGl[0], pivotGl[1], pivotGl[2]) : pivotGl.clone())
        : (activePl ? activePl.origin.clone() : new THREE.Vector3());
      const useLinked = (linked !== undefined) ? !!linked : !!this.sectionPlanesLinked;

      if (useLinked) {
        let rotatedAny = false;
        for (let i = 0; i < this.sectionPlanes.length; i++) {
          const pl = this.sectionPlanes[i];
          if (!pl || !pl.enabled) continue;
          pl.normal.applyQuaternion(q).normalize();
          pl.origin.sub(pivot).applyQuaternion(q).add(pivot);
          pl.alignment = "Custom";
          rotatedAny = true;
        }
        if (!rotatedAny && activePl) {
          activePl.normal.applyQuaternion(q).normalize();
          activePl.origin.sub(pivot).applyQuaternion(q).add(pivot);
          activePl.alignment = "Custom";
        }
      } else if (activePl) {
        activePl.normal.applyQuaternion(q).normalize();
        activePl.origin.sub(pivot).applyQuaternion(q).add(pivot);
        activePl.alignment = "Custom";
      }
      this.updateClippingPlanes();
    }

    alignActivePlaneToLine(p1Gl, p2Gl) {
      if (!p1Gl || !p2Gl) return false;
      const v1 = Array.isArray(p1Gl) ? new THREE.Vector3(p1Gl[0], p1Gl[1], p1Gl[2]) : p1Gl.clone();
      const v2 = Array.isArray(p2Gl) ? new THREE.Vector3(p2Gl[0], p2Gl[1], p2Gl[2]) : p2Gl.clone();
      const dir = new THREE.Vector3().subVectors(v2, v1);
      if (dir.lengthSq() < 1e-10) return false;
      dir.normalize();

      const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
      if (!pl) return false;
      this.sectionMode = "planes";
      this.sectionEnabled = true;
      pl.enabled = true;
      pl.origin.copy(v1);
      pl.normal.copy(dir);
      pl.alignment = "Line";
      this.updateClippingPlanes();
      return true;
    }

    getActivePlaneOffsetRange() {
      const center = new THREE.Vector3()
        .addVectors(this.sceneBoundsGl.min, this.sceneBoundsGl.max)
        .multiplyScalar(0.5);
      const half = new THREE.Vector3()
        .subVectors(this.sceneBoundsGl.max, this.sceneBoundsGl.min)
        .multiplyScalar(0.5);
      const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
      const normal = (pl && pl.normal.lengthSq() > 1e-10)
        ? pl.normal.clone().normalize()
        : new THREE.Vector3(0, -1, 0);
      const halfProj = Math.abs(normal.x) * half.x + Math.abs(normal.y) * half.y + Math.abs(normal.z) * half.z;
      const span = Math.max(0.5, halfProj * 1.15);
      const current = pl ? new THREE.Vector3().subVectors(pl.origin, center).dot(normal) : 0;
      const min = Math.min(-span, current);
      const max = Math.max(span, current);
      return { min, max, current, center, normal };
    }

    setActivePlaneOffset(offsetMeters) {
      if (!Number.isFinite(offsetMeters)) return;
      const pl = this.sectionPlanes[this.activeSectionPlaneIndex];
      if (!pl) return;
      pl.enabled = true;
      this.sectionEnabled = true;
      const range = this.getActivePlaneOffsetRange();
      const deltaDist = offsetMeters - range.current;
      const deltaVec = range.normal.clone().multiplyScalar(deltaDist);
      this.translateSectionPlanes(deltaVec, this.sectionPlanesLinked);
    }

    getSectionStateSnapshot() {
      return {
        enabled: this.sectionEnabled,
        mode: this.sectionMode,
        followView: this.sectionGizmo ? !!this.sectionGizmo.followView : !!this.sectionFollowView,
        planesLinked: !!this.sectionPlanesLinked,
        cutTint: !!this.sectionCutTint,
        boxCenter: [this.sectionBoxCenter.x, this.sectionBoxCenter.y, this.sectionBoxCenter.z],
        boxHalfSize: [this.sectionBoxHalfSize.x, this.sectionBoxHalfSize.y, this.sectionBoxHalfSize.z],
        boxQuat: [
          this.sectionBoxQuaternion.x,
          this.sectionBoxQuaternion.y,
          this.sectionBoxQuaternion.z,
          this.sectionBoxQuaternion.w
        ],
        activePlaneIndex: this.activeSectionPlaneIndex,
        planes: this.sectionPlanes.map((p) => ({
          id: p.id,
          enabled: p.enabled,
          origin: [p.origin.x, p.origin.y, p.origin.z],
          normal: [p.normal.x, p.normal.y, p.normal.z],
          alignment: p.alignment
        }))
      };
    }

    restoreSectionStateSnapshot(snap) {
      if (!snap) return;
      this.sectionEnabled = !!snap.enabled;
      this.sectionMode = snap.mode === "planes" ? "planes" : "box";
      if (typeof snap.followView === "boolean") {
        this.sectionFollowView = snap.followView;
        if (this.sectionGizmo) this.sectionGizmo.followView = snap.followView;
      }
      if (typeof snap.planesLinked === "boolean") {
        this.sectionPlanesLinked = snap.planesLinked;
      }
      if (typeof snap.cutTint === "boolean") {
        this.sectionCutTint = snap.cutTint;
      }
      this.sharedUniforms.uSectionCutTint.value = this.sectionCutTint ? 1.0 : 0.0;
      if (Array.isArray(snap.boxCenter) && snap.boxCenter.length === 3) {
        this.sectionBoxCenter.set(...snap.boxCenter);
      }
      if (Array.isArray(snap.boxHalfSize) && snap.boxHalfSize.length === 3) {
        this.sectionBoxHalfSize.set(...snap.boxHalfSize);
      }
      if (Array.isArray(snap.boxQuat) && snap.boxQuat.length === 4) {
        this.sectionBoxQuaternion.set(...snap.boxQuat).normalize();
      }
      this.syncSectionBoxMinMaxFromTransform();
      if (Array.isArray(snap.planes)) {
        for (let i = 0; i < Math.min(6, snap.planes.length); i++) {
          const sp = snap.planes[i];
          const dp = this.sectionPlanes[i];
          dp.enabled = !!sp.enabled;
          if (Array.isArray(sp.origin)) dp.origin.set(...sp.origin);
          if (Array.isArray(sp.normal)) dp.normal.set(...sp.normal).normalize();
          dp.alignment = sp.alignment || "Custom";
        }
      }
      if (typeof snap.activePlaneIndex === "number") {
        this.activeSectionPlaneIndex = Math.max(0, Math.min(5, snap.activePlaneIndex));
      }
      this.updateClippingPlanes();
    }

    /**
     * Updates the GPU DataTexture with colors for the active Color-By mode and visibility states.
     * Runs in < 2ms for 100,000 components.
     */
    applyColorMode(mode) {
      if (mode !== undefined && mode !== null) {
        this.colorMode = ALLOWED_COLOR_MODES.has(mode) ? mode : "original";
      }
      this.sharedUniforms.uColorByActive.value = this.colorMode === "original" ? 0.0 : 1.0;
      const comps = this.store.components;
      const legendMap = new Map();

      for (let i = 1; i < comps.length; i++) {
        const c = comps[i];
        let r = 127, g = 168, b = 201;

        if (this.colorMode === "original") {
          r = (c.colorRgb >> 16) & 0xff;
          g = (c.colorRgb >> 8) & 0xff;
          b = c.colorRgb & 0xff;
        } else {
          let key = "";
          if (this.colorMode === "line") key = c.lineNumber || "Unassigned";
          else if (this.colorMode === "service") key = c.service || "Unassigned";
          else if (this.colorMode === "spec") key = c.spec || "Unassigned";
          else if (this.colorMode === "category") key = c.category || "Generic3D";
          else if (this.colorMode === "sourceModel") key = c.sourceModel || "Model";
          else if (this.colorMode === "size") key = c.size || "N/A";

          let rgb = legendMap.get(key);
          if (!rgb) {
            rgb = hashStringColor(key);
            legendMap.set(key, rgb);
          }
          r = rgb[0]; g = rgb[1]; b = rgb[2];
        }

        const off = i * 4;
        this.stateTexData[off] = r;
        this.stateTexData[off + 1] = g;
        this.stateTexData[off + 2] = b;
      }

      this.colorLegend = Array.from(legendMap.entries())
        .slice(0, 60)
        .map(([label, rgb]) => ({ label, rgb }));

      this.syncVisibilityToGpu();
    }

    syncVisibilityToGpu() {
      const comps = this.store.components;
      const modelVis = new Map();
      for (const m of this.store.models) {
        modelVis.set(m.id, m.visible !== false);
      }

      let ghostFound = false;
      for (let i = 1; i < comps.length; i++) {
        const c = comps[i];
        let st = this.compStates[i];
        if (!modelVis.get(c.modelId)) {
          st = STATE_HIDDEN;
        } else if (this.selectedCompIds.has(i) && st !== STATE_HIDDEN) {
          st = STATE_SELECTED;
        } else if (st === STATE_GHOST) {
          ghostFound = true;
        }
        this.stateTexData[i * 4 + 3] = st;
      }

      this.hasGhostItems = ghostFound;
      if (this.stateTexture) {
        this.stateTexture.needsUpdate = true;
      }
      this.requestRender();
    }

    setSelection(compIdArray) {
      this.selectedCompIds.clear();
      if (Array.isArray(compIdArray)) {
        for (const id of compIdArray) {
          if (id > 0 && id < this.store.components.length) {
            this.selectedCompIds.add(id);
          }
        }
      } else if (typeof compIdArray === "number" && compIdArray > 0) {
        this.selectedCompIds.add(compIdArray);
      }
      this.syncVisibilityToGpu();
    }

    isolateComponents(compIdSet, useGhostForRest) {
      const restState = useGhostForRest ? STATE_GHOST : STATE_HIDDEN;
      const comps = this.store.components;
      for (let i = 1; i < comps.length; i++) {
        this.compStates[i] = compIdSet.has(i) ? STATE_NORMAL : restState;
      }
      this.syncVisibilityToGpu();
    }

    hideComponents(compIdSet) {
      for (const id of compIdSet) {
        if (id > 0 && id < this.compStates.length) {
          this.compStates[id] = STATE_HIDDEN;
          this.selectedCompIds.delete(id);
        }
      }
      this.syncVisibilityToGpu();
    }

    showAllComponents() {
      const comps = this.store.components;
      for (let i = 1; i < comps.length; i++) {
        this.compStates[i] = STATE_NORMAL;
      }
      this.syncVisibilityToGpu();
    }

    toggleGhostRestForActiveIsolation() {
      const comps = this.store.components;
      let hasNonNormal = false;
      let currentlyGhosted = false;
      for (let i = 1; i < comps.length; i++) {
        if (this.compStates[i] === STATE_GHOST) {
          hasNonNormal = true;
          currentlyGhosted = true;
          break;
        } else if (this.compStates[i] === STATE_HIDDEN) {
          hasNonNormal = true;
        }
      }
      if (!hasNonNormal) {
        // If nothing is isolated yet and user has a selection, isolate selection with ghost
        if (this.selectedCompIds.size > 0) {
          this.isolateComponents(new Set(this.selectedCompIds), true);
        }
        return;
      }
      const nextState = currentlyGhosted ? STATE_HIDDEN : STATE_GHOST;
      for (let i = 1; i < comps.length; i++) {
        if (this.compStates[i] !== STATE_NORMAL) {
          this.compStates[i] = nextState;
        }
      }
      this.syncVisibilityToGpu();
    }

    updateClippingPlanes() {
      let count = 0;

      if (this.sectionEnabled) {
        if (this.sectionMode === "box") {
          const c = this.sectionBoxCenter;
          const h = this.sectionBoxHalfSize;
          const q = this.sectionBoxQuaternion;

          const axX = new THREE.Vector3(1, 0, 0).applyQuaternion(q).normalize();
          const axY = new THREE.Vector3(0, 1, 0).applyQuaternion(q).normalize();
          const axZ = new THREE.Vector3(0, 0, 1).applyQuaternion(q).normalize();

          const cx = axX.dot(c);
          const cy = axY.dot(c);
          const cz = axZ.dot(c);

          // 6 inward-pointing planes of the oriented section box
          this.clipPlanes[count++].set( axX.x,  axX.y,  axX.z, h.x - cx);
          this.clipPlanes[count++].set(-axX.x, -axX.y, -axX.z, h.x + cx);
          this.clipPlanes[count++].set( axY.x,  axY.y,  axY.z, h.y - cy);
          this.clipPlanes[count++].set(-axY.x, -axY.y, -axY.z, h.y + cy);
          this.clipPlanes[count++].set( axZ.x,  axZ.y,  axZ.z, h.z - cz);
          this.clipPlanes[count++].set(-axZ.x, -axZ.y, -axZ.z, h.z + cz);
          this.syncSectionBoxMinMaxFromTransform();
        } else if (this.sectionMode === "planes") {
          for (let i = 0; i < this.sectionPlanes.length && count < 6; i++) {
            const pl = this.sectionPlanes[i];
            if (!pl || !pl.enabled) continue;
            const n = pl.normal;
            const len = n.length();
            if (len < 1e-6) continue;
            const nx = n.x / len, ny = n.y / len, nz = n.z / len;
            const d = -(nx * pl.origin.x + ny * pl.origin.y + nz * pl.origin.z);
            this.clipPlanes[count++].set(nx, ny, nz, d);
          }
        }
      }

      this.sharedUniforms.uClipCount.value = count;
      this.sharedUniforms.uSectionCutTint.value = this.sectionCutTint ? 1.0 : 0.0;
      const nextSide = count > 0 ? THREE.DoubleSide : THREE.FrontSide;
      const syncedMats = [
        this.opaqueMaterial,
        this.pickingMaterial,
        this.insulationDepthMaterial,
        this.insulationMaterial,
        this.insulationSolidMaterial
      ];
      for (const mat of syncedMats) {
        if (mat && mat.side !== nextSide) {
          mat.side = nextSide;
          mat.needsUpdate = true;
        }
      }

      if (this.sectionGizmo) {
        this._updateSectionBoxWireframe(false);
        this.sectionGizmo.syncFromScene();
      } else {
        this._updateSectionBoxWireframe(this.sectionEnabled && this.sectionMode === "box");
      }
      this.requestRender();
    }

    /**
     * Dynamically scales WebGL pixel ratio and activates small-distant-part culling during camera motion
     * to maintain >= 15 FPS on heavy models or integrated GPUs.
     */
    adjustAdaptiveQuality(avgFrameCostMs, targetIntervalMs, isInteracting) {
      let desiredRatio = this.basePixelRatio;
      if (avgFrameCostMs > targetIntervalMs * 0.85) {
        desiredRatio = Math.max(0.65, this.currentPixelRatio * 0.85);
        if (isInteracting) {
          this.motionCullAngularThreshold = Math.min(
            0.012,
            Math.max(0.0025, this.motionCullAngularThreshold + 0.0025)
          );
        }
      } else if (isInteracting && avgFrameCostMs > targetIntervalMs * 0.55) {
        desiredRatio = Math.max(0.75, Math.min(this.currentPixelRatio, 1.0));
      } else if (!isInteracting && avgFrameCostMs < targetIntervalMs * 0.35) {
        desiredRatio = this.basePixelRatio;
        if (this.motionCullAngularThreshold > 0 && avgFrameCostMs < targetIntervalMs * 0.25) {
          this.motionCullAngularThreshold = Math.max(0, this.motionCullAngularThreshold - 0.002);
        }
      }

      if (!isInteracting) {
        this.restoreMotionCulledParts();
      }

      if (Math.abs(desiredRatio - this.currentPixelRatio) >= 0.1) {
        this.currentPixelRatio = desiredRatio;
        this.renderer.setPixelRatio(this.currentPixelRatio);
        const rect = this.canvas.parentElement.getBoundingClientRect();
        this.renderer.setSize(Math.max(1, rect.width), Math.max(1, rect.height), false);
        this.requestRender();
      }
    }

    updateMotionSmallPartCulling(isInteracting) {
      if (!isInteracting || this.motionCullAngularThreshold <= 0 ||
          (this._protoInstancedMeshes.length === 0 && this._insulInstancedMeshes.length === 0)) {
        this.restoreMotionCulledParts();
        return;
      }

      const camPos = this.camera.position;
      const isOrtho = !!this.camera.isOrthographicCamera;
      const orthoHalfH = Math.max(0.5, this.orthoHalfHeight || 20);
      const thresh = this.motionCullAngularThreshold;
      let anyCulled = false;

      const updateList = (meshList) => {
        for (let i = 0; i < meshList.length; i++) {
          const mesh = meshList[i];
          const ud = mesh.userData;
          if (!ud || !ud.worldCenter) continue;
          let angularSize;
          if (isOrtho) {
            angularSize = ud.instanceRadius / orthoHalfH;
          } else {
            // Use minimum possible distance to the closest instance inside the bounding sphere
            // (prevents nearby parts from popping out when the camera is close to one edge of a wide plant)
            const nearestDist = Math.max(0.5, camPos.distanceTo(ud.worldCenter) - (ud.worldRadius || 0));
            angularSize = ud.instanceRadius / nearestDist;
          }
          const vis = angularSize >= thresh;
          mesh.visible = vis;
          if (!vis) anyCulled = true;
        }
      };

      updateList(this._protoInstancedMeshes);
      updateList(this._insulInstancedMeshes);
      this._hasMotionCulledMeshes = anyCulled;
    }

    restoreMotionCulledParts() {
      if (!this._hasMotionCulledMeshes) return;
      for (let i = 0; i < this._protoInstancedMeshes.length; i++) {
        this._protoInstancedMeshes[i].visible = true;
      }
      for (let i = 0; i < this._insulInstancedMeshes.length; i++) {
        this._insulInstancedMeshes[i].visible = true;
      }
      this._hasMotionCulledMeshes = false;
      this.requestRender();
    }

    _updateSectionBoxWireframe(visible) {
      if (this.sectionBoxHelper) {
        this.overlayScene.remove(this.sectionBoxHelper);
        this.sectionBoxHelper.geometry.dispose();
        this.sectionBoxHelper.material.dispose();
        this.sectionBoxHelper = null;
      }
      if (!visible) return;

      const min = this.sectionBoxMin;
      const max = this.sectionBoxMax;
      const boxGeo = new THREE.BoxGeometry(
        Math.max(0.01, max.x - min.x),
        Math.max(0.01, max.y - min.y),
        Math.max(0.01, max.z - min.z)
      );
      const edges = new THREE.EdgesGeometry(boxGeo);
      boxGeo.dispose();
      const mat = new THREE.LineBasicMaterial({ color: 0x38bdf8, transparent: true, opacity: 0.75 });
      this.sectionBoxHelper = new THREE.LineSegments(edges, mat);
      this.sectionBoxHelper.position.set(
        0.5 * (min.x + max.x),
        0.5 * (min.y + max.y),
        0.5 * (min.z + max.z)
      );
      this.overlayScene.add(this.sectionBoxHelper);
    }

    getBoundingBoxForComponents(compIds) {
      let minX = Infinity, minY = Infinity, minZ = Infinity;
      let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
      const comps = this.store.components;

      for (const id of compIds) {
        const c = comps[id];
        if (!c || !c.bboxGl) continue;
        const b = c.bboxGl;
        if (b[0] < minX) minX = b[0];
        if (b[1] < minY) minY = b[1];
        if (b[2] < minZ) minZ = b[2];
        if (b[3] > maxX) maxX = b[3];
        if (b[4] > maxY) maxY = b[4];
        if (b[5] > maxZ) maxZ = b[5];
      }

      if (!Number.isFinite(minX)) {
        return { min: this.sceneBoundsGl.min.clone(), max: this.sceneBoundsGl.max.clone() };
      }
      return {
        min: new THREE.Vector3(minX, minY, minZ),
        max: new THREE.Vector3(maxX, maxY, maxZ)
      };
    }

    render() {
      this.renderer.clear(true, true, true);

      // Pass 1: Opaque bare components
      this.sharedUniforms.uPassMode.value = 0.0;
      this.sceneOpaque.overrideMaterial = this.opaqueMaterial;
      this.renderer.render(this.sceneOpaque, this.camera);

      // Pass 2: Pipe & Fitting Insulation (Off / Translucent 2-Pass Depth Pre-Pass / Solid Metallic Cladding)
      if (this.insulationMode !== "off" && this.sceneInsulation.children.length > 0) {
        if (this.insulationMode === "solid") {
          this.sharedUniforms.uPassMode.value = 5.0;
          this.sceneInsulation.overrideMaterial = this.insulationSolidMaterial;
          this.renderer.render(this.sceneInsulation, this.camera);
        } else {
          // Pass 2A: Depth pre-pass (writes only nearest outer surface depth -> eliminates overlapping joint seams)
          this.sharedUniforms.uPassMode.value = 4.0;
          this.sceneInsulation.overrideMaterial = this.insulationDepthMaterial;
          this.renderer.render(this.sceneInsulation, this.camera);

          // Pass 2B: Single-blend stencil-guarded translucent pass with Fresnel rim & selection highlight
          this.sharedUniforms.uPassMode.value = 3.0;
          this.sceneInsulation.overrideMaterial = this.insulationMaterial;
          this.renderer.render(this.sceneInsulation, this.camera);
        }
        this.sceneInsulation.overrideMaterial = null;
      }

      // Pass 3: Translucent Ghost / X-Ray components (if any)
      if (this.hasGhostItems) {
        this.sharedUniforms.uPassMode.value = 1.0;
        this.sceneOpaque.overrideMaterial = this.ghostMaterial;
        this.renderer.render(this.sceneOpaque, this.camera);
      }

      this.sceneOpaque.overrideMaterial = null;

      // Pass 4: 3D Overlays (Section wireframe/planes & Measurement lines)
      this.renderer.render(this.overlayScene, this.camera);

      // Pass 5: Always-on-top Interactive 3D Section Gizmo
      if (this.gizmoScene && this.gizmoScene.children.length > 0) {
        this.renderer.clearDepth();
        this.renderer.render(this.gizmoScene, this.camera);
      }
    }
  }

  window.P3D = window.P3D || {};
  window.P3D.SceneManager = SceneManager;
  window.P3D.STATE_HIDDEN = STATE_HIDDEN;
  window.P3D.STATE_GHOST = STATE_GHOST;
  window.P3D.STATE_NORMAL = STATE_NORMAL;
  window.P3D.STATE_SELECTED = STATE_SELECTED;
})();
