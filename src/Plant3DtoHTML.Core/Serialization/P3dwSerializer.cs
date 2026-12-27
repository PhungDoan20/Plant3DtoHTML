using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Serialization;

public sealed class P3dwHeaderDto
{
    public string modelTitle { get; set; } = "Plant 3D Model";
    public string sourceUnit { get; set; } = "mm";
    public double metersPerUnit { get; set; } = 0.001;
    public int cylinderSegments { get; set; } = 20;
    public double[] worldOriginCad { get; set; } = new double[3];
    public double[] worldBBoxCad { get; set; } = new double[6];
    public int totalComponents { get; set; }
    public int totalPipes { get; set; }
    public int totalPrototypes { get; set; }
    public int totalInstances { get; set; }
    public int totalBatches { get; set; }
    public int totalInsulPrototypes { get; set; }
    public int totalInsulInstances { get; set; }
    public int totalInsulBatches { get; set; }
    public long totalTriangles { get; set; }
    public string exportId { get; set; } = "";
    public string exportUtc { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DwgSourceLinkMetadata? sourceLink { get; set; }
}

public static class P3dwSerializer
{
    public const byte ChunkTypeFull = 0;
    public const byte ChunkTypeHeaderAndCore = 1;
    public const byte ChunkTypeContinuation = 2;

    /// <summary>
    /// Backward-compatible P3DW v1 flag (byte offset 7) indicating trailing insulation mesh sections
    /// (InsulPrototypes on Header/Full chunks, plus InsulInstances and InsulBatches) follow BatchStream.
    /// Legacy v1 readers ignore offset 7 and stop cleanly at the end of BatchStream.
    /// </summary>
    public const byte FlagHasInsulationMeshes = 0x01;

    private static readonly JsonSerializerOptions HeaderJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Serializes the entire CompiledScene into a single GZip-compressed P3DW v1 binary payload (.p3dweb).
    /// </summary>
    public static byte[] WriteFullPackage(CompiledScene scene)
    {
        bool hasInsul = scene.InsulationPrototypes.Count > 0 ||
                        scene.InsulationInstances.Count > 0 ||
                        scene.InsulationBatches.Count > 0;
        byte flags = hasInsul ? FlagHasInsulationMeshes : (byte)0;

        using var rawMs = new MemoryStream();
        using (var bw = new BinaryWriter(rawMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteMagicHeader(bw, ChunkTypeFull, flags);
            WriteHeaderAndCoreSections(bw, scene);
            WriteInstancesSection(bw, scene.Instances, 0, scene.Instances.Count);
            WriteBatchesSection(bw, scene.Batches, 0, scene.Batches.Count);

            if (hasInsul)
            {
                WritePrototypesSection(bw, scene.InsulationPrototypes);
                WriteInstancesSection(bw, scene.InsulationInstances, 0, scene.InsulationInstances.Count);
                WriteBatchesSection(bw, scene.InsulationBatches, 0, scene.InsulationBatches.Count);
            }
        }
        return CompressGZip(rawMs.ToArray());
    }

    /// <summary>
    /// Splits a CompiledScene into one or more GZip-compressed P3DW v1 chunks so large models
    /// can be loaded progressively via script chunks without freezing the browser.
    /// </summary>
    public static List<byte[]> WriteChunkedPayloads(CompiledScene scene, int targetUncompressedChunkBytes = 8 * 1024 * 1024)
    {
        // Estimate whether everything fits in a single chunk
        long approxGeomBytes = (scene.Instances.Count + scene.InsulationInstances.Count) * 56L;
        foreach (var b in scene.Batches)
        {
            approxGeomBytes += b.VertexCount * 18L + b.Indices.Length * 4L;
        }
        foreach (var b in scene.InsulationBatches)
        {
            approxGeomBytes += b.VertexCount * 18L + b.Indices.Length * 4L;
        }

        if (approxGeomBytes <= targetUncompressedChunkBytes &&
            (scene.Batches.Count + scene.InsulationBatches.Count) <= 2)
        {
            return new List<byte[]> { WriteFullPackage(scene) };
        }

        var chunks = new List<byte[]>();

        // Chunk 0: Header + StringTable + Metadata + Pipes + Prototypes (+ InsulationPrototypes if any)
        bool hasInsulProtos = scene.InsulationPrototypes.Count > 0;
        using (var ms0 = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms0, Encoding.UTF8, leaveOpen: true))
            {
                WriteMagicHeader(bw, ChunkTypeHeaderAndCore, hasInsulProtos ? FlagHasInsulationMeshes : (byte)0);
                WriteHeaderAndCoreSections(bw, scene);
                WriteInstancesSection(bw, scene.Instances, 0, 0);
                WriteBatchesSection(bw, scene.Batches, 0, 0);
                if (hasInsulProtos)
                {
                    WritePrototypesSection(bw, scene.InsulationPrototypes);
                    WriteInstancesSection(bw, scene.InsulationInstances, 0, 0);
                    WriteBatchesSection(bw, scene.InsulationBatches, 0, 0);
                }
            }
            chunks.Add(CompressGZip(ms0.ToArray()));
        }

        // Bare instance chunks (up to 60,000 instances per chunk)
        const int maxInstancesPerChunk = 60_000;
        for (int i = 0; i < scene.Instances.Count; i += maxInstancesPerChunk)
        {
            int count = Math.Min(maxInstancesPerChunk, scene.Instances.Count - i);
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteMagicHeader(bw, ChunkTypeContinuation, 0);
                WriteInstancesSection(bw, scene.Instances, i, count);
                WriteBatchesSection(bw, scene.Batches, 0, 0);
            }
            chunks.Add(CompressGZip(ms.ToArray()));
        }

        // Bare batch chunks (group batches up to targetUncompressedChunkBytes)
        int batchStart = 0;
        while (batchStart < scene.Batches.Count)
        {
            long accBytes = 0;
            int batchEnd = batchStart;
            while (batchEnd < scene.Batches.Count)
            {
                var b = scene.Batches[batchEnd];
                long bBytes = b.VertexCount * 18L + b.Indices.Length * 4L;
                if (batchEnd > batchStart && accBytes + bBytes > targetUncompressedChunkBytes)
                    break;
                accBytes += bBytes;
                batchEnd++;
            }

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteMagicHeader(bw, ChunkTypeContinuation, 0);
                WriteInstancesSection(bw, scene.Instances, 0, 0);
                WriteBatchesSection(bw, scene.Batches, batchStart, batchEnd - batchStart);
            }
            chunks.Add(CompressGZip(ms.ToArray()));
            batchStart = batchEnd;
        }

        // Fitting/bend insulation instance chunks
        for (int i = 0; i < scene.InsulationInstances.Count; i += maxInstancesPerChunk)
        {
            int count = Math.Min(maxInstancesPerChunk, scene.InsulationInstances.Count - i);
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteMagicHeader(bw, ChunkTypeContinuation, FlagHasInsulationMeshes);
                WriteInstancesSection(bw, scene.Instances, 0, 0);
                WriteBatchesSection(bw, scene.Batches, 0, 0);
                WriteInstancesSection(bw, scene.InsulationInstances, i, count);
                WriteBatchesSection(bw, scene.InsulationBatches, 0, 0);
            }
            chunks.Add(CompressGZip(ms.ToArray()));
        }

        // Fitting/bend insulation batch chunks
        int insBatchStart = 0;
        while (insBatchStart < scene.InsulationBatches.Count)
        {
            long accBytes = 0;
            int insBatchEnd = insBatchStart;
            while (insBatchEnd < scene.InsulationBatches.Count)
            {
                var b = scene.InsulationBatches[insBatchEnd];
                long bBytes = b.VertexCount * 18L + b.Indices.Length * 4L;
                if (insBatchEnd > insBatchStart && accBytes + bBytes > targetUncompressedChunkBytes)
                    break;
                accBytes += bBytes;
                insBatchEnd++;
            }

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteMagicHeader(bw, ChunkTypeContinuation, FlagHasInsulationMeshes);
                WriteInstancesSection(bw, scene.Instances, 0, 0);
                WriteBatchesSection(bw, scene.Batches, 0, 0);
                WriteInstancesSection(bw, scene.InsulationInstances, 0, 0);
                WriteBatchesSection(bw, scene.InsulationBatches, insBatchStart, insBatchEnd - insBatchStart);
            }
            chunks.Add(CompressGZip(ms.ToArray()));
            insBatchStart = insBatchEnd;
        }

        return chunks;
    }

    private static void WriteMagicHeader(BinaryWriter bw, byte chunkType, byte flags)
    {
        bw.Write((byte)'P');
        bw.Write((byte)'3');
        bw.Write((byte)'D');
        bw.Write((byte)'W');
        bw.Write((ushort)1); // Version 1 (backward-compatible)
        bw.Write(chunkType);
        bw.Write(flags);
    }

    private static void WriteHeaderAndCoreSections(BinaryWriter bw, CompiledScene scene)
    {
        // 1. Header JSON
        var bbox = scene.WorldBBoxCad.IsValid
            ? new double[]
            {
                scene.WorldBBoxCad.MinX, scene.WorldBBoxCad.MinY, scene.WorldBBoxCad.MinZ,
                scene.WorldBBoxCad.MaxX, scene.WorldBBoxCad.MaxY, scene.WorldBBoxCad.MaxZ
            }
            : new double[6];

        var header = new P3dwHeaderDto
        {
            modelTitle = scene.ModelTitle,
            sourceUnit = CoordinateConverter.GetUnitShortName(scene.SourceUnit),
            metersPerUnit = scene.MetersPerUnit,
            cylinderSegments = scene.CylinderSegments,
            worldOriginCad = new double[] { scene.WorldOriginCad.X, scene.WorldOriginCad.Y, scene.WorldOriginCad.Z },
            worldBBoxCad = bbox,
            totalComponents = scene.Components.Count,
            totalPipes = scene.Pipes.Count,
            totalPrototypes = scene.Prototypes.Count,
            totalInstances = scene.Instances.Count,
            totalBatches = scene.Batches.Count,
            totalInsulPrototypes = scene.InsulationPrototypes.Count,
            totalInsulInstances = scene.InsulationInstances.Count,
            totalInsulBatches = scene.InsulationBatches.Count,
            totalTriangles = scene.TotalTriangles,
            exportId = string.IsNullOrWhiteSpace(scene.ExportId) ? Guid.NewGuid().ToString("N") : scene.ExportId,
            exportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            sourceLink = scene.SourceLink
        };

        byte[] headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, HeaderJsonOptions);
        bw.Write((uint)headerBytes.Length);
        bw.Write(headerBytes);

        // 2. Build Interned String Table + Columnar Metadata arrays
        var stringList = new List<string> { string.Empty };
        var stringToIdx = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            [string.Empty] = 0
        };

        uint Intern(string? val)
        {
            if (string.IsNullOrEmpty(val)) return 0;
            if (stringToIdx.TryGetValue(val, out uint idx)) return idx;
            idx = (uint)stringList.Count;
            stringList.Add(val);
            stringToIdx[val] = idx;
            return idx;
        }

        int n = scene.Components.Count;
        uint[] srcIdx = new uint[n];
        uint[] catIdx = new uint[n];
        uint[] lineIdx = new uint[n];
        uint[] sizeIdx = new uint[n];
        uint[] specIdx = new uint[n];
        uint[] srvIdx = new uint[n];
        uint[] typeIdx = new uint[n];
        uint[] tagIdx = new uint[n];
        uint[] layerIdx = new uint[n];
        uint[] propStart = new uint[n];
        ushort[] propCount = new ushort[n];
        var propPairs = new List<uint>(n * 8);

        for (int i = 0; i < n; i++)
        {
            var c = scene.Components[i];
            srcIdx[i] = Intern(c.SourceModel);
            catIdx[i] = Intern(c.Category);
            lineIdx[i] = Intern(c.LineNumber);
            sizeIdx[i] = Intern(c.Size);
            specIdx[i] = Intern(c.Spec);
            srvIdx[i] = Intern(c.Service);
            typeIdx[i] = Intern(c.PartType);
            tagIdx[i] = Intern(c.Tag);
            layerIdx[i] = Intern(c.Layer);

            propStart[i] = (uint)(propPairs.Count / 2);
            int pCnt = 0;
            foreach (var kv in c.Properties)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                    continue;
                if (pCnt >= ushort.MaxValue) break;
                propPairs.Add(Intern(kv.Key));
                propPairs.Add(Intern(kv.Value));
                pCnt++;
            }
            propCount[i] = (ushort)pCnt;
        }

        // Write StringTable
        byte[][] utf8Strings = new byte[stringList.Count][];
        uint totalUtf8Bytes = 0;
        for (int i = 0; i < stringList.Count; i++)
        {
            utf8Strings[i] = Encoding.UTF8.GetBytes(stringList[i]);
            totalUtf8Bytes += (uint)utf8Strings[i].Length;
        }

        bw.Write((uint)stringList.Count);
        bw.Write(totalUtf8Bytes);
        for (int i = 0; i < utf8Strings.Length; i++)
        {
            bw.Write((uint)utf8Strings[i].Length);
        }
        for (int i = 0; i < utf8Strings.Length; i++)
        {
            if (utf8Strings[i].Length > 0)
                bw.Write(utf8Strings[i]);
        }

        // 3. Write Columnar ComponentMetadata
        bw.Write((uint)n);
        for (int i = 0; i < n; i++) bw.Write(scene.Components[i].CompId);
        WriteUIntArray(bw, srcIdx);
        WriteUIntArray(bw, catIdx);
        WriteUIntArray(bw, lineIdx);
        WriteUIntArray(bw, sizeIdx);
        WriteUIntArray(bw, specIdx);
        WriteUIntArray(bw, srvIdx);
        WriteUIntArray(bw, typeIdx);
        WriteUIntArray(bw, tagIdx);
        WriteUIntArray(bw, layerIdx);

        for (int i = 0; i < n; i++) bw.Write(scene.Components[i].ColorRgb);

        for (int i = 0; i < n; i++)
        {
            float[] b = scene.Components[i].WebGlBBoxMeters;
            for (int k = 0; k < 6; k++)
                bw.Write(k < b.Length ? b[k] : 0f);
        }

        for (int i = 0; i < n; i++)
        {
            var c = scene.Components[i];
            bw.Write((float)c.CopElevation);
            bw.Write((float)c.BopElevation);
            bw.Write((float)c.TopElevation);
            bw.Write((float)c.PipeLength);
        }

        WriteUIntArray(bw, propStart);
        for (int i = 0; i < n; i++) bw.Write(propCount[i]);

        bw.Write((uint)(propPairs.Count / 2));
        for (int i = 0; i < propPairs.Count; i++) bw.Write(propPairs[i]);

        // 4. Write PipeStream
        bw.Write((uint)scene.Pipes.Count);
        foreach (var p in scene.Pipes)
        {
            bw.Write(p.CompId);
            bw.Write(p.StartGl.X);
            bw.Write(p.StartGl.Y);
            bw.Write(p.StartGl.Z);
            bw.Write(p.EndGl.X);
            bw.Write(p.EndGl.Y);
            bw.Write(p.EndGl.Z);
            bw.Write(p.OuterRadiusMeters);
            bw.Write(p.InsulationRadiusMeters);
        }

        // 5. Write PrototypeStream
        WritePrototypesSection(bw, scene.Prototypes);
    }

    private static void WritePrototypesSection(BinaryWriter bw, List<CompiledPrototype> prototypes)
    {
        bw.Write((uint)prototypes.Count);
        foreach (var proto in prototypes)
        {
            bw.Write(proto.ProtoId);
            bw.Write(proto.VertexCount);
            bw.Write(proto.Indices.Length);
            foreach (float f in proto.Positions) bw.Write(f);
            foreach (sbyte sb in proto.OctNormals) bw.Write(sb);
            foreach (int idx in proto.Indices) bw.Write(idx);
        }
    }

    private static void WriteInstancesSection(BinaryWriter bw, List<CompiledInstance> instances, int start, int count)
    {
        bw.Write((uint)count);
        for (int i = 0; i < count; i++)
        {
            var inst = instances[start + i];
            bw.Write(inst.ProtoId);
            bw.Write(inst.CompId);
            var m = inst.TransformGl;
            bw.Write(m.M00); bw.Write(m.M01); bw.Write(m.M02); bw.Write(m.Tx);
            bw.Write(m.M10); bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.Ty);
            bw.Write(m.M20); bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.Tz);
        }
    }

    private static void WriteBatchesSection(BinaryWriter bw, List<CompiledBatch> batches, int start, int count)
    {
        bw.Write((uint)count);
        for (int i = 0; i < count; i++)
        {
            var batch = batches[start + i];
            bw.Write(batch.BatchId);
            bw.Write(batch.VertexCount);
            bw.Write(batch.Indices.Length);
            foreach (float f in batch.Positions) bw.Write(f);
            foreach (sbyte sb in batch.OctNormals) bw.Write(sb);
            foreach (uint cid in batch.VertexCompIds) bw.Write(cid);
            foreach (uint idx in batch.Indices) bw.Write(idx);
        }
    }

    private static void WriteUIntArray(BinaryWriter bw, uint[] arr)
    {
        for (int i = 0; i < arr.Length; i++) bw.Write(arr[i]);
    }

    public static byte[] CompressGZip(byte[] raw)
    {
        using var outMs = new MemoryStream();
        using (var gz = new GZipStream(outMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(raw, 0, raw.Length);
        }
        return outMs.ToArray();
    }

    public static byte[] DecompressGZip(byte[] compressed)
    {
        using var inMs = new MemoryStream(compressed);
        using var gz = new GZipStream(inMs, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        gz.CopyTo(outMs);
        return outMs.ToArray();
    }

    /// <summary>
    /// Reads back the P3DW v1 Header and basic counts from a GZip-compressed chunk (used by tests & validation).
    /// </summary>
    public static (byte ChunkType, P3dwHeaderDto? Header, int StringCount, int CompCount, int PipeCount, int ProtoCount, int InstCount, int BatchCount)
        InspectChunk(byte[] gzipChunk)
    {
        var ext = InspectChunkExtended(gzipChunk);
        return (ext.ChunkType, ext.Header, ext.StringCount, ext.CompCount, ext.PipeCount, ext.ProtoCount, ext.InstCount, ext.BatchCount);
    }

    /// <summary>
    /// Full inspection including optional trailing fitting/bend insulation mesh sections.
    /// </summary>
    public static (
        byte ChunkType,
        byte Flags,
        P3dwHeaderDto? Header,
        int StringCount,
        int CompCount,
        int PipeCount,
        int ProtoCount,
        int InstCount,
        int BatchCount,
        int InsulProtoCount,
        int InsulInstCount,
        int InsulBatchCount)
        InspectChunkExtended(byte[] gzipChunk)
    {
        byte[] raw = DecompressGZip(gzipChunk);
        using var ms = new MemoryStream(raw);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        byte m0 = br.ReadByte(), m1 = br.ReadByte(), m2 = br.ReadByte(), m3 = br.ReadByte();
        if (m0 != 'P' || m1 != '3' || m2 != 'D' || m3 != 'W')
            throw new InvalidDataException("Invalid P3DW magic bytes.");

        ushort version = br.ReadUInt16();
        if (version != 1)
            throw new InvalidDataException($"Unsupported P3DW version {version}.");

        byte chunkType = br.ReadByte();
        byte flags = br.ReadByte();

        P3dwHeaderDto? header = null;
        int strCount = 0, compCount = 0, pipeCount = 0, protoCount = 0;

        if (chunkType == ChunkTypeFull || chunkType == ChunkTypeHeaderAndCore)
        {
            uint jsonLen = br.ReadUInt32();
            byte[] jsonBytes = br.ReadBytes((int)jsonLen);
            header = JsonSerializer.Deserialize<P3dwHeaderDto>(jsonBytes, HeaderJsonOptions);

            strCount = (int)br.ReadUInt32();
            uint totalUtf8 = br.ReadUInt32();
            ms.Seek(strCount * 4L + totalUtf8, SeekOrigin.Current);

            compCount = (int)br.ReadUInt32();
            // Skip compId(4) + 9*strIdx(36) + color(4) + bbox(24) + engMetrics(16) + propStart(4) + propCount(2) = 90 bytes/comp
            ms.Seek(compCount * 90L, SeekOrigin.Current);
            uint totalPropPairs = br.ReadUInt32();
            ms.Seek(totalPropPairs * 8L, SeekOrigin.Current);

            pipeCount = (int)br.ReadUInt32();
            ms.Seek(pipeCount * 36L, SeekOrigin.Current);

            protoCount = SkipPrototypesSection(br, ms);
        }

        int instCount = (int)br.ReadUInt32();
        ms.Seek(instCount * 56L, SeekOrigin.Current);

        int batchCount = SkipBatchesSection(br, ms);

        int insulProtoCount = 0, insulInstCount = 0, insulBatchCount = 0;
        if ((flags & FlagHasInsulationMeshes) != 0 && ms.Position < ms.Length)
        {
            if (chunkType == ChunkTypeFull || chunkType == ChunkTypeHeaderAndCore)
            {
                insulProtoCount = SkipPrototypesSection(br, ms);
            }
            insulInstCount = (int)br.ReadUInt32();
            ms.Seek(insulInstCount * 56L, SeekOrigin.Current);
            insulBatchCount = SkipBatchesSection(br, ms);
        }

        return (chunkType, flags, header, strCount, compCount, pipeCount, protoCount, instCount, batchCount,
            insulProtoCount, insulInstCount, insulBatchCount);
    }

    private static int SkipPrototypesSection(BinaryReader br, MemoryStream ms)
    {
        int count = (int)br.ReadUInt32();
        for (int p = 0; p < count; p++)
        {
            _ = br.ReadInt32(); // protoId
            int vCnt = br.ReadInt32();
            int iCnt = br.ReadInt32();
            ms.Seek(vCnt * 12L + vCnt * 2L + iCnt * 4L, SeekOrigin.Current);
        }
        return count;
    }

    private static int SkipBatchesSection(BinaryReader br, MemoryStream ms)
    {
        int count = (int)br.ReadUInt32();
        for (int b = 0; b < count; b++)
        {
            _ = br.ReadInt32(); // batchId
            int vCnt = br.ReadInt32();
            int iCnt = br.ReadInt32();
            // pos(12) + oct(2) + vertexCompIds(4) = 18 bytes/vertex, plus indices(4)
            ms.Seek(vCnt * 18L + iCnt * 4L, SeekOrigin.Current);
        }
        return count;
    }
}
