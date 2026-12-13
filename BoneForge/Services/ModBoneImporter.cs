using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using BoneForge.Models;
using Newtonsoft.Json.Linq;

namespace BoneForge.Services;

public sealed record BodyModAssetPayload(
    string ModTag,
    string? RawSkinTexSourceName,
    byte[]? RawSkinTexBytes,
    Dictionary<string, string> ExtractedFilePathsByGamePath,
    Dictionary<string, byte[]> SectionMdlBytes,
    Dictionary<string, byte[]>? EquipmentMdlBytes = null);

public sealed record ModImportResult(
    bool Success,
    string SourceLabel,
    string Summary,
    List<BoneInjectionRule> ImportedRules,
    BodyModAssetPayload? AssetPayload = null);

/// <summary>
/// Imports bone definitions and body mod assets (skin textures, materials, body section .mdls) directly from:
/// - Built-in body mod packs (Bibo+, YAS, IVCS2, TBSE, Gen3)
/// - FFXIV binary .sklb files (extracting Havok ASCII bone names & parent linkage)
/// - Penumbra modpacks (.pmp / .ttmp2 / .zip) containing .sklb, .tex, .mtrl, .mdl, and JSON profiles
/// - CustomizePlus / Ktisis / Anamnesis / BoneForge JSON files
/// </summary>
public sealed partial class ModBoneImporter
{
    [GeneratedRegex(@"^(j_|iv_|n_|mh_|oh_|e\d{4}_)[a-zA-Z0-9_]{2,48}$", RegexOptions.Compiled)]
    private static partial Regex BoneNameRegex();

    [GeneratedRegex(@"chara/[^\s\""]+?\.(?:tex|mdl|mtrl|sklb|skp)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GameAssetPathRegex();

    public ModImportResult ImportFromModPack(string packId, IEnumerable<string>? categoryFilter = null)
    {
        var pack = BodyModPacks.ModPacks.FirstOrDefault(p =>
            string.Equals(p.Id, packId, StringComparison.OrdinalIgnoreCase));

        if (pack is null)
            return new ModImportResult(false, packId, $"Unknown body mod pack '{packId}'.", []);

        var filterSet = categoryFilter?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rules = pack.Bones
            .Where(b => filterSet is null || filterSet.Count == 0 || filterSet.Contains(b.Category))
            .Select(b => b.Clone())
            .ToList();

        var payload = new BodyModAssetPayload(
            pack.Name,
            $"{pack.Name} Skin",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));

        return new ModImportResult(true, pack.Name, $"Imported {rules.Count} bones from {pack.Name}.", rules, payload);
    }

    public ModImportResult ImportFromFile(string filePath)
    {
        if (!File.Exists(filePath))
            return new ModImportResult(false, filePath, "File not found.", []);

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        try
        {
            return ext switch
            {
                ".json" => ImportFromJson(File.ReadAllText(filePath), Path.GetFileName(filePath)),
                ".sklb" => ImportFromSklbBytes(File.ReadAllBytes(filePath), Path.GetFileName(filePath)),
                ".mdl" => ImportFromSingleMdlFile(filePath),
                ".tex" => ImportFromSingleTexFile(filePath),
                ".pmp" or ".ttmp2" or ".zip" => ImportFromArchive(filePath),
                _ => ImportFromPlainTextBoneList(File.ReadAllText(filePath), Path.GetFileName(filePath)),
            };
        }
        catch (Exception ex)
        {
            return new ModImportResult(false, Path.GetFileName(filePath), $"Import failed: {ex.Message}", []);
        }
    }

    private ModImportResult ImportFromSingleMdlFile(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        var fileName = Path.GetFileName(filePath);
        var lower = fileName.ToLowerInvariant();
        var sectionMdlBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var equipmentMdlBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        ClassifyAndStoreMdl(filePath.Replace('\\', '/'), fileName, bytes, null, sectionMdlBytes, equipmentMdlBytes);

        // Index sibling .mtrl / .tex files next to the imported .mdl without walking massive parent folders
        var extractedDiskPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            var scanDirs = new List<string> { dir };
            var parentDir = Directory.GetParent(dir)?.FullName;
            if (!string.IsNullOrEmpty(parentDir))
            {
                foreach (var sub in new[] { "material", "materials", "texture", "textures", "model", "models" })
                {
                    var candSub = Path.Combine(parentDir, sub);
                    if (Directory.Exists(candSub))
                        scanDirs.Add(candSub);
                }
            }

            foreach (var root in scanDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    foreach (var sibling in Directory.EnumerateFiles(root, "*.*", SearchOption.TopDirectoryOnly).Take(128))
                    {
                        var sExt = Path.GetExtension(sibling).ToLowerInvariant();
                        if (sExt is not (".tex" or ".mtrl" or ".mdl"))
                            continue;
                        var normSib = sibling.Replace('\\', '/');
                        if (InferFallbackGamePath(normSib, out var gp))
                            extractedDiskPaths.TryAdd(gp, sibling);
                        extractedDiskPaths.TryAdd($"basename::{Path.GetFileName(sibling).ToLowerInvariant()}", sibling);
                    }
                }
                catch
                {
                    // ignore permission errors when scanning sibling folders
                }
            }
        }

        var packId = InferModPackIdFromText(lower);
        var packRes = ImportFromModPack(packId);
        var rules = packRes.Success ? packRes.ImportedRules : [];

        var modTag = InferSourceModTag(rules.Select(r => r.BoneName), fileName);
        var payload = new BodyModAssetPayload(
            modTag,
            fileName,
            null,
            extractedDiskPaths,
            sectionMdlBytes,
            equipmentMdlBytes.Count > 0 ? equipmentMdlBytes : null);

        return new ModImportResult(true, fileName,
            $"Imported model '{fileName}' ({sectionMdlBytes.Count} body section(s), {equipmentMdlBytes.Count} top/gear model(s)) + {rules.Count} bones.",
            rules,
            payload);
    }

    private ModImportResult ImportFromSingleTexFile(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        var fileName = Path.GetFileName(filePath);
        var extractedDiskPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [$"basename::{fileName.ToLowerInvariant()}"] = filePath,
        };
        if (InferFallbackGamePath(filePath.Replace('\\', '/'), out var gp))
            extractedDiskPaths.TryAdd(gp, filePath);

        var packId = InferModPackIdFromText(fileName);
        var packRes = ImportFromModPack(packId);
        var rules = packRes.Success ? packRes.ImportedRules : [];
        var modTag = InferSourceModTag(rules.Select(r => r.BoneName), fileName);
        var payload = new BodyModAssetPayload(
            modTag,
            fileName,
            bytes,
            extractedDiskPaths,
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));

        return new ModImportResult(true, fileName,
            $"Imported skin texture '{fileName}' + {rules.Count} bones ({modTag}).",
            rules,
            payload);
    }

    public ModImportResult ImportFromArchive(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var collected = new Dictionary<string, BoneInjectionRule>(StringComparer.OrdinalIgnoreCase);

        // Track Penumbra relativeArchivePath -> target FFXIV gamePath mappings from default_mod.json / group_*.json
        var archiveToGamePaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // Check for TexTools .ttmp2 payload (TTMPL.mpl + TTMPD.mpd)
        ZipArchiveEntry? ttmplEntry = null;
        ZipArchiveEntry? ttmpdEntry = null;
        foreach (var entry in zip.Entries)
        {
            if (entry.Name.Equals("TTMPL.mpl", StringComparison.OrdinalIgnoreCase))
                ttmplEntry = entry;
            else if (entry.Name.Equals("TTMPD.mpd", StringComparison.OrdinalIgnoreCase))
                ttmpdEntry = entry;
        }

        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            var entryExt = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (entryExt == ".sklb")
            {
                using var ms = new MemoryStream();
                using var es = entry.Open();
                es.CopyTo(ms);
                var res = ImportFromSklbBytes(ms.ToArray(), entry.Name);
                if (res.Success)
                {
                    foreach (var r in res.ImportedRules)
                        collected.TryAdd(r.BoneName, r);
                }
            }
            else if (entryExt == ".json" && entry.Length is > 0 and < 12_000_000)
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                var json = sr.ReadToEnd();
                TryExtractPenumbraFileMappings(json, archiveToGamePaths);

                var res = ImportFromJson(json, entry.Name);
                if (res.Success && res.ImportedRules.Count > 0)
                {
                    foreach (var r in res.ImportedRules)
                        collected.TryAdd(r.BoneName, r);
                }
            }
        }

        // Stage extracted .tex, .mtrl, .mdl, and .sklb/.skp files cleanly for Penumbra IPC + Model Viewer skin replacement
        var extractedDiskPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sectionMdlBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var equipmentMdlBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[]? rawSkinTexBytes = null;
        string? rawSkinTexSource = null;
        var bestSkinScore = int.MinValue;

        var rawName = Path.GetFileNameWithoutExtension(archivePath);
        var safeBase = SanitizeDirName(rawName);
        if (safeBase.Length > 20) safeBase = safeBase[..20];
        var stagingRoot = Path.Combine(
            Path.GetTempPath(),
            "BoneForge",
            "LiveBodyMod",
            $"{safeBase}_{Guid.NewGuid():N}");
        var stagingCreated = false;

        void StageAssetFile(string virtualOrRelPath, string fileName, byte[] bytes, HashSet<string>? mappedGamePathsForEntry)
        {
            var normFull = NormalizeRelativeArchivePath(virtualOrRelPath);
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (ext is not (".tex" or ".mdl" or ".mtrl" or ".sklb" or ".skp") || bytes.Length == 0)
                return;

            if (!stagingCreated)
            {
                Directory.CreateDirectory(stagingRoot);
                stagingCreated = true;
            }
            var safeRel = normFull.Replace('/', Path.DirectorySeparatorChar);
            var destPath = Path.Combine(stagingRoot, safeRel);
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            File.WriteAllBytes(destPath, bytes);

            if (mappedGamePathsForEntry is not null)
            {
                foreach (var gp in mappedGamePathsForEntry)
                    extractedDiskPaths.TryAdd(gp, destPath);
            }
            if (InferFallbackGamePath(normFull, out var fallbackGp))
                extractedDiskPaths.TryAdd(fallbackGp, destPath);

            extractedDiskPaths.TryAdd(normFull, destPath);
            extractedDiskPaths.TryAdd($"basename::{Path.GetFileName(fileName).ToLowerInvariant()}", destPath);

            if (ext == ".mdl")
            {
                ClassifyAndStoreMdl(normFull, fileName, bytes, mappedGamePathsForEntry, sectionMdlBytes, equipmentMdlBytes);
            }
            else if (ext == ".tex")
            {
                var score = ScoreSkinTextureCandidate(normFull, mappedGamePathsForEntry);
                if (score >= 30 && score > bestSkinScore)
                {
                    bestSkinScore = score;
                    rawSkinTexBytes = bytes;
                    rawSkinTexSource = fileName;
                }
            }
            else if (ext == ".sklb")
            {
                var skelRes = ImportFromSklbBytes(bytes, fileName);
                if (skelRes.Success)
                {
                    foreach (var r in skelRes.ImportedRules)
                        collected.TryAdd(r.BoneName, r);
                }
            }
        }

        if (ttmplEntry is not null && ttmpdEntry is not null && ttmpdEntry.Length is > 0 and < 512_000_000)
        {
            ExtractTexToolsTtmp2(ttmplEntry, ttmpdEntry, StageAssetFile);
        }

        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.Length <= 0 || entry.Length > 64_000_000)
                continue;

            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is not (".tex" or ".mdl" or ".mtrl" or ".sklb" or ".skp"))
                continue;

            var normFull = NormalizeRelativeArchivePath(entry.FullName);
            byte[] bytes;
            using (var ms = new MemoryStream())
            using (var es = entry.Open())
            {
                es.CopyTo(ms);
                bytes = ms.ToArray();
            }

            var mappedGamePathsForEntry = archiveToGamePaths.TryGetValue(normFull, out var mappedGamePaths)
                ? mappedGamePaths
                : null;
            StageAssetFile(normFull, entry.Name, bytes, mappedGamePathsForEntry);
        }

        // If archive contains body mod textures/sections/models without explicit .sklb/C+ bone files, seed bones from matching kit
        if (collected.Count == 0 && (rawSkinTexBytes is not null || sectionMdlBytes.Count > 0 || equipmentMdlBytes.Count > 0 || extractedDiskPaths.Count > 0))
        {
            var packId = InferModPackIdFromText(Path.GetFileNameWithoutExtension(archivePath) + " " + (rawSkinTexSource ?? string.Empty));
            var packRes = ImportFromModPack(packId);
            if (packRes.Success)
            {
                foreach (var r in packRes.ImportedRules)
                    collected.TryAdd(r.BoneName, r);
            }
        }

        var list = collected.Values.ToList();
        if (list.Count == 0 && rawSkinTexBytes is null && sectionMdlBytes.Count == 0 && equipmentMdlBytes.Count == 0 && extractedDiskPaths.Count == 0)
        {
            return new ModImportResult(false, Path.GetFileName(archivePath),
                "No .sklb skeletons, CustomizePlus bone profiles, or body textures/models found in archive.", []);
        }

        var modTag = InferSourceModTag(list.Select(r => r.BoneName), Path.GetFileName(archivePath));
        var payload = new BodyModAssetPayload(
            modTag,
            rawSkinTexSource,
            rawSkinTexBytes,
            extractedDiskPaths,
            sectionMdlBytes,
            equipmentMdlBytes.Count > 0 ? equipmentMdlBytes : null);

        return new ModImportResult(true, Path.GetFileName(archivePath),
            $"Extracted {list.Count} bones, {sectionMdlBytes.Count} body sections, {equipmentMdlBytes.Count} top/gear models, and {extractedDiskPaths.Count} live mod files from {Path.GetFileName(archivePath)}.",
            list,
            payload);
    }

    private static string NormalizeRelativeArchivePath(string path)
    {
        var s = path.Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        return s.TrimStart('/');
    }

    private static void ExtractTexToolsTtmp2(
        ZipArchiveEntry ttmplEntry,
        ZipArchiveEntry ttmpdEntry,
        Action<string, string, byte[], HashSet<string>?> stageCallback)
    {
        try
        {
            string mplText;
            using (var sr = new StreamReader(ttmplEntry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                mplText = sr.ReadToEnd();

            var modEntries = new List<(string FullPath, long Offset, int Size)>();

            void CollectModObj(JToken? tok)
            {
                if (tok is not JObject obj) return;
                var fullPath = obj["FullPath"]?.ToString()?.Replace('\\', '/').TrimStart('/');
                var off = obj["ModOffset"]?.Value<long>() ?? -1;
                var sz = obj["ModSize"]?.Value<int>() ?? 0;
                if (!string.IsNullOrWhiteSpace(fullPath) && off >= 0 && sz > 24)
                    modEntries.Add((fullPath, off, sz));

                if (obj["SimpleModsList"] is JArray simple)
                {
                    foreach (var s in simple)
                        CollectModObj(s);
                }
                if (obj["ModPackPages"] is JArray pages)
                {
                    foreach (var page in pages)
                    {
                        if (page["ModGroups"] is not JArray groups) continue;
                        foreach (var grp in groups)
                        {
                            if (grp["OptionList"] is not JArray opts) continue;
                            foreach (var opt in opts)
                            {
                                if (opt["ModsJsons"] is not JArray mods) continue;
                                foreach (var m in mods)
                                    CollectModObj(m);
                            }
                        }
                    }
                }
            }

            // TTMPL.mpl can be either one root JSON document or NDJSON lines
            try
            {
                CollectModObj(JToken.Parse(mplText));
            }
            catch
            {
                foreach (var line in mplText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!line.StartsWith('{')) continue;
                    try { CollectModObj(JToken.Parse(line)); }
                    catch { /* skip malformed line */ }
                }
            }

            if (modEntries.Count == 0)
                return;

            using var mpdStream = new MemoryStream((int)Math.Min(ttmpdEntry.Length, int.MaxValue));
            using (var es = ttmpdEntry.Open())
                es.CopyTo(mpdStream);
            var mpd = mpdStream.ToArray();

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (fullPath, off, sz) in modEntries)
            {
                if (!seenPaths.Add(fullPath))
                    continue;
                if (off < 0 || off + 24 > mpd.Length)
                    continue;

                var available = (int)Math.Min(sz, mpd.Length - off);
                if (TryDecompressSqPackEntry(mpd.AsSpan((int)off, available), out var decoded))
                {
                    var fileName = Path.GetFileName(fullPath);
                    var map = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullPath };
                    stageCallback(fullPath, fileName, decoded, map);
                }
            }
        }
        catch
        {
            // Ignore malformed TexTools modpack safely
        }
    }

    private static bool TryDecompressSqPackEntry(ReadOnlySpan<byte> entry, out byte[] decoded)
    {
        decoded = [];
        if (entry.Length < 24)
            return false;

        var headerSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[0..4]);
        var fileType = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[4..8]);
        var rawFileSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[8..12]);
        if (headerSize < 24 || headerSize > entry.Length || rawFileSize <= 0 || rawFileSize > 128_000_000)
            return false;

        // Type 2: Standard binary (.mtrl, .sklb, etc.)
        if (fileType == 2)
        {
            var blockCount = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[20..24]);
            if (blockCount <= 0 || 24 + blockCount * 8 > headerSize)
                return false;

            using var outMs = new MemoryStream(rawFileSize);
            for (var i = 0; i < blockCount; i++)
            {
                var infoOff = 24 + i * 8;
                var relOff = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(infoOff, 4));
                var absOff = headerSize + relOff;
                if (absOff < headerSize || absOff + 16 > entry.Length)
                    break;
                AppendSqPackBlock(entry[absOff..], outMs);
            }
            decoded = outMs.ToArray();
            return decoded.Length > 0;
        }

        // Type 4: Texture (.tex): 24-byte entry header + mipCount * 20-byte mip infos; 80-byte .tex header at entry[headerSize..]
        if (fileType == 4)
        {
            var mipCount = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[20..24]);
            if (mipCount <= 0 || mipCount > 14 || 24 + mipCount * 20 > headerSize || headerSize + 80 > entry.Length)
                return false;

            var texHdr = entry.Slice(headerSize, 80).ToArray();
            using var outMs = new MemoryStream(rawFileSize);
            outMs.Write(texHdr, 0, 80);

            var dataStart = headerSize;
            var blockSizesStart = 24 + mipCount * 20;
            for (var m = 0; m < mipCount; m++)
            {
                var mipOff = 24 + m * 20;
                var compOffset = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(mipOff + 0, 4));
                var blkStart = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(mipOff + 12, 4));
                var blkCnt = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(mipOff + 16, 4));

                var surfaceOutOffset = (uint)outMs.Position;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(texHdr.AsSpan(0x1C + m * 4, 4), surfaceOutOffset);

                var curBlockPos = dataStart + compOffset;
                for (var b = 0; b < blkCnt; b++)
                {
                    if (curBlockPos + 16 > entry.Length)
                        break;
                    AppendSqPackBlock(entry[curBlockPos..], outMs);
                    var sizeIdx = blockSizesStart + (blkStart + b) * 2;
                    if (sizeIdx + 2 > headerSize)
                        break;
                    var blkStep = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(sizeIdx, 2));
                    if (blkStep == 0)
                        break;
                    curBlockPos += blkStep;
                }
            }

            decoded = outMs.ToArray();
            if (decoded.Length >= 80)
                Buffer.BlockCopy(texHdr, 0, decoded, 0, 80);
            return decoded.Length > 80;
        }

        // Type 3: Model (.mdl) — 208-byte Lumina ModelBlock header + uint16[] compressed block sizes
        if (fileType == 3 && headerSize >= 0xD0)
        {
            var version = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry[0x14..0x18]);
            var stackSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry[0x18..0x1C]);
            var runtimeSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry[0x1C..0x20]);
            var vertexDeclNum = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry[0xC8..0xCA]);
            var materialNum = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry[0xCA..0xCC]);

            var mdlHdr = new byte[68];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(0, 4), version);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(4, 4), stackSize);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(8, 4), runtimeSize);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(mdlHdr.AsSpan(12, 2), vertexDeclNum);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(mdlHdr.AsSpan(14, 2), materialNum);
            mdlHdr[64] = entry[0xCC];
            mdlHdr[65] = entry[0xCD];
            mdlHdr[66] = entry[0xCE];
            mdlHdr[67] = entry[0xCF];

            for (var lod = 0; lod < 3; lod++)
            {
                var vtxDataSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x20 + lod * 4, 4));
                var idxDataSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x38 + lod * 4, 4));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(40 + lod * 4, 4), vtxDataSize);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(52 + lod * 4, 4), idxDataSize);
            }

            using var outMs = new MemoryStream(rawFileSize + 68);
            outMs.Write(mdlHdr, 0, 68);

            for (var chunk = 0; chunk < 11; chunk++)
            {
                if (chunk is >= 2 and <= 4)
                {
                    var lod = chunk - 2;
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(16 + lod * 4, 4), (uint)outMs.Position);
                }
                else if (chunk is >= 8 and <= 10)
                {
                    var lod = chunk - 8;
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mdlHdr.AsSpan(28 + lod * 4, 4), (uint)outMs.Position);
                }

                var compChunkOff = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x70 + chunk * 4, 4));
                var blkStart = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(0x9C + chunk * 2, 2));
                var blkCnt = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(0xB2 + chunk * 2, 2));
                var curPos = headerSize + compChunkOff;
                for (var b = 0; b < blkCnt; b++)
                {
                    if (curPos < headerSize || curPos + 16 > entry.Length)
                        break;
                    AppendSqPackBlock(entry[curPos..], outMs);
                    var sizeIdx = 0xD0 + (blkStart + b) * 2;
                    if (sizeIdx + 2 > headerSize)
                        break;
                    var blkStep = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(sizeIdx, 2));
                    if (blkStep == 0)
                        break;
                    curPos += blkStep;
                }
            }

            decoded = outMs.ToArray();
            if (decoded.Length > 68)
                Buffer.BlockCopy(mdlHdr, 0, decoded, 0, 68);
            return decoded.Length > 68;
        }

        return false;
    }

    private static void AppendSqPackBlock(ReadOnlySpan<byte> block, MemoryStream output)
    {
        if (block.Length < 16)
            return;
        var blkHdrSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(block[0..4]);
        var compLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(block[8..12]);
        var rawLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(block[12..16]);
        if (blkHdrSize < 16 || rawLen <= 0 || rawLen > 1_048_576 || blkHdrSize >= block.Length)
            return;

        if (compLen == 32000)
        {
            var copyLen = Math.Min(rawLen, block.Length - blkHdrSize);
            output.Write(block.Slice(blkHdrSize, copyLen));
            return;
        }

        if (compLen <= 0 || blkHdrSize + compLen > block.Length)
            return;

        using var ms = new MemoryStream(block.Slice(blkHdrSize, compLen).ToArray());
        using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
        var buf = new byte[rawLen];
        var total = 0;
        while (total < rawLen)
        {
            var read = deflate.Read(buf, total, rawLen - total);
            if (read <= 0) break;
            total += read;
        }
        if (total > 0)
            output.Write(buf, 0, total);
    }

    private static void ClassifyAndStoreMdl(
        string normFull,
        string entryName,
        byte[] bytes,
        HashSet<string>? mappedGamePathsForEntry,
        Dictionary<string, byte[]> sectionMdlBytes,
        Dictionary<string, byte[]> equipmentMdlBytes)
    {
        var lowerName = entryName.ToLowerInvariant();
        var lowerFull = normFull.ToLowerInvariant();
        var combinedHint = mappedGamePathsForEntry is { Count: > 0 }
            ? $"{lowerFull} {string.Join(" ", mappedGamePathsForEntry).ToLowerInvariant()}"
            : lowerFull;

        var isEquipOrPartPath =
            combinedHint.Contains("/equipment/", StringComparison.Ordinal) ||
            combinedHint.Contains("/accessory/", StringComparison.Ordinal) ||
            combinedHint.Contains("/face/", StringComparison.Ordinal) ||
            combinedHint.Contains("/hair/", StringComparison.Ordinal) ||
            combinedHint.Contains("/weapon/", StringComparison.Ordinal) ||
            Regex.IsMatch(lowerName, @"(?:_fac|_hir|_met|_ear|_nek|_wrs|_rir|_ril)\.mdl$") ||
            Regex.IsMatch(lowerName, @"e\d{4}_(top|glv|dwn|sho|met)\.mdl");

        var isExplicitBodyPath =
            combinedHint.Contains("/obj/body/", StringComparison.Ordinal) ||
            Regex.IsMatch(lowerName, @"b\d{4}(?:_(top|glv|dwn|sho))?\.mdl") ||
            lowerName.Contains("bibo", StringComparison.Ordinal) ||
            lowerName.Contains("gen3", StringComparison.Ordinal) ||
            lowerName.Contains("yas", StringComparison.Ordinal) ||
            lowerName.Contains("tbse", StringComparison.Ordinal) ||
            lowerName.Contains("body", StringComparison.Ordinal);

        if (isEquipOrPartPath && !isExplicitBodyPath)
        {
            var keyPath = mappedGamePathsForEntry?.FirstOrDefault(p => p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                          ?? normFull;
            if (!equipmentMdlBytes.TryAdd(keyPath, bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
            return;
        }

        // Body mod meshes (often marked "Top" / _top.mdl / Top/model.mdl)
        if (lowerName.Contains("_top.mdl", StringComparison.Ordinal) ||
            lowerName == "top.mdl" ||
            combinedHint.Contains("/top/", StringComparison.Ordinal))
        {
            if (!sectionMdlBytes.TryAdd("top", bytes))
            {
                var keyPath = mappedGamePathsForEntry?.FirstOrDefault(p => p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                              ?? normFull;
                if (!equipmentMdlBytes.TryAdd(keyPath, bytes))
                    equipmentMdlBytes.TryAdd(normFull, bytes);
            }
        }
        else if (lowerName.Contains("_glv.mdl", StringComparison.Ordinal))
        {
            if (!sectionMdlBytes.TryAdd("glv", bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
        }
        else if (lowerName.Contains("_dwn.mdl", StringComparison.Ordinal))
        {
            if (!sectionMdlBytes.TryAdd("dwn", bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
        }
        else if (lowerName.Contains("_sho.mdl", StringComparison.Ordinal))
        {
            if (!sectionMdlBytes.TryAdd("sho", bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
        }
        else if (isExplicitBodyPath)
        {
            if (!sectionMdlBytes.TryAdd("body", bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
        }
        else
        {
            var keyPath = mappedGamePathsForEntry?.FirstOrDefault(p => p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                          ?? normFull;
            if (!equipmentMdlBytes.TryAdd(keyPath, bytes))
                equipmentMdlBytes.TryAdd(normFull, bytes);
        }
    }

    private static string InferModPackIdFromText(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.Contains("yas")) return "yas_skeleton";
        if (lower.Contains("ivcs")) return "ivcs2";
        if (lower.Contains("tbse")) return "tbse";
        if (lower.Contains("gen3")) return "gen3";
        return "bibo_plus";
    }

    private static string SanitizeDirName(string s)
    {
        var chars = s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var cleaned = new string(chars).Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "bodymod" : cleaned;
    }

    private static int ScoreSkinTextureCandidate(string archiveRelPath, HashSet<string>? mappedGamePaths)
    {
        var lower = archiveRelPath.ToLowerInvariant();
        var joinedGame = mappedGamePaths is { Count: > 0 } ? string.Join(" ", mappedGamePaths).ToLowerInvariant() : string.Empty;
        var combined = $"{lower} {joinedGame}";

        if (combined.EndsWith("_n.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_norm.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_m.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_mask.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_s.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_spec.tex", StringComparison.Ordinal) ||
            combined.EndsWith("_id.tex", StringComparison.Ordinal))
            return -1000;

        // Never treat gear, clothing, weapons, hair, faces, or accessories as body skin
        if (combined.Contains("/equipment/", StringComparison.Ordinal) ||
            combined.Contains("/accessory/", StringComparison.Ordinal) ||
            combined.Contains("/weapon/", StringComparison.Ordinal) ||
            combined.Contains("_top", StringComparison.Ordinal) ||
            combined.Contains("_glv", StringComparison.Ordinal) ||
            combined.Contains("_dwn", StringComparison.Ordinal) ||
            combined.Contains("_sho", StringComparison.Ordinal) ||
            combined.Contains("_met", StringComparison.Ordinal) ||
            combined.Contains("_ear", StringComparison.Ordinal) ||
            combined.Contains("_nek", StringComparison.Ordinal) ||
            combined.Contains("_wrs", StringComparison.Ordinal) ||
            combined.Contains("dress", StringComparison.Ordinal) ||
            combined.Contains("cloth", StringComparison.Ordinal) ||
            combined.Contains("fac", StringComparison.Ordinal) ||
            combined.Contains("hir", StringComparison.Ordinal) ||
            combined.Contains("hair", StringComparison.Ordinal) ||
            combined.Contains("eye", StringComparison.Ordinal) ||
            combined.Contains("iri", StringComparison.Ordinal) ||
            combined.Contains("etc", StringComparison.Ordinal))
            return -500;

        var score = 0;
        if (combined.Contains("obj/body/", StringComparison.Ordinal) || combined.Contains("b0001", StringComparison.Ordinal))
            score += 60;
        if (combined.Contains("bibo", StringComparison.Ordinal) || combined.Contains("gen3", StringComparison.Ordinal) ||
            combined.Contains("tbse", StringComparison.Ordinal) || combined.Contains("yas", StringComparison.Ordinal) ||
            combined.Contains("skin", StringComparison.Ordinal) || combined.Contains("body", StringComparison.Ordinal))
            score += 40;
        if (combined.EndsWith("_d.tex", StringComparison.Ordinal) || combined.EndsWith("_base.tex", StringComparison.Ordinal) || combined.EndsWith("_diff.tex", StringComparison.Ordinal))
            score += 20;
        if (combined.Contains("c0201", StringComparison.Ordinal) || combined.Contains("c0204", StringComparison.Ordinal) || combined.Contains("c0101", StringComparison.Ordinal))
            score += 10;
        return score;
    }

    private static bool InferFallbackGamePath(string archiveRelPath, out string gamePath)
    {
        gamePath = string.Empty;
        var norm = NormalizeRelativeArchivePath(archiveRelPath);
        var m = GameAssetPathRegex().Match(norm);
        if (m.Success)
        {
            gamePath = m.Value;
            return true;
        }
        return false;
    }

    private static void TryExtractPenumbraFileMappings(string jsonText, Dictionary<string, HashSet<string>> archiveToGamePaths)
    {
        try
        {
            var token = JToken.Parse(jsonText);
            void CollectFilesObj(JToken? filesTok)
            {
                if (filesTok is not JObject filesObj)
                    return;
                foreach (var prop in filesObj.Properties())
                {
                    var gamePath = NormalizeRelativeArchivePath(prop.Name);
                    var relArchive = prop.Value is not null ? NormalizeRelativeArchivePath(prop.Value.ToString()) : string.Empty;
                    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(relArchive))
                        continue;
                    if (!archiveToGamePaths.TryGetValue(relArchive, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        archiveToGamePaths[relArchive] = set;
                    }
                    set.Add(gamePath);
                }
            }

            void Walk(JToken node)
            {
                if (node is JObject obj)
                {
                    if (obj.TryGetValue("Files", StringComparison.OrdinalIgnoreCase, out var filesTok))
                        CollectFilesObj(filesTok);
                    foreach (var prop in obj.Properties())
                    {
                        if (!string.Equals(prop.Name, "Files", StringComparison.OrdinalIgnoreCase))
                            Walk(prop.Value);
                    }
                }
                else if (node is JArray arr)
                {
                    foreach (var item in arr)
                        Walk(item);
                }
            }

            Walk(token);
        }
        catch
        {
            // Not a Penumbra mod JSON; skip cleanly
        }
    }

    /// <summary>
    /// Scans FFXIV .sklb Havok packfile bytes for standard/IVCS/YAS/Bibo bone identifiers
    /// and assigns intelligent anatomical parent chains.
    /// </summary>
    public ModImportResult ImportFromSklbBytes(byte[] data, string label)
    {
        // .sklb wraps a Havok .hkx packfile starting at header offset (0x10..0x30).
        // Bone names are stored as null-terminated ASCII strings inside the Havok data section.
        var discoveredNames = ExtractAsciiBoneNames(data);
        if (discoveredNames.Count == 0)
            return new ModImportResult(false, label, "No recognizable FFXIV bone names found in .sklb.", []);

        var modTag = InferSourceModTag(discoveredNames, label);
        var rules = discoveredNames
            .Select(name => BuildInferredRule(name, modTag))
            .ToList();

        var payload = new BodyModAssetPayload(
            modTag,
            $"{label} Skeleton",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));

        return new ModImportResult(true, label,
            $"Parsed {rules.Count} bones from {label} ({modTag}).", rules, payload);
    }

    public ModImportResult ImportFromJson(string jsonText, string label)
    {
        var token = JToken.Parse(jsonText);
        var rules = new List<BoneInjectionRule>();

        // 1. BoneForge native rule array or ActorBoneProfile
        if (token["Rules"] is JArray rulesArray)
        {
            foreach (var item in rulesArray)
            {
                var boneName = item["BoneName"]?.ToString();
                if (string.IsNullOrWhiteSpace(boneName)) continue;
                var r = item.ToObject<BoneInjectionRule>();
                if (r is not null)
                {
                    r.Id = Guid.NewGuid();
                    rules.Add(r);
                }
            }
        }
        // 2. CustomizePlus Profile JSON ("Bones": { "j_mune_l": { "Scaling": ..., "Rotation": ..., "Translation": ... } })
        else if (token["Bones"] is JObject cplusBones)
        {
            foreach (var prop in cplusBones.Properties())
            {
                var r = BuildInferredRule(prop.Name, $"CustomizePlus ({label})");
                if (prop.Value is JObject val)
                {
                    r.LiveTranslation = ParseVec3(val["Translation"], Vector3.Zero);
                    r.LiveRotationDeg = ParseVec3(val["Rotation"], Vector3.Zero);
                    r.LiveScale = ParseVec3(val["Scaling"], Vector3.One);
                }
                rules.Add(r);
            }
        }
        // 3. Ktisis / Anamnesis pose JSON ("Bones": { ... } or top-level bone map)
        else if (token is JObject rootObj)
        {
            foreach (var prop in rootObj.Properties())
            {
                if (BoneNameRegex().IsMatch(prop.Name))
                    rules.Add(BuildInferredRule(prop.Name, $"Pose/JSON ({label})"));
            }
        }

        return rules.Count > 0
            ? new ModImportResult(true, label, $"Imported {rules.Count} bones from {label}.", rules)
            : new ModImportResult(false, label, "JSON did not contain recognizable BoneForge or CustomizePlus bone keys.", []);
    }

    public ModImportResult ImportFromPlainTextBoneList(string text, string label)
    {
        var names = text
            .Split(['\r', '\n', ',', ';', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => BoneNameRegex().IsMatch(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var modTag = InferSourceModTag(names, label);
        var rules = names.Select(n => BuildInferredRule(n, modTag)).ToList();

        return rules.Count > 0
            ? new ModImportResult(true, label, $"Parsed {rules.Count} bone names from {label}.", rules)
            : new ModImportResult(false, label, "No valid FFXIV bone identifiers found.", []);
    }

    private static List<string> ExtractAsciiBoneNames(byte[] data)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder(64);

        foreach (var b in data)
        {
            if (b is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x61 and <= 0x7A or (byte)'_')
            {
                sb.Append((char)b);
            }
            else
            {
                if (sb.Length >= 4)
                {
                    var candidate = sb.ToString();
                    if (BoneNameRegex().IsMatch(candidate))
                        results.Add(candidate);
                }
                sb.Clear();
            }
        }

        return results.ToList();
    }

    private static string InferSourceModTag(IEnumerable<string> names, string label)
    {
        var lowerLabel = label.ToLowerInvariant();
        if (lowerLabel.Contains("bibo")) return "Bibo+";
        if (lowerLabel.Contains("yas")) return "YAS";
        if (lowerLabel.Contains("tbse")) return "TBSE";
        if (lowerLabel.Contains("gen3")) return "Gen3";

        var list = names.ToList();
        if (list.Any(n => n.StartsWith("iv_c_", StringComparison.Ordinal))) return "YAS";
        if (list.Any(n => n.Contains("chichi", StringComparison.Ordinal) || n.Contains("oshiri", StringComparison.Ordinal))) return "Bibo+";
        if (list.Any(n => n.StartsWith("iv_", StringComparison.Ordinal))) return "IVCS";
        return "Custom .sklb";
    }

    private static BoneInjectionRule BuildInferredRule(string boneName, string sourceMod)
    {
        var lower = boneName.ToLowerInvariant();
        string parent = "j_sebo_c";
        string[] fallbacks = ["j_sebo_b", "j_hara", "n_hara", "n_root"];
        string category = "Torso";
        var offset = Vector3.Zero;
        var slot = 0;

        if (lower.Contains("mune") || lower.Contains("chichi") || lower.Contains("pectoral"))
        {
            category = "Chest";
            parent = "j_sebo_c";
            fallbacks = ["j_sebo_b", "j_hara", "n_hara", "n_root"];
            var sign = lower.EndsWith("_r") ? -1f : 1f;
            offset = new Vector3(0.085f * sign, 0.045f, 0.115f);
        }
        else if (lower.Contains("siri") || lower.Contains("shiri") || lower.Contains("hip") ||
                 lower.Contains("koumon") || lower.Contains("omanko") || lower.Contains("ochinko") ||
                 lower.Contains("kintama") || lower.Contains("kuritorisu"))
        {
            category = "Pelvis & Glutes";
            parent = "j_kosi";
            fallbacks = ["j_hara", "n_hara", "n_root"];
            var sign = lower.EndsWith("_r") ? -1f : lower.EndsWith("_l") ? 1f : 0f;
            offset = new Vector3(0.082f * sign, -0.045f, -0.065f);
        }
        else if (lower.Contains("futo") || lower.Contains("thigh"))
        {
            category = "Limbs";
            var side = lower.EndsWith("_r") ? "r" : "l";
            parent = $"j_asi_a_{side}";
            fallbacks = ["j_kosi", "n_root"];
            offset = new Vector3(0.015f * (side == "r" ? -1f : 1f), -0.15f, 0.01f);
        }
        else if (lower.Contains("calf") || lower.Contains("asi_b"))
        {
            category = "Limbs";
            var side = lower.EndsWith("_r") ? "r" : "l";
            parent = $"j_asi_b_{side}";
            fallbacks = [$"j_asi_a_{side}", "j_kosi"];
            offset = new Vector3(0f, -0.16f, -0.02f);
        }
        else if (lower.Contains("bicep") || lower.Contains("nitoukin") || lower.Contains("ude"))
        {
            category = "Limbs";
            var side = lower.EndsWith("_r") ? "r" : "l";
            parent = lower.Contains("forearm") ? $"j_ude_b_{side}" : $"j_ude_a_{side}";
            fallbacks = [$"j_ude_a_{side}", "j_sebo_c"];
            offset = new Vector3(0f, -0.11f, 0f);
        }
        else if (lower.Contains("kao") || lower.Contains("mimi") || lower.Contains("ago") || lower.Contains("kuchi"))
        {
            category = "Head & Face";
            parent = "j_kao";
            fallbacks = ["j_kubi", "j_sebo_c"];
            slot = 1;
        }
        else if (lower.Contains("wing") || lower.Contains("tail") || lower.Contains("sippo") || lower.Contains("halo"))
        {
            category = "Appendages";
            parent = lower.Contains("tail") || lower.Contains("sippo") ? "j_kosi" : "j_sebo_c";
            fallbacks = ["j_sebo_b", "n_hara", "n_root"];
        }
        else if (lower.Contains("hara") || lower.Contains("waist") || lower.Contains("abs"))
        {
            category = "Torso";
            parent = "j_sebo_a";
            fallbacks = ["j_hara", "n_hara", "j_kosi"];
            offset = new Vector3(0f, 0.02f, 0.075f);
        }

        return new BoneInjectionRule
        {
            BoneName = boneName,
            SourceMod = sourceMod,
            Category = category,
            ParentBoneName = parent,
            FallbackParents = [.. fallbacks],
            PartialSkeletonIndex = slot,
            ReferenceTranslation = offset,
            PropagateToChildren = true,
            SyncWithCustomizePlus = true,
            Enabled = true,
        };
    }

    private static Vector3 ParseVec3(JToken? token, Vector3 fallback)
    {
        if (token is not JObject obj) return fallback;
        return new Vector3(
            obj["X"]?.Value<float>() ?? fallback.X,
            obj["Y"]?.Value<float>() ?? fallback.Y,
            obj["Z"]?.Value<float>() ?? fallback.Z);
    }
}
