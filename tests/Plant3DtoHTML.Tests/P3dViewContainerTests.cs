using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Xunit;

namespace Plant3DtoHTML.Tests;

public class P3dViewContainerTests
{
    private static RawSceneData CreateSampleScene(string title = "Unit 100 Piping", DrawingUnit unit = DrawingUnit.Millimeters)
    {
        double mpu = CoordinateConverter.GetMetersPerUnit(unit);
        var raw = new RawSceneData
        {
            ModelTitle = title,
            SourceUnit = unit,
            MetersPerUnit = mpu
        };

        for (int i = 1; i <= 4; i++)
        {
            raw.Components.Add(new ComponentRecord
            {
                CompId = i,
                Category = "Piping",
                LineNumber = $"100-P-{i:D2}",
                Size = "150",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = $"P-{i:D3}"
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = i,
                StartCad = new Vec3d(i * 1000.0, 0, 3000.0),
                EndCad = new Vec3d(i * 1000.0 + 2500.0, 0, 3000.0),
                OuterRadiusCad = 84.15,
                InsulationRadiusCad = 134.15
            });
        }

        return raw;
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"p3dview_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (byte Flags, int ManifestLen, long ReviewOffset, int ReviewLen, long GeomLen) ReadRawHeader(string path)
    {
        byte[] hdr = new byte[P3dViewContainer.HeaderSize];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.ReadExactly(hdr);
        }
        Assert.Equal((byte)'P', hdr[0]);
        Assert.Equal((byte)'3', hdr[1]);
        Assert.Equal((byte)'D', hdr[2]);
        Assert.Equal((byte)'V', hdr[3]);
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(4, 2)));
        Assert.Equal((byte)0, hdr[7]);

        return (
            hdr[6],
            BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4)),
            BinaryPrimitives.ReadInt64LittleEndian(hdr.AsSpan(12, 8)),
            BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(20, 4)),
            BinaryPrimitives.ReadInt64LittleEndian(hdr.AsSpan(24, 8)));
    }

    [Fact]
    public void PlainContainer_RoundTrip_PreservesHeaderChunksAppendedAndReview()
    {
        string tmpDir = CreateTempDir();
        try
        {
            string path = Path.Combine(tmpDir, "unit100_plain.p3dview");
            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Area A"), new ExportOptions()));
            byte[] chunk1 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Area A Cont"), new ExportOptions()));
            byte[] app0Bytes = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Area B"), new ExportOptions()));
            byte[] app1Bytes = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Area C"), new ExportOptions()));

            string reviewJson = """{"version":2,"updatedAt":1700000123456,"reviewPins":[{"id":"p1","title":"Check Valve"}],"viewpoints":[{"id":"v1","name":"North Rack"}]}""";

            var input = new P3dViewWriteInput
            {
                ExportId = "exp_plain_001",
                ModelTitle = "Unit 100 Plain",
                Unit = "mm",
                Chunks = new[] { chunk0, chunk1 },
                AppendedPackages = new[]
                {
                    new P3dViewAppendedPackage("Area B Piping", app0Bytes),
                    new P3dViewAppendedPackage("Area C Steel", app1Bytes)
                },
                ReviewJson = reviewJson,
                ReviewUpdatedAt = 1700000123456L,
                ReviewPinsCount = 1,
                ReviewViewpointsCount = 1,
                TotalComponents = 4,
                TotalTriangles = 256
            };

            P3dViewContainer.Write(path, input, password: null);

            // Verify raw 32-byte header layout
            var hdr = ReadRawHeader(path);
            long fileLen = new FileInfo(path).Length;
            Assert.Equal((byte)0x00, hdr.Flags);
            Assert.Equal(P3dViewContainer.HeaderSize + hdr.ManifestLen + hdr.GeomLen, hdr.ReviewOffset);
            Assert.Equal(fileLen, hdr.ReviewOffset + hdr.ReviewLen);

            // Verify fast manifest-only read
            P3dViewManifest manifest = P3dViewContainer.ReadManifest(path);
            Assert.Equal("exp_plain_001", manifest.ExportId);
            Assert.Equal("Unit 100 Plain", manifest.ModelTitle);
            Assert.Equal("mm", manifest.Unit);
            Assert.False(manifest.Encrypted);
            Assert.Equal(2, manifest.ChunkCount);
            Assert.Equal(2, manifest.AppendedCount);
            Assert.Equal(1700000123456L, manifest.ReviewUpdatedAt);
            Assert.Equal(1, manifest.ReviewPinsCount);
            Assert.Equal(1, manifest.ReviewViewpointsCount);
            Assert.Equal(4, manifest.TotalComponents);
            Assert.Equal(256, manifest.TotalTriangles);

            // Verify full open
            P3dViewOpenResult opened = P3dViewContainer.OpenFull(path);
            Assert.Equal("p3dview", opened.SourceFormat);
            Assert.Null(opened.DerivedKey);
            Assert.Null(opened.Salt);
            Assert.Equal(0, opened.Iterations);
            Assert.Equal(2, opened.Chunks.Count);
            Assert.Equal(chunk0, opened.Chunks[0]);
            Assert.Equal(chunk1, opened.Chunks[1]);
            Assert.Equal(2, opened.AppendedPackages.Count);
            Assert.Equal("Area B Piping", opened.AppendedPackages[0].Title);
            Assert.Equal(app0Bytes, opened.AppendedPackages[0].PayloadBytes);
            Assert.Equal("Area C Steel", opened.AppendedPackages[1].Title);
            Assert.Equal(app1Bytes, opened.AppendedPackages[1].PayloadBytes);
            Assert.Equal(reviewJson, opened.ReviewJson);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void EncryptedContainer_RoundTrip_UsesAes256Gcm_600kPbkdf2_AndUniqueNonces()
    {
        string tmpDir = CreateTempDir();
        try
        {
            const string password = "Plant3D#Secure!2026";
            string path = Path.Combine(tmpDir, "unit100_enc.p3dview");

            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Secure Unit"), new ExportOptions()));
            byte[] chunk1 = (byte[])chunk0.Clone(); // identical plaintext must still produce distinct nonces & ciphertexts
            byte[] appBytes = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Confidential Annex"), new ExportOptions()));
            string reviewJson = """{"version":2,"updatedAt":1700000999000,"reviewPins":[{"id":"p1","title":"SecretPinTitle-XYZ"}],"viewpoints":[]}""";

            var input = new P3dViewWriteInput
            {
                ExportId = "a1b2c3d4e5f60718293a4b5c6d7e8f90",
                ModelTitle = "Unit 100 Encrypted",
                Unit = "mm",
                Chunks = new[] { chunk0, chunk1 },
                AppendedPackages = new[] { new P3dViewAppendedPackage("Confidential-Area-B", appBytes) },
                ReviewJson = reviewJson,
                ReviewUpdatedAt = 1700000999000L,
                ReviewPinsCount = 1,
                ReviewViewpointsCount = 0
            };

            P3dViewContainer.Write(path, input, password);

            // Raw file inspection: flags, crypto header (16B salt + 600_000 iterations), no plaintext leakage, unique nonces
            byte[] rawFile = File.ReadAllBytes(path);
            var hdr = ReadRawHeader(path);
            Assert.Equal(P3dViewContainer.FlagEncrypted, hdr.Flags);
            int cryptoHeaderPos = P3dViewContainer.HeaderSize + hdr.ManifestLen;
            int iterations = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(cryptoHeaderPos + P3dViewContainer.SaltSize, 4));
            Assert.Equal(600_000, iterations);
            Assert.Equal(cryptoHeaderPos + P3dViewContainer.CryptoHeaderSize + hdr.GeomLen, hdr.ReviewOffset);
            Assert.Equal(rawFile.Length, hdr.ReviewOffset + hdr.ReviewLen);

            string rawLatin1 = Encoding.Latin1.GetString(rawFile);
            Assert.DoesNotContain("SecretPinTitle-XYZ", rawLatin1, StringComparison.Ordinal);
            Assert.DoesNotContain("Confidential-Area-B", rawLatin1, StringComparison.Ordinal);

            // Extract nonces of chunk 0, chunk 1, appended 0, and review block — all must be distinct
            int pos = cryptoHeaderPos + P3dViewContainer.CryptoHeaderSize;
            int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(pos, 4));
            pos += 4;
            Assert.Equal(2, chunkCount);

            int c0Len = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(pos, 4));
            pos += 4;
            byte[] nonceC0 = rawFile.AsSpan(pos, P3dViewContainer.NonceSize).ToArray();
            byte[] cipherC0 = rawFile.AsSpan(pos, c0Len).ToArray();
            pos += c0Len;

            int c1Len = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(pos, 4));
            pos += 4;
            byte[] nonceC1 = rawFile.AsSpan(pos, P3dViewContainer.NonceSize).ToArray();
            byte[] cipherC1 = rawFile.AsSpan(pos, c1Len).ToArray();
            pos += c1Len;

            int appCount = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(pos, 4));
            pos += 4;
            Assert.Equal(1, appCount);
            int appLen = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(pos, 4));
            pos += 4;
            byte[] nonceApp0 = rawFile.AsSpan(pos, P3dViewContainer.NonceSize).ToArray();
            pos += appLen;
            Assert.Equal(hdr.ReviewOffset, pos);

            byte[] nonceReview = rawFile.AsSpan((int)hdr.ReviewOffset, P3dViewContainer.NonceSize).ToArray();

            Assert.NotEqual(nonceC0, nonceC1);
            Assert.NotEqual(cipherC0, cipherC1);
            Assert.NotEqual(nonceC0, nonceApp0);
            Assert.NotEqual(nonceC0, nonceReview);
            Assert.NotEqual(nonceApp0, nonceReview);

            // Manifest can be read without password
            P3dViewManifest manifest = P3dViewContainer.ReadManifest(path);
            Assert.True(manifest.Encrypted);
            Assert.Equal("a1b2c3d4e5f60718293a4b5c6d7e8f90", manifest.ExportId);

            // Full open with correct password
            P3dViewOpenResult opened = P3dViewContainer.OpenFull(path, password);
            Assert.NotNull(opened.DerivedKey);
            Assert.Equal(P3dViewContainer.KeySize, opened.DerivedKey!.Length);
            Assert.NotNull(opened.Salt);
            Assert.Equal(P3dViewContainer.SaltSize, opened.Salt!.Length);
            Assert.Equal(600_000, opened.Iterations);
            Assert.Equal(chunk0, opened.Chunks[0]);
            Assert.Equal(chunk1, opened.Chunks[1]);
            Assert.Single(opened.AppendedPackages);
            Assert.Equal("Confidential-Area-B", opened.AppendedPackages[0].Title);
            Assert.Equal(appBytes, opened.AppendedPackages[0].PayloadBytes);
            Assert.Equal(reviewJson, opened.ReviewJson);

            // ZeroKey zeroes sensitive key material
            P3dViewContainer.ZeroKey(opened.DerivedKey);
            Assert.All(opened.DerivedKey, b => Assert.Equal(0, b));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void EncryptedContainer_WrongOrMissingPassword_ThrowsCryptographicException()
    {
        string tmpDir = CreateTempDir();
        try
        {
            string path = Path.Combine(tmpDir, "locked.p3dview");
            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene(), new ExportOptions()));
            P3dViewContainer.Write(path, new P3dViewWriteInput
            {
                ExportId = "exp_locked_001",
                Chunks = new[] { chunk0 },
                ReviewJson = """{"updatedAt":100}"""
            }, password: "CorrectPassword123!");

            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(path, null));
            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(path, ""));
            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(path, "WrongPassword123!"));

            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.ReadReviewOnly(path, derivedKey: null));
            byte[] wrongKey = new byte[P3dViewContainer.KeySize];
            RandomNumberGenerator.Fill(wrongKey);
            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.ReadReviewOnly(path, derivedKey: wrongKey));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void EncryptedContainer_ByteTamper_AadTamper_AndChunkSwap_FailGcmAuth()
    {
        string tmpDir = CreateTempDir();
        try
        {
            const string password = "TamperTestPassword!";
            string path = Path.Combine(tmpDir, "tamper_src.p3dview");
            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("C0"), new ExportOptions()));
            byte[] chunk1 = (byte[])chunk0.Clone(); // identical length so swapping preserves framing!
            byte[] app0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("A0"), new ExportOptions()));

            P3dViewContainer.Write(path, new P3dViewWriteInput
            {
                ExportId = "0123456789abcdef0123456789abcdef",
                ModelTitle = "Tamper Test",
                Chunks = new[] { chunk0, chunk1 },
                AppendedPackages = new[] { new P3dViewAppendedPackage("App0", app0) },
                ReviewJson = """{"updatedAt":42,"reviewPins":[]}"""
            }, password, out byte[]? key, out _);

            try
            {
                byte[] original = File.ReadAllBytes(path);
                var hdr = ReadRawHeader(path);
                int geomStart = P3dViewContainer.HeaderSize + hdr.ManifestLen + P3dViewContainer.CryptoHeaderSize;

                // Locate offsets of chunk0 block, chunk1 block, appended0 block, and review block
                int pos = geomStart + 4; // skip chunkCount
                int c0Len = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(pos, 4));
                int c0DataStart = pos + 4;
                pos = c0DataStart + c0Len;

                int c1Len = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(pos, 4));
                int c1DataStart = pos + 4;
                Assert.Equal(c0Len, c1Len);
                pos = c1DataStart + c1Len;

                pos += 4; // skip appendedCount
                int a0Len = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(pos, 4));
                int a0DataStart = pos + 4;

                // 1. Flip 1 bit in chunk0 ciphertext
                byte[] tamperedChunk = (byte[])original.Clone();
                tamperedChunk[c0DataStart + P3dViewContainer.NonceSize + P3dViewContainer.TagSize + 5] ^= 0x01;
                string p1 = Path.Combine(tmpDir, "t_chunk.p3dview");
                File.WriteAllBytes(p1, tamperedChunk);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p1, password));

                // 2. Flip 1 bit in chunk0 GCM tag
                byte[] tamperedTag = (byte[])original.Clone();
                tamperedTag[c0DataStart + P3dViewContainer.NonceSize + 3] ^= 0x80;
                string p2 = Path.Combine(tmpDir, "t_tag.p3dview");
                File.WriteAllBytes(p2, tamperedTag);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p2, password));

                // 3. Flip 1 bit in appended package ciphertext
                byte[] tamperedApp = (byte[])original.Clone();
                tamperedApp[a0DataStart + P3dViewContainer.NonceSize + P3dViewContainer.TagSize + 2] ^= 0x04;
                string p3 = Path.Combine(tmpDir, "t_app.p3dview");
                File.WriteAllBytes(p3, tamperedApp);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p3, password));

                // 4. Flip 1 bit in EOF review block ciphertext
                byte[] tamperedRev = (byte[])original.Clone();
                tamperedRev[hdr.ReviewOffset + P3dViewContainer.NonceSize + P3dViewContainer.TagSize + 1] ^= 0x10;
                string p4 = Path.Combine(tmpDir, "t_rev.p3dview");
                File.WriteAllBytes(p4, tamperedRev);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.ReadReviewOnly(p4, key));
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p4, password));

                // 5. Tamper exportId inside plaintext manifest JSON (same byte length!) -> AAD binding must reject
                byte[] tamperedAad = (byte[])original.Clone();
                string manifestText = Encoding.UTF8.GetString(tamperedAad, P3dViewContainer.HeaderSize, hdr.ManifestLen);
                string forgedManifest = manifestText.Replace("0123456789abcdef0123456789abcdef", "f123456789abcdef0123456789abcdef", StringComparison.Ordinal);
                Assert.Equal(manifestText.Length, forgedManifest.Length);
                byte[] forgedBytes = Encoding.UTF8.GetBytes(forgedManifest);
                Assert.Equal(hdr.ManifestLen, forgedBytes.Length);
                Buffer.BlockCopy(forgedBytes, 0, tamperedAad, P3dViewContainer.HeaderSize, hdr.ManifestLen);
                string p5 = Path.Combine(tmpDir, "t_aad.p3dview");
                File.WriteAllBytes(p5, tamperedAad);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.ReadReviewOnly(p5, key));
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p5, password));

                // 6. Swap chunk0 and chunk1 encrypted blocks (identical length) -> AAD index binding must reject
                byte[] swapped = (byte[])original.Clone();
                Buffer.BlockCopy(original, c1DataStart, swapped, c0DataStart, c0Len);
                Buffer.BlockCopy(original, c0DataStart, swapped, c1DataStart, c1Len);
                string p6 = Path.Combine(tmpDir, "t_swap.p3dview");
                File.WriteAllBytes(p6, swapped);
                Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(p6, password));
            }
            finally
            {
                P3dViewContainer.ZeroKey(key);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TailOnlyReadReviewOnly_AndUpdateReviewAtomic_PreservesGeometryBytes_AndFreshNonce(bool encrypted)
    {
        string tmpDir = CreateTempDir();
        try
        {
            string? password = encrypted ? "SyncReview#2026" : null;
            string path = Path.Combine(tmpDir, encrypted ? "sync_enc.p3dview" : "sync_plain.p3dview");

            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Sync Plant"), new ExportOptions()));
            byte[] app0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Sync Area 2"), new ExportOptions()));
            string initialReview = """{"version":2,"updatedAt":1700001000000,"reviewPins":[{"id":"p1","title":"Initial"}],"viewpoints":[]}""";

            P3dViewContainer.Write(path, new P3dViewWriteInput
            {
                ExportId = "exp_sync_test_01",
                ModelTitle = "Sync Plant",
                Unit = "mm",
                Chunks = new[] { chunk0 },
                AppendedPackages = new[] { new P3dViewAppendedPackage("Sync Area 2", app0) },
                ReviewJson = initialReview,
                ReviewUpdatedAt = 1700001000000L,
                ReviewPinsCount = 1,
                ReviewViewpointsCount = 0
            }, password, out byte[]? key, out _);

            try
            {
                // Capture exact initial geometry section bytes & initial review nonce
                byte[] beforeBytes = File.ReadAllBytes(path);
                var hdrBefore = ReadRawHeader(path);
                int geomStartBefore = P3dViewContainer.HeaderSize + hdrBefore.ManifestLen + (encrypted ? P3dViewContainer.CryptoHeaderSize : 0);
                byte[] geomBytesBefore = beforeBytes.AsSpan(geomStartBefore, (int)hdrBefore.GeomLen).ToArray();
                byte[]? reviewNonceBefore = encrypted
                    ? beforeBytes.AsSpan((int)hdrBefore.ReviewOffset, P3dViewContainer.NonceSize).ToArray()
                    : null;

                // Tail-only ReadReviewOnly
                P3dViewReviewReadResult rev1 = P3dViewContainer.ReadReviewOnly(path, key);
                Assert.Equal("exp_sync_test_01", rev1.ExportId);
                Assert.Equal(initialReview, rev1.ReviewJson);
                Assert.Equal(1700001000000L, rev1.ReviewUpdatedAt);
                Assert.Equal(1, rev1.ReviewPinsCount);
                Assert.Equal(0, rev1.ReviewViewpointsCount);

                // Shared-folder concurrent read check: ReadManifest & ReadReviewOnly succeed while another handle is open
                using (var teammateHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    P3dViewManifest sharedManifest = P3dViewContainer.ReadManifest(path);
                    Assert.Equal("exp_sync_test_01", sharedManifest.ExportId);
                    P3dViewReviewReadResult sharedRev = P3dViewContainer.ReadReviewOnly(path, key);
                    Assert.Equal(initialReview, sharedRev.ReviewJson);
                }

                // Atomic update preserving geometry bytes verbatim
                string updatedReview = """{"version":2,"updatedAt":1700002000000,"reviewPins":[{"id":"p1","title":"Initial"},{"id":"p2","title":"Clash at EL 3500"},{"id":"p3","title":"Check Nozzle"}],"viewpoints":[{"id":"v1","name":"ISO"},{"id":"v2","name":"Top"}]}""";

                P3dViewContainer.UpdateReviewAtomic(
                    path,
                    updatedReview,
                    reviewUpdatedAt: 1700002000000L,
                    reviewPinsCount: 3,
                    reviewViewpointsCount: 2,
                    appendedPackages: null,
                    derivedKey: key);

                // No lingering .tmp files
                Assert.Empty(Directory.GetFiles(tmpDir, "*.tmp"));

                // Tail-only read immediately sees new review
                P3dViewReviewReadResult rev2 = P3dViewContainer.ReadReviewOnly(path, key);
                Assert.Equal("exp_sync_test_01", rev2.ExportId);
                Assert.Equal(updatedReview, rev2.ReviewJson);
                Assert.Equal(1700002000000L, rev2.ReviewUpdatedAt);
                Assert.Equal(3, rev2.ReviewPinsCount);
                Assert.Equal(2, rev2.ReviewViewpointsCount);

                // Geometry section bytes MUST be bit-for-bit identical!
                byte[] afterBytes = File.ReadAllBytes(path);
                var hdrAfter = ReadRawHeader(path);
                Assert.Equal(hdrBefore.GeomLen, hdrAfter.GeomLen);
                int geomStartAfter = P3dViewContainer.HeaderSize + hdrAfter.ManifestLen + (encrypted ? P3dViewContainer.CryptoHeaderSize : 0);
                byte[] geomBytesAfter = afterBytes.AsSpan(geomStartAfter, (int)hdrAfter.GeomLen).ToArray();
                Assert.Equal(geomBytesBefore, geomBytesAfter);

                // Encrypted update MUST use a fresh random 12-byte GCM nonce!
                if (encrypted)
                {
                    byte[] reviewNonceAfter = afterBytes.AsSpan((int)hdrAfter.ReviewOffset, P3dViewContainer.NonceSize).ToArray();
                    Assert.NotEqual(reviewNonceBefore, reviewNonceAfter);

                    // Wrong key on UpdateReviewAtomic must fail WITHOUT modifying the file on disk!
                    byte[] wrongKey = new byte[P3dViewContainer.KeySize];
                    RandomNumberGenerator.Fill(wrongKey);
                    Assert.ThrowsAny<CryptographicException>(() =>
                        P3dViewContainer.UpdateReviewAtomic(path, """{"updatedAt":9999}""", 9999L, 0, 0, null, wrongKey));
                    Assert.Equal(afterBytes, File.ReadAllBytes(path));
                }

                // Full open after update returns intact chunks, appended packages, and updated review
                P3dViewOpenResult opened = P3dViewContainer.OpenFull(path, password);
                Assert.Single(opened.Chunks);
                Assert.Equal(chunk0, opened.Chunks[0]);
                Assert.Single(opened.AppendedPackages);
                Assert.Equal("Sync Area 2", opened.AppendedPackages[0].Title);
                Assert.Equal(app0, opened.AppendedPackages[0].PayloadBytes);
                Assert.Equal(updatedReview, opened.ReviewJson);
                P3dViewContainer.ZeroKey(opened.DerivedKey);
            }
            finally
            {
                P3dViewContainer.ZeroKey(key);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void UpdateReviewAtomic_WithNewAppendedPackages_PreservesPrimaryChunksAndEncryptsAppended()
    {
        string tmpDir = CreateTempDir();
        try
        {
            const string password = "AppendUpdate#2026";
            string path = Path.Combine(tmpDir, "append_enc.p3dview");

            byte[] chunk0 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Primary"), new ExportOptions()));
            byte[] app1 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Added Module 1"), new ExportOptions()));
            byte[] app2 = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(CreateSampleScene("Added Module 2"), new ExportOptions()));

            P3dViewContainer.Write(path, new P3dViewWriteInput
            {
                ExportId = "exp_append_enc_01",
                ModelTitle = "Primary Plant",
                Chunks = new[] { chunk0 },
                ReviewJson = "{}"
            }, password, out byte[]? key, out byte[]? salt);

            try
            {
                byte[] beforeBytes = File.ReadAllBytes(path);
                var hdrBefore = ReadRawHeader(path);
                int geomStartBefore = P3dViewContainer.HeaderSize + hdrBefore.ManifestLen + P3dViewContainer.CryptoHeaderSize;
                int c0BlockLen = BinaryPrimitives.ReadInt32LittleEndian(beforeBytes.AsSpan(geomStartBefore + 4, 4));
                byte[] primaryChunkSectionBefore = beforeBytes.AsSpan(geomStartBefore, 8 + c0BlockLen).ToArray();

                string newReview = """{"version":2,"updatedAt":1700005000000,"reviewPins":[],"viewpoints":[{"id":"v1","name":"Combined"}]}""";
                P3dViewContainer.UpdateReviewAtomic(
                    path,
                    newReview,
                    reviewUpdatedAt: 1700005000000L,
                    reviewPinsCount: 0,
                    reviewViewpointsCount: 1,
                    appendedPackages: new[]
                    {
                        new P3dViewAppendedPackage("Secret Module Alpha", app1),
                        new P3dViewAppendedPackage("Secret Module Beta", app2)
                    },
                    derivedKey: key);

                // Primary chunk raw encrypted bytes must still be untouched
                byte[] afterBytes = File.ReadAllBytes(path);
                var hdrAfter = ReadRawHeader(path);
                int geomStartAfter = P3dViewContainer.HeaderSize + hdrAfter.ManifestLen + P3dViewContainer.CryptoHeaderSize;
                byte[] primaryChunkSectionAfter = afterBytes.AsSpan(geomStartAfter, 8 + c0BlockLen).ToArray();
                Assert.Equal(primaryChunkSectionBefore, primaryChunkSectionAfter);

                // Appended titles must not leak in plaintext
                string rawText = Encoding.Latin1.GetString(afterBytes);
                Assert.DoesNotContain("Secret Module Alpha", rawText, StringComparison.Ordinal);
                Assert.DoesNotContain("Secret Module Beta", rawText, StringComparison.Ordinal);

                // OpenFull verifies both appended packages and updated manifest
                P3dViewOpenResult opened = P3dViewContainer.OpenFull(path, password);
                Assert.Equal(2, opened.Manifest.AppendedCount);
                Assert.Equal(2, opened.AppendedPackages.Count);
                Assert.Equal("Secret Module Alpha", opened.AppendedPackages[0].Title);
                Assert.Equal(app1, opened.AppendedPackages[0].PayloadBytes);
                Assert.Equal("Secret Module Beta", opened.AppendedPackages[1].Title);
                Assert.Equal(app2, opened.AppendedPackages[1].PayloadBytes);
                Assert.Equal(newReview, opened.ReviewJson);

                // WriteWithDerivedKey round-trip (Save As preserving existing encryption without plaintext password)
                string copyPath = Path.Combine(tmpDir, "save_as_copy.p3dview");
                P3dViewContainer.WriteWithDerivedKey(copyPath, new P3dViewWriteInput
                {
                    ExportId = opened.Manifest.ExportId,
                    ModelTitle = opened.Manifest.ModelTitle,
                    Unit = opened.Manifest.Unit,
                    Chunks = opened.Chunks,
                    AppendedPackages = opened.AppendedPackages,
                    ReviewJson = opened.ReviewJson,
                    ReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt,
                    ReviewPinsCount = opened.Manifest.ReviewPinsCount,
                    ReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount
                }, key!, salt!);

                P3dViewOpenResult openedCopy = P3dViewContainer.OpenFull(copyPath, password);
                Assert.Equal(chunk0, openedCopy.Chunks[0]);
                Assert.Equal(2, openedCopy.AppendedPackages.Count);
                Assert.Equal(newReview, openedCopy.ReviewJson);
                P3dViewContainer.ZeroKey(opened.DerivedKey);
                P3dViewContainer.ZeroKey(openedCopy.DerivedKey);
            }
            finally
            {
                P3dViewContainer.ZeroKey(key);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void HtmlPackager_DesktopPackageMode_ProducesPlainAndEncryptedP3dView_AndNormalizesExtensions()
    {
        string tmpDir = CreateTempDir();
        try
        {
            RawSceneData raw = CreateSampleScene("Unit100.Rev2", DrawingUnit.Meters);

            // 1. Plain .p3dview preserving dots in filename
            var plainRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = Path.Combine(tmpDir, "Unit100.Rev2"),
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpDir, "Unit100.Rev2.p3dview"), plainRes.MainOutputPath);
            Assert.True(File.Exists(plainRes.MainOutputPath));
            Assert.True(plainRes.OutputBytes > 0);

            P3dViewOpenResult plainOpen = P3dViewContainer.OpenFull(plainRes.MainOutputPath);
            Assert.False(plainOpen.Manifest.Encrypted);
            Assert.Equal("m", plainOpen.Manifest.Unit);
            Assert.Equal("Unit100.Rev2", plainOpen.Manifest.ModelTitle);
            Assert.Equal(4, plainOpen.Manifest.TotalComponents);
            Assert.NotEmpty(plainOpen.Manifest.ExportId);
            var chunkInfo = P3dwSerializer.InspectChunk(plainOpen.Chunks[0]);
            Assert.NotNull(chunkInfo.Header);
            Assert.Equal(plainOpen.Manifest.ExportId, chunkInfo.Header!.exportId);

            // 2. Encrypted .p3dview replacing .html extension cleanly + fresh ExportId
            var encRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = Path.Combine(tmpDir, "Unit100.Rev2_Enc.html"),
                ModelTitle = "Unit100.Rev2",
                EncryptionPassword = "ExportPassword!2026"
            });
            Assert.Equal(Path.Combine(tmpDir, "Unit100.Rev2_Enc.p3dview"), encRes.MainOutputPath);
            P3dViewManifest encManifest = P3dViewContainer.ReadManifest(encRes.MainOutputPath);
            Assert.True(encManifest.Encrypted);
            Assert.NotEqual(plainOpen.Manifest.ExportId, encManifest.ExportId);
            Assert.ThrowsAny<CryptographicException>(() => P3dViewContainer.OpenFull(encRes.MainOutputPath, "BadPass"));

            P3dViewOpenResult encOpen = P3dViewContainer.OpenFull(encRes.MainOutputPath, "ExportPassword!2026");
            Assert.Single(encOpen.Chunks);
            P3dViewContainer.ZeroKey(encOpen.DerivedKey);

            // 3. Converting .p3dview path to .html and ChunkedFolder strips .p3dview cleanly
            var htmlFromP3dv = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = Path.Combine(tmpDir, "Unit100.Rev2.p3dview"),
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpDir, "Unit100.Rev2.html"), htmlFromP3dv.MainOutputPath);

            var chunkFromP3dv = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = Path.Combine(tmpDir, "Unit100.Rev2.p3dview"),
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpDir, "Unit100.Rev2_Viewer", "index.html"), chunkFromP3dv.MainOutputPath);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void ExtractFromLegacyHtml_SupportsSingleHtml_ChunkedFolder_AppendedAndReview_AndBlocksPathTraversal()
    {
        string tmpDir = CreateTempDir();
        try
        {
            RawSceneData baseScene = CreateSampleScene("Legacy Base Unit");
            RawSceneData appendScene = CreateSampleScene("Legacy Annex");

            // 1. SingleHtml with appended .p3dweb and embedded review JSON
            string singleHtmlPath = Path.Combine(tmpDir, "legacy_single.html");
            HtmlPackager.Export(baseScene, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = singleHtmlPath,
                ModelTitle = "Legacy Base Unit"
            });

            string appendPkgPath = Path.Combine(tmpDir, "annex.p3dweb");
            HtmlPackager.Export(appendScene, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = appendPkgPath,
                ModelTitle = "Legacy Annex"
            });
            byte[] appendBytes = File.ReadAllBytes(appendPkgPath);

            // Inject saved appended package script + embedded review payload exactly as uiController.js saves them
            string html = File.ReadAllText(singleHtmlPath, Encoding.UTF8);
            string appObjJson = JsonSerializer.Serialize(new { title = "Legacy Annex", b64 = Convert.ToBase64String(appendBytes) });
            string appScript = $"<script class=\"p3d-appended-pkg\">window.__P3D_APPENDED_BOOT__ = window.__P3D_APPENDED_BOOT__ || []; window.__P3D_APPENDED_BOOT__.push({appObjJson});</script>";
            string reviewPayload = """{"version":2,"updatedAt":1700009876543,"reviewPins":[{"id":"p1","title":"Check \u003cValve\u003e"},{"id":"p2","title":"Flange"}],"viewpoints":[{"id":"v1","name":"West View"}]}""";
            html = html.Replace(
                "<script id=\"p3d-embedded-review-data\" type=\"application/json\">{}</script>",
                appScript + "\n<script id=\"p3d-embedded-review-data\" type=\"application/json\">" + reviewPayload + "</script>",
                StringComparison.Ordinal);
            File.WriteAllText(singleHtmlPath, html, Encoding.UTF8);

            P3dViewOpenResult singleRes = P3dViewContainer.ExtractFromLegacyHtml(singleHtmlPath);
            Assert.Equal("html-single", singleRes.SourceFormat);
            Assert.False(singleRes.Manifest.Encrypted);
            Assert.Equal("Legacy Base Unit", singleRes.Manifest.ModelTitle);
            Assert.NotEmpty(singleRes.Manifest.ExportId);
            Assert.Single(singleRes.Chunks);
            Assert.Single(singleRes.AppendedPackages);
            Assert.Equal("Legacy Annex", singleRes.AppendedPackages[0].Title);
            Assert.Equal(appendBytes, singleRes.AppendedPackages[0].PayloadBytes);
            Assert.Equal(1700009876543L, singleRes.Manifest.ReviewUpdatedAt);
            Assert.Equal(2, singleRes.Manifest.ReviewPinsCount);
            Assert.Equal(1, singleRes.Manifest.ReviewViewpointsCount);
            Assert.Equal(reviewPayload, singleRes.ReviewJson);

            // Verify Chunk 0 decodes cleanly via P3dwSerializer
            var singleInspected = P3dwSerializer.InspectChunk(singleRes.Chunks[0]);
            Assert.Equal(4, singleInspected.CompCount);

            // 2. ChunkedFolder extraction
            RawSceneData chunkedScene = CreateSampleScene("Legacy Chunked Unit");
            string chunkDir = Path.Combine(tmpDir, "LegacyChunked");
            var chunkExport = HtmlPackager.Export(chunkedScene, new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = chunkDir,
                ModelTitle = "Legacy Chunked Unit"
            });

            P3dViewOpenResult chunkedRes = P3dViewContainer.ExtractFromLegacyHtml(chunkExport.MainOutputPath);
            Assert.Equal("html-chunked", chunkedRes.SourceFormat);
            Assert.Equal("Legacy Chunked Unit", chunkedRes.Manifest.ModelTitle);
            Assert.NotEmpty(chunkedRes.Chunks);
            Assert.Equal(4, P3dwSerializer.InspectChunk(chunkedRes.Chunks[0]).CompCount);

            // 3. Path traversal attack in chunkFiles MUST be blocked
            string outsideFile = Path.Combine(tmpDir, "outside.js");
            File.WriteAllText(outsideFile, "window.__P3D_RECEIVE_CHUNK__(0, \"AAAA\");", Encoding.UTF8);
            string evilDir = Path.Combine(tmpDir, "EvilChunked");
            Directory.CreateDirectory(evilDir);
            string evilHtmlPath = Path.Combine(evilDir, "index.html");
            File.WriteAllText(evilHtmlPath, """
                <!DOCTYPE html>
                <html><head><title>Evil</title></head><body>
                <script id="p3d-boot-manifest">
                window.__P3D_BOOT__ = {"mode":"chunked","exportId":"evil","modelTitle":"Evil","totalChunks":1,"chunkFiles":["../outside.js"]};
                </script>
                </body></html>
                """, Encoding.UTF8);
            Assert.Throws<InvalidDataException>(() => P3dViewContainer.ExtractFromLegacyHtml(evilHtmlPath));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void OpenAreaPackage_ReadsValidP3dweb_AndRejectsInvalidData()
    {
        string tmpDir = CreateTempDir();
        try
        {
            string pkgPath = Path.Combine(tmpDir, "area_100.p3dweb");
            HtmlPackager.Export(CreateSampleScene("Area 100 Package", DrawingUnit.Centimeters), new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = pkgPath,
                ModelTitle = "Area 100 Package"
            });

            P3dViewOpenResult opened = P3dViewContainer.OpenAreaPackage(pkgPath);
            Assert.Equal("p3dweb", opened.SourceFormat);
            Assert.False(opened.Manifest.Encrypted);
            Assert.Equal("Area 100 Package", opened.Manifest.ModelTitle);
            Assert.Equal("cm", opened.Manifest.Unit);
            Assert.Single(opened.Chunks);
            Assert.Empty(opened.AppendedPackages);
            Assert.Equal("{}", opened.ReviewJson);
            Assert.Equal(4, opened.Manifest.TotalComponents);

            // Invalid payload fails cleanly
            string badPath = Path.Combine(tmpDir, "corrupt.p3dweb");
            File.WriteAllBytes(badPath, Encoding.UTF8.GetBytes("NOT A GZIP OR P3DW FILE"));
            Assert.Throws<InvalidDataException>(() => P3dViewContainer.OpenAreaPackage(badPath));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }
}
