(function () {
  "use strict";

  class PickingEngine {
    constructor(sceneMgr, store) {
      this.sceneMgr = sceneMgr;
      this.store = store;

      this.pickTarget = new THREE.WebGLRenderTarget(1, 1, {
        minFilter: THREE.NearestFilter,
        magFilter: THREE.NearestFilter,
        format: THREE.RGBAFormat,
        type: THREE.UnsignedByteType,
        depthBuffer: true
      });
      this.pixelBuffer = new Uint8Array(4);
      this.raycaster = new THREE.Raycaster();

      // Lookup maps built lazily for fast per-component local geometry extraction
      this._pipeByCompId = null;
      this._instByCompId = null;
      this._batchRangesByCompId = null;
      this._insulInstByCompId = null;
      this._insulBatchRangesByCompId = null;

      // Scratch vectors to avoid per-triangle heap allocations during raycasting
      this._v0 = new THREE.Vector3();
      this._v1 = new THREE.Vector3();
      this._v2 = new THREE.Vector3();
      this._hitTmp = new THREE.Vector3();
    }

    invalidateCaches() {
      this._pipeByCompId = null;
      this._instByCompId = null;
      this._batchRangesByCompId = null;
      this._insulInstByCompId = null;
      this._insulBatchRangesByCompId = null;
    }

    _indexBatchRanges(batches) {
      const map = new Map();
      for (const batch of batches) {
        const cids = batch.vertexCompIds;
        const idx = batch.indices;
        let curCid = -1;
        let rangeStart = 0;

        for (let i = 0; i + 2 < idx.length; i += 3) {
          const cid = cids[idx[i]];
          if (cid !== curCid) {
            if (curCid > 0) {
              let list = map.get(curCid);
              if (!list) {
                list = [];
                map.set(curCid, list);
              }
              list.push({ batch, start: rangeStart, end: i });
            }
            curCid = cid;
            rangeStart = i;
          }
        }
        if (curCid > 0 && rangeStart < idx.length) {
          let list = map.get(curCid);
          if (!list) {
            list = [];
            map.set(curCid, list);
          }
          list.push({ batch, start: rangeStart, end: idx.length });
        }
      }
      return map;
    }

    _ensureLookups() {
      if (this._pipeByCompId) return;
      this._pipeByCompId = new Map();
      for (const p of this.store.pipes) {
        this._pipeByCompId.set(p.compId, p);
      }
      this._instByCompId = new Map();
      for (const inst of this.store.instances) {
        this._instByCompId.set(inst.compId, inst);
      }
      this._insulInstByCompId = new Map();
      if (Array.isArray(this.store.insulInstances)) {
        for (const inst of this.store.insulInstances) {
          this._insulInstByCompId.set(inst.compId, inst);
        }
      }

      // Pre-index contiguous triangle index ranges per compId across bare & insulation batches for O(1) lookup
      this._batchRangesByCompId = this._indexBatchRanges(this.store.batches);
      this._insulBatchRangesByCompId = Array.isArray(this.store.insulBatches)
        ? this._indexBatchRanges(this.store.insulBatches)
        : new Map();
    }

    _setRayFromClient(clientX, clientY) {
      const canvas = this.sceneMgr.canvas;
      const rect = canvas.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return null;
      const ndcX = ((clientX - rect.left) / rect.width) * 2 - 1;
      const ndcY = -((clientY - rect.top) / rect.height) * 2 + 1;
      const camera = this.sceneMgr.camera;
      camera.updateMatrixWorld();
      this.raycaster.setFromCamera(new THREE.Vector2(ndcX, ndcY), camera);
      if (camera.isOrthographicCamera && camera.near < 0) {
        this.raycaster.ray.origin.addScaledVector(this.raycaster.ray.direction, camera.near);
      }
      return { ray: this.raycaster.ray, rect, camera };
    }

    /**
     * Renders a 1x1 pixel offscreen pass to read the 24-bit Component ID under (clientX, clientY) in < 1ms.
     */
    pickComponentIdAt(clientX, clientY) {
      this.sceneMgr.restoreMotionCulledParts();
      const canvas = this.sceneMgr.canvas;
      const rect = canvas.getBoundingClientRect();
      const x = clientX - rect.left;
      const y = clientY - rect.top;
      if (!Number.isFinite(x) || !Number.isFinite(y) || x < 0 || y < 0 || x >= rect.width || y >= rect.height) return 0;

      const renderer = this.sceneMgr.renderer;
      const camera = this.sceneMgr.camera;
      const dpr = renderer.getPixelRatio();

      const fullW = Math.max(1, Math.floor(rect.width * dpr));
      const fullH = Math.max(1, Math.floor(rect.height * dpr));
      const px = Math.floor(x * dpr);
      const py = Math.floor(y * dpr);

      camera.updateMatrixWorld();
      camera.setViewOffset(fullW, fullH, px, py, 1, 1);

      const prevTarget = renderer.getRenderTarget();
      const prevClearColor = renderer.getClearColor(new THREE.Color());
      const prevClearAlpha = renderer.getClearAlpha();

      try {
        renderer.setRenderTarget(this.pickTarget);
        renderer.setClearColor(0x000000, 1.0);
        renderer.clear(true, true, false);

        this.sceneMgr.sharedUniforms.uPassMode.value = 2.0;
        this.sceneMgr.sceneOpaque.overrideMaterial = this.sceneMgr.pickingMaterial;
        renderer.render(this.sceneMgr.sceneOpaque, camera);
        this.sceneMgr.sceneOpaque.overrideMaterial = null;

        if (this.sceneMgr.insulationMode === "solid" && this.sceneMgr.sceneInsulation.children.length > 0) {
          this.sceneMgr.sceneInsulation.overrideMaterial = this.sceneMgr.pickingMaterial;
          renderer.render(this.sceneMgr.sceneInsulation, camera);
          this.sceneMgr.sceneInsulation.overrideMaterial = null;
        }

        renderer.readRenderTargetPixels(this.pickTarget, 0, 0, 1, 1, this.pixelBuffer);
      } finally {
        this.sceneMgr.sceneOpaque.overrideMaterial = null;
        this.sceneMgr.sceneInsulation.overrideMaterial = null;
        renderer.setRenderTarget(prevTarget);
        renderer.setClearColor(prevClearColor, prevClearAlpha);
        camera.clearViewOffset();
      }

      const compId = (this.pixelBuffer[0] << 16) | (this.pixelBuffer[1] << 8) | this.pixelBuffer[2];
      if (compId <= 0 || compId >= this.store.components.length) return 0;
      return compId;
    }

    /**
     * Picks an exact 3D world point (in WebGL meters) on the component under (clientX, clientY),
     * supporting Vertex Snap and Pipe-Centerline Snap.
     */
    pick3DPoint(clientX, clientY, enableSnap) {
      const compId = this.pickComponentIdAt(clientX, clientY);
      if (compId <= 0) return null;

      this._ensureLookups();
      const rayCtx = this._setRayFromClient(clientX, clientY);
      if (!rayCtx) return null;
      const { ray, rect } = rayCtx;

      // 1. Check if component is a Parametric Straight Pipe
      const pipe = this._pipeByCompId.get(compId);
      if (pipe) {
        const A = new THREE.Vector3(pipe.start[0], pipe.start[1], pipe.start[2]);
        const B = new THREE.Vector3(pipe.end[0], pipe.end[1], pipe.end[2]);
        const segInfo = this._closestRayToSegment(ray.origin, ray.direction, A, B);

        if (enableSnap) {
          // Check endpoint or midpoint snap on pipe centerline (respecting active section clips)
          const mid = new THREE.Vector3().addVectors(A, B).multiplyScalar(0.5);
          const candidates = [A, B, mid, segInfo.pointOnSeg];
          for (const pt of candidates) {
            if (!this._isPointInsideClips(pt)) continue;
            const screenDist = this._screenDistancePx(pt, clientX, clientY, rect);
            if (screenDist <= 18) {
              return { compId, pointGl: pt, snapType: "centerline" };
            }
          }
          if (this._isPointInsideClips(segInfo.pointOnSeg)) {
            return { compId, pointGl: segInfo.pointOnSeg, snapType: "centerline" };
          }
        }

        const cylHit = this._intersectClippedPipe(ray, pipe);
        if (cylHit) {
          return { compId, pointGl: cylHit.pointGl, snapType: "surface" };
        }
        return { compId, pointGl: segInfo.pointOnSeg, snapType: enableSnap ? "centerline" : "surface" };
      }

      // 2. Raycast against triangles of this specific component (Prototype Instance or Batch triangles)
      const tris = this._extractComponentWorldTriangles(compId);
      let bestDist = Infinity;
      let bestHit = null;
      let bestTri = null;
      const v0 = this._v0;
      const v1 = this._v1;
      const v2 = this._v2;
      const hitTmp = this._hitTmp;

      for (let i = 0; i < tris.length; i += 9) {
        v0.set(tris[i], tris[i + 1], tris[i + 2]);
        v1.set(tris[i + 3], tris[i + 4], tris[i + 5]);
        v2.set(tris[i + 6], tris[i + 7], tris[i + 8]);

        const hit = ray.intersectTriangle(v0, v1, v2, false, hitTmp);
        if (hit && this._isPointInsideClips(hit)) {
          const d = ray.origin.distanceTo(hit);
          if (d < bestDist) {
            bestDist = d;
            bestHit = hit.clone();
            bestTri = [v0.clone(), v1.clone(), v2.clone()];
          }
        }
      }

      if (bestHit && enableSnap && bestTri) {
        // Snap to nearest vertex of hit triangle if within 16px on screen
        let bestVert = null;
        let bestPx = 16;
        for (const v of bestTri) {
          const px = this._screenDistancePx(v, clientX, clientY, rect);
          if (px < bestPx) {
            bestPx = px;
            bestVert = v;
          }
        }
        if (bestVert) {
          return { compId, pointGl: bestVert, snapType: "vertex" };
        }
      }

      if (bestHit) {
        return { compId, pointGl: bestHit, snapType: "surface" };
      }

      // 3. Fallback: intersect component bounding box
      const comp = this.store.components[compId];
      if (comp && comp.bboxGl) {
        const b = comp.bboxGl;
        const box = new THREE.Box3(
          new THREE.Vector3(b[0], b[1], b[2]),
          new THREE.Vector3(b[3], b[4], b[5])
        );
        const boxHit = new THREE.Vector3();
        if (ray.intersectBox(box, boxHit)) {
          return { compId, pointGl: boxHit, snapType: "surface" };
        }
        const center = new THREE.Vector3(
          0.5 * (b[0] + b[3]),
          0.5 * (b[1] + b[4]),
          0.5 * (b[2] + b[5])
        );
        return { compId, pointGl: center, snapType: "center" };
      }

      return null;
    }

    /**
     * Picks an exact 3D surface point AND outward surface normal (facing the camera) on the component
     * under (clientX, clientY). Used by Navisworks-style Section "Align to Surface".
     */
    pick3DSurface(clientX, clientY) {
      const compId = this.pickComponentIdAt(clientX, clientY);
      if (compId <= 0) return null;

      this._ensureLookups();
      const rayCtx = this._setRayFromClient(clientX, clientY);
      if (!rayCtx) return null;
      const { ray } = rayCtx;

      // 1. Parametric straight pipe (exact ray-cylinder + end-cap intersection respecting active section clips)
      const pipe = this._pipeByCompId.get(compId);
      if (pipe) {
        const cylHit = this._intersectClippedPipe(ray, pipe);
        if (cylHit) {
          return { compId, pointGl: cylHit.pointGl, normalGl: cylHit.normalGl };
        }

        // Fallback for grazing silhouette rays
        const A = new THREE.Vector3(pipe.start[0], pipe.start[1], pipe.start[2]);
        const B = new THREE.Vector3(pipe.end[0], pipe.end[1], pipe.end[2]);
        const axis = new THREE.Vector3().subVectors(B, A);
        if (axis.lengthSq() > 1e-12) axis.normalize();
        else axis.set(0, 1, 0);
        const dPerp = ray.direction.clone().addScaledVector(axis, -ray.direction.dot(axis));
        const segInfo = this._closestRayToSegment(ray.origin, ray.direction, A, B);
        let normal = dPerp.lengthSq() > 1e-8 ? dPerp.clone().negate().normalize() : axis.clone();
        if (normal.dot(ray.direction) > 0) normal.negate();
        const effectiveR = (this.sceneMgr.insulationMode === "solid" && pipe.insulR > pipe.outerR + 1e-4)
          ? pipe.insulR
          : pipe.outerR;
        const surfPt = segInfo.pointOnSeg.clone().addScaledVector(normal, effectiveR);
        return { compId, pointGl: surfPt, normalGl: normal };
      }

      // 2. Raycast component world triangles for exact face normal
      const tris = this._extractComponentWorldTriangles(compId);
      let bestDist = Infinity;
      let bestHit = null;
      let bestNormal = null;
      const v0 = this._v0;
      const v1 = this._v1;
      const v2 = this._v2;
      const hitTmp = this._hitTmp;
      const e1 = new THREE.Vector3();
      const e2 = new THREE.Vector3();
      const triN = new THREE.Vector3();

      for (let i = 0; i < tris.length; i += 9) {
        v0.set(tris[i], tris[i + 1], tris[i + 2]);
        v1.set(tris[i + 3], tris[i + 4], tris[i + 5]);
        v2.set(tris[i + 6], tris[i + 7], tris[i + 8]);

        const hit = ray.intersectTriangle(v0, v1, v2, false, hitTmp);
        if (hit && this._isPointInsideClips(hit)) {
          const d = ray.origin.distanceTo(hit);
          if (d < bestDist) {
            e1.subVectors(v1, v0);
            e2.subVectors(v2, v0);
            triN.crossVectors(e1, e2);
            if (triN.lengthSq() > 1e-14) {
              triN.normalize();
              if (triN.dot(ray.direction) > 0) triN.negate();
              bestDist = d;
              bestHit = hit.clone();
              bestNormal = triN.clone();
            }
          }
        }
      }

      if (bestHit && bestNormal) {
        return { compId, pointGl: bestHit, normalGl: bestNormal };
      }

      // 3. Bounding box fallback
      const comp = this.store.components[compId];
      if (comp && comp.bboxGl) {
        const b = comp.bboxGl;
        const box = new THREE.Box3(
          new THREE.Vector3(b[0], b[1], b[2]),
          new THREE.Vector3(b[3], b[4], b[5])
        );
        const boxHit = new THREE.Vector3();
        if (ray.intersectBox(box, boxHit)) {
          const eps = [
            { d: Math.abs(boxHit.x - b[0]), n: new THREE.Vector3(-1, 0, 0) },
            { d: Math.abs(boxHit.x - b[3]), n: new THREE.Vector3(1, 0, 0) },
            { d: Math.abs(boxHit.y - b[1]), n: new THREE.Vector3(0, -1, 0) },
            { d: Math.abs(boxHit.y - b[4]), n: new THREE.Vector3(0, 1, 0) },
            { d: Math.abs(boxHit.z - b[2]), n: new THREE.Vector3(0, 0, -1) },
            { d: Math.abs(boxHit.z - b[5]), n: new THREE.Vector3(0, 0, 1) }
          ].sort((a, bItem) => a.d - bItem.d);
          const n = eps[0].n;
          if (n.dot(ray.direction) > 0) n.negate();
          return { compId, pointGl: boxHit, normalGl: n };
        }
      }

      return null;
    }

    /**
     * Exact ray intersection against a finite straight pipe (cylinder walls + both end caps),
     * rejecting hits discarded by active section clipping planes and returning the closest visible hit.
     */
    _intersectClippedPipe(ray, pipe) {
      const A = new THREE.Vector3(pipe.start[0], pipe.start[1], pipe.start[2]);
      const B = new THREE.Vector3(pipe.end[0], pipe.end[1], pipe.end[2]);
      const axis = new THREE.Vector3().subVectors(B, A);
      const len = axis.length();
      if (len < 1e-6) return null;
      axis.divideScalar(len);

      const effectiveR = (this.sceneMgr.insulationMode === "solid" && pipe.insulR > pipe.outerR + 1e-4)
        ? pipe.insulR
        : pipe.outerR;
      const R = Math.max(1e-5, effectiveR);
      const rSq = R * R;
      let bestT = Infinity;
      let bestPt = null;
      let bestNormal = null;

      const consider = (t, pt, normal) => {
        if (!Number.isFinite(t) || t <= 1e-5 || t >= bestT) return;
        if (!this._isPointInsideClips(pt)) return;
        const n = normal.clone();
        if (n.lengthSq() < 1e-12) return;
        n.normalize();
        if (n.dot(ray.direction) > 0) n.negate();
        bestT = t;
        bestPt = pt;
        bestNormal = n;
      };

      // 1. Curved cylinder wall (test BOTH near & far roots in case near side is clipped)
      const dp = new THREE.Vector3().subVectors(ray.origin, A);
      const dDotA = ray.direction.dot(axis);
      const oDotA = dp.dot(axis);
      const dPerp = ray.direction.clone().addScaledVector(axis, -dDotA);
      const oPerp = dp.clone().addScaledVector(axis, -oDotA);

      const a = dPerp.dot(dPerp);
      const b = 2.0 * oPerp.dot(dPerp);
      const c = oPerp.dot(oPerp) - rSq;
      const disc = b * b - 4.0 * a * c;

      if (a > 1e-10 && disc >= 0) {
        const sqrtDisc = Math.sqrt(disc);
        const roots = [(-b - sqrtDisc) / (2.0 * a), (-b + sqrtDisc) / (2.0 * a)];
        for (const t of roots) {
          if (t <= 1e-5) continue;
          const hitPt = ray.origin.clone().addScaledVector(ray.direction, t);
          const s = hitPt.clone().sub(A).dot(axis);
          if (s >= -1e-4 && s <= len + 1e-4) {
            const clampedS = Math.max(0, Math.min(len, s));
            const axisPt = A.clone().addScaledVector(axis, clampedS);
            consider(t, hitPt, hitPt.clone().sub(axisPt));
          }
        }
      }

      // 2. Circular end caps at A (-axis) and B (+axis)
      if (Math.abs(dDotA) > 1e-6) {
        const tA = (A.clone().sub(ray.origin).dot(axis)) / dDotA;
        if (tA > 1e-5) {
          const hitA = ray.origin.clone().addScaledVector(ray.direction, tA);
          if (hitA.distanceToSquared(A) <= rSq * 1.02) {
            consider(tA, hitA, axis.clone().negate());
          }
        }
        const tB = (B.clone().sub(ray.origin).dot(axis)) / dDotA;
        if (tB > 1e-5) {
          const hitB = ray.origin.clone().addScaledVector(ray.direction, tB);
          if (hitB.distanceToSquared(B) <= rSq * 1.02) {
            consider(tB, hitB, axis.clone());
          }
        }
      }

      return bestPt ? { pointGl: bestPt, normalGl: bestNormal } : null;
    }

    /**
     * Projects cursor onto a camera-facing plane passing through originGl (used for smooth live preview over empty sky).
     */
    projectPointOnCameraPlane(clientX, clientY, originGl) {
      const rayCtx = this._setRayFromClient(clientX, clientY);
      if (!rayCtx) return null;
      const camDir = new THREE.Vector3();
      rayCtx.camera.getWorldDirection(camDir);
      const plane = new THREE.Plane().setFromNormalAndCoplanarPoint(camDir.negate(), originGl);
      const hit = new THREE.Vector3();
      if (rayCtx.ray.intersectPlane(plane, hit)) {
        return hit;
      }
      return null;
    }

    /**
     * Finds the closest point on the infinite 3D line (originGl + t * axisDirGl) to the camera ray
     * passing through (clientX, clientY). Safely falls back to camera-plane projection at grazing or behind-camera angles.
     */
    closestPointOnAxisLine(clientX, clientY, originGl, axisDirGl) {
      const rayCtx = this._setRayFromClient(clientX, clientY);
      if (!rayCtx) return originGl.clone();
      const u = rayCtx.ray.direction;
      const v = axisDirGl.clone().normalize();
      const w = new THREE.Vector3().subVectors(rayCtx.ray.origin, originGl);

      const a = u.dot(u);
      const b = u.dot(v);
      const c = v.dot(v);
      const d = u.dot(w);
      const e = v.dot(w);
      const denom = a * c - b * b;

      const bSize = new THREE.Vector3().subVectors(
        this.sceneMgr.sceneBoundsGl.max,
        this.sceneMgr.sceneBoundsGl.min
      );
      const maxRange = Math.max(500, bSize.length() * 4);

      if (Math.abs(denom) >= 1e-3) {
        const sc = (b * e - c * d) / denom;
        const tc = (a * e - b * d) / denom;
        if (sc > 0.05 && Number.isFinite(tc) && Math.abs(tc) <= maxRange) {
          return originGl.clone().addScaledVector(v, tc);
        }
      }

      // Grazing or behind-camera fallback: intersect camera-facing plane through originGl and project onto axis
      const planePt = this.projectPointOnCameraPlane(clientX, clientY, originGl);
      if (planePt) {
        const tc = Math.max(-maxRange, Math.min(maxRange, planePt.sub(originGl).dot(v)));
        return originGl.clone().addScaledVector(v, tc);
      }
      return originGl.clone();
    }

    /**
     * Computes exact shortest distance (and pipe clearance if applicable) between two components.
     */
    computeShortestDistance(compIdA, compIdB) {
      this._ensureLookups();
      const pipeA = this._pipeByCompId.get(compIdA);
      const pipeB = this._pipeByCompId.get(compIdB);

      if (pipeA && pipeB) {
        const a0 = new THREE.Vector3(...pipeA.start);
        const a1 = new THREE.Vector3(...pipeA.end);
        const b0 = new THREE.Vector3(...pipeB.start);
        const b1 = new THREE.Vector3(...pipeB.end);

        const segPair = this._closestSegmentToSegment(a0, a1, b0, b1);
        const centerDist = segPair.pA.distanceTo(segPair.pB);
        const clearance = Math.max(0, centerDist - pipeA.outerR - pipeB.outerR);

        const dir = new THREE.Vector3().subVectors(segPair.pB, segPair.pA);
        let surfA = segPair.pA.clone();
        let surfB = segPair.pB.clone();
        if (dir.lengthSq() > 1e-10) {
          dir.normalize();
          surfA.addScaledVector(dir, Math.min(pipeA.outerR, centerDist * 0.5));
          surfB.addScaledVector(dir, -Math.min(pipeB.outerR, centerDist * 0.5));
        }

        return {
          pointA: surfA,
          pointB: surfB,
          distanceMeters: clearance,
          centerDistanceMeters: centerDist,
          isPipeToPipe: true
        };
      }

      const ptsA = this._extractComponentSamplePoints(compIdA);
      const ptsB = this._extractComponentSamplePoints(compIdB);
      if (ptsA.length === 0 || ptsB.length === 0) return null;

      let minSq = Infinity;
      let bestA = ptsA[0];
      let bestB = ptsB[0];

      for (let i = 0; i < ptsA.length; i++) {
        const a = ptsA[i];
        for (let j = 0; j < ptsB.length; j++) {
          const b = ptsB[j];
          const dSq = a.distanceToSquared(b);
          if (dSq < minSq) {
            minSq = dSq;
            bestA = a;
            bestB = b;
          }
        }
      }

      return {
        pointA: bestA,
        pointB: bestB,
        distanceMeters: Math.sqrt(minSq),
        centerDistanceMeters: null,
        isPipeToPipe: false
      };
    }

    _appendTrianglesFromInstance(inst, protoList, out) {
      if (!inst || !protoList) return;
      const proto = protoList[inst.protoId];
      if (!proto) return;
      const pos = proto.positions;
      const idx = proto.indices;
      const m = inst.mat12;
      for (let i = 0; i + 2 < idx.length; i += 3) {
        for (let k = 0; k < 3; k++) {
          const vi = idx[i + k] * 3;
          const lx = pos[vi], ly = pos[vi + 1], lz = pos[vi + 2];
          out.push(
            m[0] * lx + m[1] * ly + m[2] * lz + m[3],
            m[4] * lx + m[5] * ly + m[6] * lz + m[7],
            m[8] * lx + m[9] * ly + m[10] * lz + m[11]
          );
        }
      }
    }

    _appendTrianglesFromBatchRanges(ranges, out) {
      if (!ranges) return;
      for (let r = 0; r < ranges.length; r++) {
        const { batch, start, end } = ranges[r];
        const idx = batch.indices;
        const pos = batch.positions;
        for (let i = start; i + 2 < end; i += 3) {
          const i0 = idx[i] * 3, i1 = idx[i + 1] * 3, i2 = idx[i + 2] * 3;
          out.push(
            pos[i0], pos[i0 + 1], pos[i0 + 2],
            pos[i1], pos[i1 + 1], pos[i1 + 2],
            pos[i2], pos[i2 + 1], pos[i2 + 2]
          );
        }
      }
    }

    _extractComponentWorldTriangles(compId, includeSolidInsulation = true) {
      const out = [];
      const inst = this._instByCompId.get(compId);
      if (inst) {
        this._appendTrianglesFromInstance(inst, this.store.prototypes, out);
      } else {
        const ranges = this._batchRangesByCompId ? this._batchRangesByCompId.get(compId) : null;
        this._appendTrianglesFromBatchRanges(ranges, out);
      }

      if (includeSolidInsulation && this.sceneMgr.insulationMode === "solid") {
        const insInst = this._insulInstByCompId ? this._insulInstByCompId.get(compId) : null;
        if (insInst) {
          this._appendTrianglesFromInstance(insInst, this.store.insulPrototypes, out);
        } else {
          const insRanges = this._insulBatchRangesByCompId ? this._insulBatchRangesByCompId.get(compId) : null;
          this._appendTrianglesFromBatchRanges(insRanges, out);
        }
      }
      return out;
    }

    _extractComponentSamplePoints(compId) {
      const pts = [];
      const pipe = this._pipeByCompId.get(compId);
      if (pipe) {
        const A = new THREE.Vector3(...pipe.start);
        const B = new THREE.Vector3(...pipe.end);
        const dir = new THREE.Vector3().subVectors(B, A);
        const len = Math.max(1e-5, dir.length());
        dir.divideScalar(len);

        // Orthogonal basis
        const up = Math.abs(dir.y) < 0.9 ? new THREE.Vector3(0, 1, 0) : new THREE.Vector3(1, 0, 0);
        const u = new THREE.Vector3().crossVectors(dir, up).normalize();
        const v = new THREE.Vector3().crossVectors(dir, u).normalize();

        const steps = 16;
        for (let s = 0; s <= steps; s++) {
          const c = new THREE.Vector3().lerpVectors(A, B, s / steps);
          for (let a = 0; a < 8; a++) {
            const ang = (a * Math.PI) / 4;
            const p = c.clone()
              .addScaledVector(u, Math.cos(ang) * pipe.outerR)
              .addScaledVector(v, Math.sin(ang) * pipe.outerR);
            pts.push(p);
          }
        }
        return pts;
      }

      const tris = this._extractComponentWorldTriangles(compId);
      const maxSamples = 600;
      const triCount = tris.length / 9;
      const stride = Math.max(1, Math.floor(triCount / maxSamples));

      for (let t = 0; t < triCount; t += stride) {
        const base = t * 9;
        const v0 = new THREE.Vector3(tris[base], tris[base + 1], tris[base + 2]);
        const v1 = new THREE.Vector3(tris[base + 3], tris[base + 4], tris[base + 5]);
        const v2 = new THREE.Vector3(tris[base + 6], tris[base + 7], tris[base + 8]);
        pts.push(v0, v1, v2);
        pts.push(new THREE.Vector3().add(v0).add(v1).add(v2).multiplyScalar(1 / 3));
      }

      if (pts.length === 0) {
        const comp = this.store.components[compId];
        if (comp && comp.bboxGl) {
          const b = comp.bboxGl;
          pts.push(new THREE.Vector3(0.5 * (b[0] + b[3]), 0.5 * (b[1] + b[4]), 0.5 * (b[2] + b[5])));
        }
      }
      return pts;
    }

    _isPointInsideClips(pt) {
      const count = this.sceneMgr.sharedUniforms.uClipCount.value;
      const planes = this.sceneMgr.clipPlanes;
      for (let i = 0; i < count; i++) {
        const pl = planes[i];
        if (pt.x * pl.x + pt.y * pl.y + pt.z * pl.z + pl.w < -0.0005) return false;
      }
      return true;
    }

    _screenDistancePx(worldPt, clientX, clientY, rect) {
      const p = worldPt.clone().project(this.sceneMgr.camera);
      if (!Number.isFinite(p.x) || !Number.isFinite(p.y) || !Number.isFinite(p.z) || p.z < -1 || p.z > 1) {
        return Infinity;
      }
      const sx = rect.left + (p.x * 0.5 + 0.5) * rect.width;
      const sy = rect.top + (-p.y * 0.5 + 0.5) * rect.height;
      const dist = Math.hypot(sx - clientX, sy - clientY);
      return Number.isFinite(dist) ? dist : Infinity;
    }

    _closestRayToSegment(rayOrigin, rayDir, segA, segB) {
      const u = rayDir;
      const v = new THREE.Vector3().subVectors(segB, segA);
      const w = new THREE.Vector3().subVectors(rayOrigin, segA);
      const a = u.dot(u);
      const b = u.dot(v);
      const c = v.dot(v);
      const d = u.dot(w);
      const e = v.dot(w);
      const D = a * c - b * b;

      let sc, tc;
      if (D < 1e-8) {
        sc = 0.0;
        tc = b > c ? d / b : e / Math.max(1e-8, c);
      } else {
        sc = (b * e - c * d) / D;
        tc = (a * e - b * d) / D;
      }
      tc = Math.max(0, Math.min(1, tc));
      sc = Math.max(0, (b * tc - d) / Math.max(1e-8, a));

      const pointOnRay = new THREE.Vector3().copy(rayOrigin).addScaledVector(u, sc);
      const pointOnSeg = new THREE.Vector3().copy(segA).addScaledVector(v, tc);
      return { pointOnRay, pointOnSeg, tSeg: tc };
    }

    _closestSegmentToSegment(p1, q1, p2, q2) {
      const d1 = new THREE.Vector3().subVectors(q1, p1);
      const d2 = new THREE.Vector3().subVectors(q2, p2);
      const r = new THREE.Vector3().subVectors(p1, p2);
      const a = d1.dot(d1);
      const e = d2.dot(d2);
      const f = d2.dot(r);

      let s = 0, t = 0;
      if (a <= 1e-8 && e <= 1e-8) {
        return { pA: p1.clone(), pB: p2.clone() };
      }
      if (a <= 1e-8) {
        t = Math.max(0, Math.min(1, f / e));
      } else {
        const c = d1.dot(r);
        if (e <= 1e-8) {
          s = Math.max(0, Math.min(1, -c / a));
        } else {
          const b = d1.dot(d2);
          const denom = a * e - b * b;
          if (denom !== 0) {
            s = Math.max(0, Math.min(1, (b * f - c * e) / denom));
          }
          t = (b * s + f) / e;
          if (t < 0) {
            t = 0;
            s = Math.max(0, Math.min(1, -c / a));
          } else if (t > 1) {
            t = 1;
            s = Math.max(0, Math.min(1, (b - c) / a));
          }
        }
      }

      return {
        pA: p1.clone().addScaledVector(d1, s),
        pB: p2.clone().addScaledVector(d2, t)
      };
    }
  }

  window.P3D = window.P3D || {};
  window.P3D.PickingEngine = PickingEngine;
})();
