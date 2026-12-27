(function () {
  "use strict";

  const textDecoder = new TextDecoder("utf-8");

  function base64ToUint8Array(b64) {
    const binStr = atob(b64);
    const len = binStr.length;
    const bytes = new Uint8Array(len);
    for (let i = 0; i < len; i++) {
      bytes[i] = binStr.charCodeAt(i);
    }
    return bytes;
  }

  async function decompressGzip(uint8) {
    // Check GZip magic header 0x1F 0x8B
    if (uint8.length >= 2 && uint8[0] === 0x1f && uint8[1] === 0x8b) {
      if (typeof DecompressionStream === "undefined") {
        throw new Error("Browser does not support native DecompressionStream('gzip'). Please use a modern Chrome, Edge, or Firefox browser.");
      }
      const ds = new DecompressionStream("gzip");
      const stream = new Blob([uint8]).stream().pipeThrough(ds);
      const ab = await new Response(stream).arrayBuffer();
      return new Uint8Array(ab);
    }
    return uint8;
  }

  function octDecodeNormalBuffer(octInt8, vertexCount) {
    const normals = new Float32Array(vertexCount * 3);
    const inv127 = 1.0 / 127.0;
    for (let i = 0; i < vertexCount; i++) {
      let ox = octInt8[i * 2] * inv127;
      let oy = octInt8[i * 2 + 1] * inv127;
      let nz = 1.0 - Math.abs(ox) - Math.abs(oy);
      if (nz < 0.0) {
        const tx = (1.0 - Math.abs(oy)) * (ox >= 0.0 ? 1.0 : -1.0);
        const ty = (1.0 - Math.abs(ox)) * (oy >= 0.0 ? 1.0 : -1.0);
        ox = tx;
        oy = ty;
      }
      const len = Math.sqrt(ox * ox + oy * oy + nz * nz) || 1.0;
      const invLen = 1.0 / len;
      const idx = i * 3;
      normals[idx] = ox * invLen;
      normals[idx + 1] = oy * invLen;
      normals[idx + 2] = nz * invLen;
    }
    return normals;
  }

  /**
   * Emergency client-side O(V + T) 3D spatial vertex-clustering guard for truly massive legacy prototypes,
   * protected by surface-area retention so slender assemblies (ladders, railings, handrails) are never shredded.
   */
  function decimatePrototypeIfOversized(positions, normals, indices, maxTris) {
    const triCount = (indices.length / 3) | 0;
    if (triCount <= maxTris || maxTris <= 0) {
      return { positions, normals, indices };
    }

    const vCount = (positions.length / 3) | 0;
    let minX = Infinity, minY = Infinity, minZ = Infinity;
    let maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
    for (let i = 0; i < positions.length; i += 3) {
      const x = positions[i], y = positions[i + 1], z = positions[i + 2];
      if (x < minX) minX = x;
      if (y < minY) minY = y;
      if (z < minZ) minZ = z;
      if (x > maxX) maxX = x;
      if (y > maxY) maxY = y;
      if (z > maxZ) maxZ = z;
    }

    let origArea = 0;
    for (let i = 0; i + 2 < indices.length; i += 3) {
      const p0 = indices[i] * 3, p1 = indices[i + 1] * 3, p2 = indices[i + 2] * 3;
      const ux = positions[p1] - positions[p0], uy = positions[p1 + 1] - positions[p0 + 1], uz = positions[p1 + 2] - positions[p0 + 2];
      const vx = positions[p2] - positions[p0], vy = positions[p2 + 1] - positions[p0 + 1], vz = positions[p2 + 2] - positions[p0 + 2];
      const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
      origArea += 0.5 * Math.sqrt(nx * nx + ny * ny + nz * nz);
    }

    const maxDim = Math.max(1e-5, maxX - minX, maxY - minY, maxZ - minZ);
    const gridRes = Math.max(32, Math.min(256, Math.floor(Math.sqrt(maxTris * 1.4))));
    const invCell = gridRes / maxDim;

    const cellMap = new Map();
    const vertexCluster = new Int32Array(vCount);
    const sumPos = [];
    const sumNorm = [];
    const counts = [];
    let clusterCount = 0;

    for (let v = 0; v < vCount; v++) {
      const p = v * 3;
      const x = positions[p], y = positions[p + 1], z = positions[p + 2];
      const gx = Math.max(0, Math.min(gridRes, Math.floor((x - minX) * invCell)));
      const gy = Math.max(0, Math.min(gridRes, Math.floor((y - minY) * invCell)));
      const gz = Math.max(0, Math.min(gridRes, Math.floor((z - minZ) * invCell)));
      const key = (gx * 262144) + (gy * 512) + gz;

      let cid = cellMap.get(key);
      if (cid === undefined) {
        cid = clusterCount++;
        cellMap.set(key, cid);
        sumPos.push(x, y, z);
        sumNorm.push(normals[p], normals[p + 1], normals[p + 2]);
        counts.push(1);
      } else {
        const c3 = cid * 3;
        sumPos[c3] += x; sumPos[c3 + 1] += y; sumPos[c3 + 2] += z;
        sumNorm[c3] += normals[p]; sumNorm[c3 + 1] += normals[p + 1]; sumNorm[c3 + 2] += normals[p + 2];
        counts[cid]++;
      }
      vertexCluster[v] = cid;
    }

    if (clusterCount < 3) {
      return { positions, normals, indices };
    }

    const outPos = new Float32Array(clusterCount * 3);
    const outNorm = new Float32Array(clusterCount * 3);
    for (let c = 0; c < clusterCount; c++) {
      const inv = 1.0 / counts[c];
      const c3 = c * 3;
      outPos[c3] = sumPos[c3] * inv;
      outPos[c3 + 1] = sumPos[c3 + 1] * inv;
      outPos[c3 + 2] = sumPos[c3 + 2] * inv;

      const nx = sumNorm[c3], ny = sumNorm[c3 + 1], nz = sumNorm[c3 + 2];
      const len = Math.sqrt(nx * nx + ny * ny + nz * nz) || 1.0;
      outNorm[c3] = nx / len;
      outNorm[c3 + 1] = ny / len;
      outNorm[c3 + 2] = nz / len;
    }

    const tempIndices = [];
    const seenFaces = new Set();
    let candArea = 0;
    for (let i = 0; i + 2 < indices.length; i += 3) {
      let c0 = vertexCluster[indices[i]];
      let c1 = vertexCluster[indices[i + 1]];
      let c2 = vertexCluster[indices[i + 2]];
      if (c0 === c1 || c1 === c2 || c2 === c0) continue;

      let a = c0, b = c1, c = c2;
      if (a > b) { const t = a; a = b; b = t; }
      if (b > c) { const t = b; b = c; c = t; }
      if (a > b) { const t = a; a = b; b = t; }
      const faceKey = `${a}:${b}:${c}`;
      if (seenFaces.has(faceKey)) continue;
      seenFaces.add(faceKey);

      const p0 = c0 * 3, p1 = c1 * 3, p2 = c2 * 3;
      const ux = outPos[p1] - outPos[p0], uy = outPos[p1 + 1] - outPos[p0 + 1], uz = outPos[p1 + 2] - outPos[p0 + 2];
      const vx = outPos[p2] - outPos[p0], vy = outPos[p2 + 1] - outPos[p0 + 1], vz = outPos[p2 + 2] - outPos[p0 + 2];
      const fnx = uy * vz - uz * vy;
      const fny = uz * vx - ux * vz;
      const fnz = ux * vy - uy * vx;
      const area2Sq = fnx * fnx + fny * fny + fnz * fnz;
      if (area2Sq <= 1e-16) continue;

      const avgNx = outNorm[p0] + outNorm[p1] + outNorm[p2];
      const avgNy = outNorm[p0 + 1] + outNorm[p1 + 1] + outNorm[p2 + 1];
      const avgNz = outNorm[p0 + 2] + outNorm[p1 + 2] + outNorm[p2 + 2];
      if (fnx * avgNx + fny * avgNy + fnz * avgNz < 0) {
        const tmp = c1; c1 = c2; c2 = tmp;
      }

      candArea += 0.5 * Math.sqrt(area2Sq);
      tempIndices.push(c0, c1, c2);
    }

    // Reject if clustering collapsed thin geometry (surface area retention < 85%)
    if (tempIndices.length < 3 || (origArea > 1e-10 && (candArea / origArea < 0.85 || candArea / origArea > 1.15))) {
      return { positions, normals, indices };
    }
    return {
      positions: outPos,
      normals: outNorm,
      indices: new Uint32Array(tempIndices)
    };
  }

  const IS_LITTLE_ENDIAN = new Uint8Array(new Uint16Array([1]).buffer)[0] === 1;
  const FLAG_HAS_INSULATION_MESHES = 0x01;

  class BinaryReader {
    constructor(uint8) {
      this.bytes = uint8;
      this.view = new DataView(uint8.buffer, uint8.byteOffset, uint8.byteLength);
      this.offset = 0;
    }
    remaining() {
      return this.bytes.length - this.offset;
    }
    u8() {
      const v = this.view.getUint8(this.offset);
      this.offset += 1;
      return v;
    }
    u16() {
      const v = this.view.getUint16(this.offset, true);
      this.offset += 2;
      return v;
    }
    i32() {
      const v = this.view.getInt32(this.offset, true);
      this.offset += 4;
      return v;
    }
    u32() {
      const v = this.view.getUint32(this.offset, true);
      this.offset += 4;
      return v;
    }
    f32() {
      const v = this.view.getFloat32(this.offset, true);
      this.offset += 4;
      return v;
    }
    readBytes(len) {
      const slice = this.bytes.subarray(this.offset, this.offset + len);
      this.offset += len;
      return slice;
    }
    readU32Array(count) {
      if (count <= 0) return new Uint32Array(0);
      const byteLen = count * 4;
      if (IS_LITTLE_ENDIAN) {
        const absOff = this.bytes.byteOffset + this.offset;
        const arr = (absOff & 3) === 0
          ? new Uint32Array(this.bytes.buffer, absOff, count).slice()
          : new Uint32Array(this.bytes.slice(this.offset, this.offset + byteLen).buffer);
        this.offset += byteLen;
        return arr;
      }
      const arr = new Uint32Array(count);
      for (let i = 0; i < count; i++) arr[i] = this.u32();
      return arr;
    }
    readI32Array(count) {
      if (count <= 0) return new Int32Array(0);
      const byteLen = count * 4;
      if (IS_LITTLE_ENDIAN) {
        const absOff = this.bytes.byteOffset + this.offset;
        const arr = (absOff & 3) === 0
          ? new Int32Array(this.bytes.buffer, absOff, count).slice()
          : new Int32Array(this.bytes.slice(this.offset, this.offset + byteLen).buffer);
        this.offset += byteLen;
        return arr;
      }
      const arr = new Int32Array(count);
      for (let i = 0; i < count; i++) arr[i] = this.i32();
      return arr;
    }
    readU16Array(count) {
      if (count <= 0) return new Uint16Array(0);
      const byteLen = count * 2;
      if (IS_LITTLE_ENDIAN) {
        const absOff = this.bytes.byteOffset + this.offset;
        const arr = (absOff & 1) === 0
          ? new Uint16Array(this.bytes.buffer, absOff, count).slice()
          : new Uint16Array(this.bytes.slice(this.offset, this.offset + byteLen).buffer);
        this.offset += byteLen;
        return arr;
      }
      const arr = new Uint16Array(count);
      for (let i = 0; i < count; i++) arr[i] = this.u16();
      return arr;
    }
    readF32Array(count) {
      if (count <= 0) return new Float32Array(0);
      const byteLen = count * 4;
      if (IS_LITTLE_ENDIAN) {
        const absOff = this.bytes.byteOffset + this.offset;
        const arr = (absOff & 3) === 0
          ? new Float32Array(this.bytes.buffer, absOff, count).slice()
          : new Float32Array(this.bytes.slice(this.offset, this.offset + byteLen).buffer);
        this.offset += byteLen;
        return arr;
      }
      const arr = new Float32Array(count);
      for (let i = 0; i < count; i++) arr[i] = this.f32();
      return arr;
    }
    readI8Array(count) {
      if (count <= 0) return new Int8Array(0);
      const view = new Int8Array(this.bytes.buffer, this.bytes.byteOffset + this.offset, count);
      this.offset += count;
      return view;
    }
  }

  /**
   * Central repository for all loaded components, models (including appended .p3dweb packages),
   * prototypes, pipes, instances, and batches.
   */
  class ModelStore {
    constructor() {
      this.models = []; // { id, title, header, compIdStart, compIdEnd, visible, offsetGl: [dx,dy,dz] }
      this.baseOriginCad = null;
      this.baseMetersPerUnit = 0.001;
      this.baseSourceUnit = "mm";
      this._hasFixedBaseOrigin = false;
      this._hasFixedBaseUnit = false;
      this.cylinderSegments = 20;

      // Component array indexed by 1-based global CompId (index 0 is null dummy)
      this.components = [null];
      this.prototypes = []; // indexed by global ProtoId
      this.pipes = [];
      this.instances = [];
      this.batches = [];
      this.insulPrototypes = []; // indexed by global InsulProtoId
      this.insulInstances = [];
      this.insulBatches = [];
      this.totalTriangles = 0;

      // Active loading context for multi-chunk streaming of current model
      this._activeModel = null;
    }

    /**
     * Locks the base CAD world origin (and optionally source unit) before chunk 0 loads,
     * ensuring 0.0 mm drift across multi-DWG federation and Layer 0 removal.
     */
    setFixedBaseOrigin(originCad, sourceUnit) {
      if (
        !Array.isArray(originCad) ||
        originCad.length !== 3 ||
        !originCad.every((v) => typeof v === "number" && Number.isFinite(v))
      ) {
        return false;
      }
      this._hasFixedBaseOrigin = true;
      this.baseOriginCad = [originCad[0], originCad[1], originCad[2]];
      if (typeof sourceUnit === "string" && sourceUnit.trim().length > 0) {
        const u = sourceUnit.trim().toLowerCase();
        if (u === "m" || u === "meters" || u === "meter") {
          this.baseSourceUnit = "m";
          this.baseMetersPerUnit = 1.0;
        } else if (u === "cm" || u === "centimeters" || u === "centimeter") {
          this.baseSourceUnit = "cm";
          this.baseMetersPerUnit = 0.01;
        } else if (u === "in" || u === "inches" || u === "inch") {
          this.baseSourceUnit = "in";
          this.baseMetersPerUnit = 0.0254;
        } else if (u === "ft" || u === "ft-in" || u === "feet" || u === "foot") {
          this.baseSourceUnit = u === "ft-in" ? "ft-in" : "ft";
          this.baseMetersPerUnit = 0.3048;
        } else {
          this.baseSourceUnit = "mm";
          this.baseMetersPerUnit = 0.001;
        }
        this._hasFixedBaseUnit = true;
      } else {
        this._hasFixedBaseUnit = false;
      }
      return true;
    }

    async loadBase64Chunk(b64, overrideModelName, options) {
      const compressed = base64ToUint8Array(b64);
      const raw = await decompressGzip(compressed);
      return this.parseRawChunk(raw, overrideModelName, options);
    }

    async loadArrayBufferPackage(arrayBuffer, overrideModelName, options) {
      const compressed = new Uint8Array(arrayBuffer);
      const raw = await decompressGzip(compressed);
      return this.parseRawChunk(raw, overrideModelName, options);
    }

    parseRawChunk(rawBytes, overrideModelName, options) {
      const br = new BinaryReader(rawBytes);
      const m0 = br.u8(), m1 = br.u8(), m2 = br.u8(), m3 = br.u8();
      if (m0 !== 0x50 || m1 !== 0x33 || m2 !== 0x44 || m3 !== 0x57) {
        throw new Error("Invalid P3DW binary header.");
      }
      const version = br.u16();
      if (version !== 1) {
        throw new Error("Unsupported P3DW version: " + version);
      }
      const chunkType = br.u8();
      const flags = br.u8();

      const delta = {
        chunkType,
        model: null,
        newPipes: [],
        newPrototypes: [],
        newInstances: [],
        newBatches: [],
        newInsulPrototypes: [],
        newInsulInstances: [],
        newInsulBatches: []
      };

      if (chunkType === 0 || chunkType === 1) {
        const jsonLen = br.u32();
        const headerStr = textDecoder.decode(br.readBytes(jsonLen));
        const header = JSON.parse(headerStr);
        const hasHeaderTitle = typeof header.modelTitle === "string" && header.modelTitle.trim().length > 0;
        const fallbackOnly = !!(options && options.fallbackOnly);
        if (typeof overrideModelName === "string" && overrideModelName.trim().length > 0) {
          if (!fallbackOnly || !hasHeaderTitle) {
            header.modelTitle = overrideModelName;
          }
        } else if (!hasHeaderTitle) {
          header.modelTitle = "";
        }

        if (this.models.length === 0) {
          if (!this._hasFixedBaseOrigin) {
            this.baseOriginCad = header.worldOriginCad || [0, 0, 0];
          }
          if (!this._hasFixedBaseUnit) {
            this.baseMetersPerUnit = header.metersPerUnit || 0.001;
            this.baseSourceUnit = header.sourceUnit || "mm";
          }
          this.cylinderSegments = header.cylinderSegments || 20;
        }

        // Compute WebGL meters offset relative to base model origin
        const mScale = header.metersPerUnit || 0.001;
        const mOrig = header.worldOriginCad || [0, 0, 0];
        const dCadX_m = mOrig[0] * mScale - this.baseOriginCad[0] * this.baseMetersPerUnit;
        const dCadY_m = mOrig[1] * mScale - this.baseOriginCad[1] * this.baseMetersPerUnit;
        const dCadZ_m = mOrig[2] * mScale - this.baseOriginCad[2] * this.baseMetersPerUnit;
        // CAD (X, Y, Z) -> WebGL (X, Z, -Y)
        const offsetGl = [dCadX_m || 0, dCadZ_m || 0, -dCadY_m || 0];

        const compIdOffset = this.components.length - 1;
        const protoIdOffset = this.prototypes.length;
        const insulProtoIdOffset = this.insulPrototypes.length;

        // Read StringTable
        const strCount = br.u32();
        const totalUtf8 = br.u32();
        const strLengths = br.readU32Array(strCount);
        const strings = new Array(strCount);
        for (let i = 0; i < strCount; i++) {
          const sLen = strLengths[i];
          strings[i] = sLen > 0 ? textDecoder.decode(br.readBytes(sLen)) : "";
        }

        // Read Columnar ComponentMetadata
        const compCount = br.u32();
        const localCompIds = br.readI32Array(compCount);
        const srcIdx = br.readU32Array(compCount);
        const catIdx = br.readU32Array(compCount);
        const lineIdx = br.readU32Array(compCount);
        const sizeIdx = br.readU32Array(compCount);
        const specIdx = br.readU32Array(compCount);
        const srvIdx = br.readU32Array(compCount);
        const typeIdx = br.readU32Array(compCount);
        const tagIdx = br.readU32Array(compCount);
        const layerIdx = br.readU32Array(compCount);
        const colorRgb = br.readU32Array(compCount);
        const bboxes = br.readF32Array(compCount * 6);
        const engMetrics = br.readF32Array(compCount * 4);
        const propStart = br.readU32Array(compCount);
        const propCount = br.readU16Array(compCount);
        const totalPropPairs = br.u32();
        const propPairs = br.readU32Array(totalPropPairs * 2);

        const modelId = this.models.length;
        const compIdMap = new Map();

        for (let i = 0; i < compCount; i++) {
          const globalCompId = compIdOffset + i + 1;
          compIdMap.set(localCompIds[i], globalCompId);

          const bOff = i * 6;
          const bboxGl = [
            bboxes[bOff] + offsetGl[0],
            bboxes[bOff + 1] + offsetGl[1],
            bboxes[bOff + 2] + offsetGl[2],
            bboxes[bOff + 3] + offsetGl[0],
            bboxes[bOff + 4] + offsetGl[1],
            bboxes[bOff + 5] + offsetGl[2]
          ];

          const eOff = i * 4;
          const cop = engMetrics[eOff];
          const bop = engMetrics[eOff + 1];
          const top = engMetrics[eOff + 2];
          const pipeLen = engMetrics[eOff + 3];

          let srcModelName = strings[srcIdx[i]] || header.modelTitle || "Model";
          if (modelId > 0 && srcModelName === "Current Drawing") {
            srcModelName = header.modelTitle || ("Appended Model " + modelId);
          }

          this.components.push({
            compId: globalCompId,
            modelId,
            sourceModel: srcModelName,
            category: strings[catIdx[i]] || "Generic3D",
            lineNumber: strings[lineIdx[i]] || "Unassigned",
            size: strings[sizeIdx[i]] || "",
            spec: strings[specIdx[i]] || "",
            service: strings[srvIdx[i]] || "",
            partType: strings[typeIdx[i]] || "Part",
            tag: strings[tagIdx[i]] || "",
            layer: strings[layerIdx[i]] || "0",
            colorRgb: colorRgb[i],
            bboxGl,
            cop,
            bop,
            top,
            pipeLength: pipeLen,
            _strings: strings,
            _propPairs: propPairs,
            _propStart: propStart[i],
            _propCount: propCount[i],
            _propsCache: null,
            getProperties() {
              if (!this._propsCache) {
                const map = {};
                const start = this._propStart * 2;
                const end = start + this._propCount * 2;
                for (let p = start; p < end; p += 2) {
                  const k = this._strings[this._propPairs[p]];
                  const v = this._strings[this._propPairs[p + 1]];
                  if (k) map[k] = v;
                }
                this._propsCache = map;
              }
              return this._propsCache;
            }
          });
        }

        const modelEntry = {
          id: modelId,
          title: header.modelTitle || ("Model " + (modelId + 1)),
          header,
          compIdStart: compIdOffset + 1,
          compIdEnd: this.components.length - 1,
          protoIdOffset,
          insulProtoIdOffset,
          compIdMap,
          offsetGl,
          visible: true
        };
        this.models.push(modelEntry);
        this._activeModel = modelEntry;
        delta.model = modelEntry;

        // Read PipeStream
        const pipeCount = br.u32();
        for (let i = 0; i < pipeCount; i++) {
          const localCid = br.i32();
          const compId = compIdMap.get(localCid) || (compIdOffset + localCid);
          const sx = br.f32() + offsetGl[0];
          const sy = br.f32() + offsetGl[1];
          const sz = br.f32() + offsetGl[2];
          const ex = br.f32() + offsetGl[0];
          const ey = br.f32() + offsetGl[1];
          const ez = br.f32() + offsetGl[2];
          const outerR = br.f32();
          const insulR = br.f32();
          const pipeObj = {
            compId,
            start: [sx, sy, sz],
            end: [ex, ey, ez],
            outerR,
            insulR
          };
          this.pipes.push(pipeObj);
          delta.newPipes.push(pipeObj);
        }

        // Read PrototypeStream (preserve full fidelity; only emergency-guard absurdly dense legacy prototypes)
        const protoCount = br.u32();
        for (let i = 0; i < protoCount; i++) {
          const localPid = br.i32();
          const globalPid = protoIdOffset + localPid;
          const vCount = br.i32();
          const iCount = br.i32();
          const rawPositions = br.readF32Array(vCount * 3);
          const octNormals = br.readI8Array(vCount * 2);
          const rawNormals = octDecodeNormalBuffer(octNormals, vCount);
          const rawIndices = br.readU32Array(iCount);

          const guarded = decimatePrototypeIfOversized(rawPositions, rawNormals, rawIndices, 60000);
          const protoObj = {
            protoId: globalPid,
            positions: guarded.positions,
            normals: guarded.normals,
            indices: guarded.indices
          };
          this.prototypes[globalPid] = protoObj;
          delta.newPrototypes.push(protoObj);
        }
      }

      const active = this._activeModel;
      if (!active) {
        throw new Error("Continuation chunk received before header chunk.");
      }

      // Read InstanceStream
      const instCount = br.u32();
      for (let i = 0; i < instCount; i++) {
        const localPid = br.i32();
        const localCid = br.i32();
        const mat = br.readF32Array(12);
        // Apply model origin offset to translation components Tx (mat[3]), Ty (mat[7]), Tz (mat[11])
        mat[3] += active.offsetGl[0];
        mat[7] += active.offsetGl[1];
        mat[11] += active.offsetGl[2];

        const instObj = {
          protoId: active.protoIdOffset + localPid,
          compId: active.compIdMap.get(localCid) || (active.compIdStart - 1 + localCid),
          mat12: mat
        };
        this.instances.push(instObj);
        delta.newInstances.push(instObj);
      }

      // Read BatchStream
      const batchCount = br.u32();
      for (let i = 0; i < batchCount; i++) {
        const batchId = br.i32();
        const vCount = br.i32();
        const iCount = br.i32();
        const positions = br.readF32Array(vCount * 3);
        if (active.offsetGl[0] !== 0 || active.offsetGl[1] !== 0 || active.offsetGl[2] !== 0) {
          const ox = active.offsetGl[0], oy = active.offsetGl[1], oz = active.offsetGl[2];
          for (let v = 0; v < vCount * 3; v += 3) {
            positions[v] += ox;
            positions[v + 1] += oy;
            positions[v + 2] += oz;
          }
        }
        const octNormals = br.readI8Array(vCount * 2);
        const normals = octDecodeNormalBuffer(octNormals, vCount);
        const vertexCompIds = br.readU32Array(vCount);
        if (active.compIdStart > 1) {
          const cMap = active.compIdMap;
          const cOff = active.compIdStart - 1;
          for (let v = 0; v < vCount; v++) {
            const oldId = vertexCompIds[v];
            vertexCompIds[v] = cMap.get(oldId) || (cOff + oldId);
          }
        }
        const indices = br.readU32Array(iCount);

        const batchObj = {
          batchId: this.batches.length,
          localBatchId: batchId,
          positions,
          normals,
          vertexCompIds,
          indices
        };
        this.batches.push(batchObj);
        delta.newBatches.push(batchObj);
      }

      // Optional trailing fitting/bend insulation mesh sections (backward-compatible P3DW v1 extension)
      if ((flags & FLAG_HAS_INSULATION_MESHES) !== 0 && br.remaining() >= 4) {
        if (chunkType === 0 || chunkType === 1) {
          const insProtoCount = br.u32();
          for (let i = 0; i < insProtoCount; i++) {
            const localPid = br.i32();
            const globalPid = active.insulProtoIdOffset + localPid;
            const vCount = br.i32();
            const iCount = br.i32();
            const positions = br.readF32Array(vCount * 3);
            const octNormals = br.readI8Array(vCount * 2);
            const normals = octDecodeNormalBuffer(octNormals, vCount);
            const indices = br.readU32Array(iCount);
            const protoObj = {
              protoId: globalPid,
              positions,
              normals,
              indices
            };
            this.insulPrototypes[globalPid] = protoObj;
            delta.newInsulPrototypes.push(protoObj);
          }
        }

        if (br.remaining() >= 4) {
          const insInstCount = br.u32();
          for (let i = 0; i < insInstCount; i++) {
            const localPid = br.i32();
            const localCid = br.i32();
            const mat = br.readF32Array(12);
            mat[3] += active.offsetGl[0];
            mat[7] += active.offsetGl[1];
            mat[11] += active.offsetGl[2];

            const instObj = {
              protoId: active.insulProtoIdOffset + localPid,
              compId: active.compIdMap.get(localCid) || (active.compIdStart - 1 + localCid),
              mat12: mat
            };
            this.insulInstances.push(instObj);
            delta.newInsulInstances.push(instObj);
          }
        }

        if (br.remaining() >= 4) {
          const insBatchCount = br.u32();
          for (let i = 0; i < insBatchCount; i++) {
            const batchId = br.i32();
            const vCount = br.i32();
            const iCount = br.i32();
            const positions = br.readF32Array(vCount * 3);
            if (active.offsetGl[0] !== 0 || active.offsetGl[1] !== 0 || active.offsetGl[2] !== 0) {
              const ox = active.offsetGl[0], oy = active.offsetGl[1], oz = active.offsetGl[2];
              for (let v = 0; v < vCount * 3; v += 3) {
                positions[v] += ox;
                positions[v + 1] += oy;
                positions[v + 2] += oz;
              }
            }
            const octNormals = br.readI8Array(vCount * 2);
            const normals = octDecodeNormalBuffer(octNormals, vCount);
            const vertexCompIds = br.readU32Array(vCount);
            if (active.compIdStart > 1) {
              const cMap = active.compIdMap;
              const cOff = active.compIdStart - 1;
              for (let v = 0; v < vCount; v++) {
                const oldId = vertexCompIds[v];
                vertexCompIds[v] = cMap.get(oldId) || (cOff + oldId);
              }
            }
            const indices = br.readU32Array(iCount);

            const batchObj = {
              batchId: this.insulBatches.length,
              localBatchId: batchId,
              positions,
              normals,
              vertexCompIds,
              indices
            };
            this.insulBatches.push(batchObj);
            delta.newInsulBatches.push(batchObj);
          }
        }
      }

      return delta;
    }

    getModelMetersPerUnit(modelId) {
      const m = this.models[modelId];
      return (m && m.header && m.header.metersPerUnit) ? m.header.metersPerUnit : this.baseMetersPerUnit;
    }

    getMetersPerUnit(targetUnit) {
      const unit = targetUnit || this.baseSourceUnit || "mm";
      if (unit === "cm") return 0.01;
      if (unit === "m") return 1.0;
      if (unit === "in") return 0.0254;
      if (unit === "ft" || unit === "ft-in") return 0.3048;
      return 0.001;
    }

    /**
     * Converts a WebGL point [x, y, z] in meters back to CAD world coordinates [E, N, EL]
     * in the specified display unit ('mm', 'm', 'in', 'ft').
     */
    webGlToCadPoint(glPt, targetUnit) {
      const metersPerTarget = this.getMetersPerUnit(targetUnit);

      const origCadMeters = [
        (this.baseOriginCad ? this.baseOriginCad[0] : 0) * this.baseMetersPerUnit,
        (this.baseOriginCad ? this.baseOriginCad[1] : 0) * this.baseMetersPerUnit,
        (this.baseOriginCad ? this.baseOriginCad[2] : 0) * this.baseMetersPerUnit
      ];

      const eastMeters = origCadMeters[0] + glPt[0];
      const northMeters = origCadMeters[1] - glPt[2];
      const elevMeters = origCadMeters[2] + glPt[1];

      return [
        eastMeters / metersPerTarget,
        northMeters / metersPerTarget,
        elevMeters / metersPerTarget
      ];
    }

    /**
     * Converts a CAD world coordinate [E, N, EL] in the specified unit back to WebGL meters [x, y, z].
     */
    cadToWebGlPoint(cadPt, sourceUnit) {
      const metersPerSource = this.getMetersPerUnit(sourceUnit);

      const origCadMeters = [
        (this.baseOriginCad ? this.baseOriginCad[0] : 0) * this.baseMetersPerUnit,
        (this.baseOriginCad ? this.baseOriginCad[1] : 0) * this.baseMetersPerUnit,
        (this.baseOriginCad ? this.baseOriginCad[2] : 0) * this.baseMetersPerUnit
      ];

      const eastMeters = cadPt[0] * metersPerSource;
      const northMeters = cadPt[1] * metersPerSource;
      const elevMeters = cadPt[2] * metersPerSource;

      return [
        eastMeters - origCadMeters[0],
        elevMeters - origCadMeters[2],
        -(northMeters - origCadMeters[1])
      ];
    }

    convertSourceValueToUnit(valSourceUnits, targetUnit, modelId) {
      if (Number.isNaN(valSourceUnits) || valSourceUnits === null || valSourceUnits === undefined) {
        return NaN;
      }
      const unit = targetUnit || this.baseSourceUnit || "mm";
      const srcMetersPerUnit = modelId !== undefined ? this.getModelMetersPerUnit(modelId) : this.baseMetersPerUnit;
      const metersPerTarget = this.getMetersPerUnit(unit);
      return (valSourceUnits * srcMetersPerUnit) / metersPerTarget;
    }

    formatLength(metersVal, targetUnit) {
      const unit = targetUnit || this.baseSourceUnit || "mm";
      if (unit === "ft-in" || unit === "ft") {
        const totalInches = metersVal / 0.0254;
        const sign = totalInches < 0 ? "-" : "";
        const absIn = Math.abs(totalInches);
        const ft = Math.floor(absIn / 12);
        const remIn = (absIn - ft * 12).toFixed(2);
        return `${sign}${ft}'-${remIn}"`;
      }
      if (unit === "m") {
        return `${metersVal.toFixed(3)} m`;
      }
      if (unit === "cm") {
        return `${(metersVal * 100.0).toFixed(2)} cm`;
      }
      if (unit === "in") {
        return `${(metersVal / 0.0254).toFixed(2)} in`;
      }
      return `${(metersVal * 1000.0).toFixed(1)} mm`;
    }
  }

  window.P3D = window.P3D || {};
  window.P3D.ModelStore = ModelStore;
})();
