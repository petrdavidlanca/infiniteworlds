using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        private const byte SliceFlagFramed = 1;
        private const byte SliceFlagBlended = 4; // v2 seam-blend marker (supersedes v1 bit 2)
        private const int MaxPooledSlices = 20;

        private static readonly ConcurrentDictionary<int, long> SliceDiskSizes = new();
        private static readonly ConcurrentDictionary<string, byte> MissingModPaletteWarnings = new();
        private static readonly ConcurrentBag<SliceData> SliceDataPool = new();
        private static int _diskScanGeneration;
        private static bool _writerWorkerRunning;

        private static SliceData RentSliceData(int count, bool isFramed, bool hasBeenBlended = false, int savedStartX = -1)
        {
            while (SliceDataPool.TryTake(out SliceData pooled))
            {
                if (pooled != null && pooled.Types.Length == count)
                {
                    pooled.ResetForReuse(isFramed, hasBeenBlended, savedStartX);
                    return pooled;
                }
            }
            return new SliceData(count, isFramed, hasBeenBlended, savedStartX);
        }

        private static void ReturnSliceDataToPool(SliceData data)
        {
            if (data != null && SliceDataPool.Count < MaxPooledSlices)
                SliceDataPool.Add(data);
        }

        internal static void BeginAsyncDiskDiagnosticsScan()
        {
            string dir = GetSliceDirectory();
            if (string.IsNullOrEmpty(dir))
                return;

            int gen = Interlocked.Increment(ref _diskScanGeneration);
            Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(dir))
                        return;

                    foreach (string file in Directory.EnumerateFiles(dir, "slice_*.bin"))
                    {
                        if (Volatile.Read(ref _diskScanGeneration) != gen)
                            return;

                        string name = Path.GetFileNameWithoutExtension(file);
                        if (name.Length > 6 && int.TryParse(name.AsSpan(6), out int sliceIdx))
                        {
                            long len = new FileInfo(file).Length;
                            SliceDiskSizes.TryAdd(sliceIdx, len);
                        }
                    }
                }
                catch
                {
                }
            });
        }

        internal static (int GeneratedStripsCount, int SliceFileCount, long TotalDiskBytes, int CachedSlices, int PendingWriteCount) GetStorageDiagnostics()
        {
            int fileCount = 0;
            long totalBytes = 0;

            foreach (var kvp in SliceDiskSizes)
            {
                fileCount++;
                totalBytes += kvp.Value;
            }

            return (GeneratedStrips.Count, fileCount, totalBytes, SliceCache.Count, PendingWrites.Count);
        }

        private static string GetSliceDirectory()
        {
            if (!string.IsNullOrEmpty(_cachedSliceDirectory))
                return _cachedSliceDirectory;

            string worldPath = Main.ActiveWorldFileData?.Path;
            bool isCloud = Main.ActiveWorldFileData?.IsCloudSave ?? false;
            if (!string.IsNullOrEmpty(worldPath) && !isCloud && Path.IsPathRooted(worldPath))
                return Path.ChangeExtension(worldPath, null) + "_InfinitySlices";

            return Path.Combine(Main.WorldPath, $"InfinityWorld_{Main.worldID}_Slices");
        }

        private static string GetSlicePath(int globalSlice)
        {
            return Path.Combine(GetSliceDirectory(), $"slice_{globalSlice:D5}.bin");
        }

        private static void ClearCaches()
        {
            Interlocked.Increment(ref _diskScanGeneration);
            SliceCache.Clear();
            PendingWrites.Clear();
            while (WriteQueue.TryDequeue(out _)) { }
            PrefetchInFlight.Clear();
            SliceFileLocks.Clear();
            SliceDiskSizes.Clear();
            MissingModPaletteWarnings.Clear();
            while (SliceDataPool.TryTake(out _)) { }
        }

        private static bool IsSliceMarkedBlended(int globalSlice)
        {
            if (PendingWrites.TryGetValue(globalSlice, out SliceData pending) && pending.HasBeenBlended)
                return true;

            if (SliceCache.TryGetValue(globalSlice, out SliceData cached) && cached.HasBeenBlended)
                return true;

            return false;
        }

        private static void FlushActiveWindowToDisk(bool sync)
        {
            Directory.CreateDirectory(GetSliceDirectory());
            var captured = new List<(int GlobalSlice, SliceData Data)>(WindowSlices);

            for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
            {
                WorldCluster c = Clusters[cIdx];
                if (!c.Active)
                    continue;

                for (int offset = 0; offset < c.SliceCount; offset++)
                {
                    int localSlice = c.LocalStartSlice + offset;
                    int globalSlice = c.GetGlobalSliceAtOffset(offset);
                    captured.Add((
                        globalSlice,
                        CaptureSliceFromBuffer(localSlice * SliceWidth, isFramed: true, hasBeenBlended: IsSliceMarkedBlended(globalSlice))));
                }
            }

            CommitCapturedSlices(captured, sync);
        }

        private static void FlushClusterToDisk(WorldCluster cluster, bool sync)
        {
            if (cluster == null || !cluster.Active)
                return;

            Directory.CreateDirectory(GetSliceDirectory());
            var captured = new (int GlobalSlice, SliceData Data)[cluster.SliceCount];
            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                int localSlice = cluster.LocalStartSlice + offset;
                int globalSlice = cluster.GetGlobalSliceAtOffset(offset);
                captured[offset] = (
                    globalSlice,
                    CaptureSliceFromBuffer(localSlice * SliceWidth, isFramed: true, hasBeenBlended: IsSliceMarkedBlended(globalSlice)));
            }

            CommitCapturedSlices(captured, sync);
        }

        private static void CommitCapturedSlices(IReadOnlyList<(int GlobalSlice, SliceData Data)> captured, bool sync)
        {
            if (sync)
            {
                for (int i = 0; i < captured.Count; i++)
                {
                    int gs = captured[i].GlobalSlice;
                    SliceCache[gs] = captured[i].Data;
                    PendingWrites.TryRemove(gs, out _);
                }

                Parallel.For(0, captured.Count, i =>
                {
                    WriteSliceToDisk(captured[i].GlobalSlice, captured[i].Data);
                });
            }
            else
            {
                for (int i = 0; i < captured.Count; i++)
                {
                    EnqueueSliceSave(captured[i].GlobalSlice, captured[i].Data);
                }
            }
        }

        private static void SaveStripSlicesFromCurrentBuffer(int stripId, int cropStartX, int sliceCount, bool cacheSlices)
        {
            Directory.CreateDirectory(GetSliceDirectory());
            int firstGlobalSlice = stripId * StripSlices;

            var captured = new (int GlobalSlice, SliceData Data)[sliceCount];
            for (int i = 0; i < sliceCount; i++)
            {
                int globalSlice = firstGlobalSlice + i;
                SliceData data = CaptureSliceFromBuffer(cropStartX + i * SliceWidth, isFramed: true, hasBeenBlended: false);
                captured[i] = (globalSlice, data);

                if (cacheSlices)
                    SliceCache[globalSlice] = data;
            }

            // Write slices 1..N-1 in parallel, then write slice 0 last as the strip completion commit point
            if (captured.Length > 1)
            {
                Parallel.For(1, captured.Length, i =>
                {
                    WriteSliceToDisk(captured[i].GlobalSlice, captured[i].Data);
                });
            }
            if (captured.Length > 0)
            {
                WriteSliceToDisk(captured[0].GlobalSlice, captured[0].Data);
            }
        }

        private static void EnqueueSliceSave(int globalSlice, SliceData data)
        {
            SliceCache[globalSlice] = data;
            PendingWrites[globalSlice] = data;
            WriteQueue.Enqueue(globalSlice);
            StartWriterWorkerIfNeeded();
        }

        private static void StartWriterWorkerIfNeeded()
        {
            lock (WriterWorkerLock)
            {
                if (!_writerWorkerRunning)
                {
                    _writerWorkerRunning = true;
                    _writerWorkerTask = Task.Run(DrainWriteQueueLoop);
                }
            }
        }

        private static void DrainWriteQueueLoop()
        {
            while (true)
            {
                DrainWriteQueue();
                lock (WriterWorkerLock)
                {
                    if (WriteQueue.IsEmpty)
                    {
                        _writerWorkerRunning = false;
                        return;
                    }
                }
            }
        }

        private static void DrainWriteQueue()
        {
            while (WriteQueue.TryDequeue(out int globalSlice))
            {
                if (!PendingWrites.TryGetValue(globalSlice, out SliceData snapshot))
                    continue;

                try
                {
                    WriteSliceToDisk(globalSlice, snapshot);
                }
                catch (Exception ex)
                {
                    ModContent.GetInstance<infiniteworlds>()?.Logger.Error($"Failed to write slice {globalSlice} to disk: {ex}");
                }
                finally
                {
                    PendingWrites.TryRemove(new KeyValuePair<int, SliceData>(globalSlice, snapshot));
                }
            }
        }

        private static void FlushPendingDiskWrites()
        {
            Task worker;
            lock (WriterWorkerLock)
            {
                worker = _writerWorkerTask;
            }

            try
            {
                worker?.Wait();
            }
            catch
            {
            }

            if (!WriteQueue.IsEmpty)
                DrainWriteQueue();
        }

        private static void PrefetchSurroundingSlices()
        {
            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active)
                    continue;

                int prefetchAhead = GetShiftStepSlices(c) + 2;
                for (int k = 0; k < prefetchAhead; k++)
                {
                    int eastSlice = WrapGlobalSlice(c.GlobalOriginSlice + c.SliceCount + k);
                    int westSlice = WrapGlobalSlice(c.GlobalOriginSlice - 1 - k);
                    PrefetchSliceAsync(eastSlice);
                    PrefetchSliceAsync(westSlice);
                    if (!Main.dedServ)
                    {
                        MapPersistenceSystem.PrefetchMapSliceAsync(eastSlice);
                        MapPersistenceSystem.PrefetchMapSliceAsync(westSlice);
                    }
                }
            }
        }

        private static void PrefetchSliceAsync(int globalSlice)
        {
            if (globalSlice < 0 || globalSlice >= TotalSlices)
                return;

            if (GetClusterContainingGlobalSlice(globalSlice) != null)
                return;

            if (PendingWrites.ContainsKey(globalSlice) || SliceCache.ContainsKey(globalSlice))
                return;

            string path = GetSlicePath(globalSlice);
            if (!File.Exists(path))
                return;

            if (!PrefetchInFlight.TryAdd(globalSlice, 1))
                return;

            int gen = Volatile.Read(ref _diskScanGeneration);
            Task.Run(() =>
            {
                try
                {
                    SliceData data = ReadSliceFromDisk(globalSlice, path);
                    if (data != null && (Volatile.Read(ref _diskScanGeneration) != gen || !SliceCache.TryAdd(globalSlice, data)))
                        ReturnSliceDataToPool(data);
                }
                catch
                {
                }
                finally
                {
                    PrefetchInFlight.TryRemove(globalSlice, out _);
                }
            });
        }

        private static void TrimSliceCache()
        {
            int maxPrefetchRadius = 4;
            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (c.Active)
                    maxPrefetchRadius = Math.Max(maxPrefetchRadius, GetShiftStepSlices(c) + 2);
            }

            int maxCache = Math.Max(MaxCachedSlices, WindowSlices + maxPrefetchRadius * 2 + 8);
            if (SliceCache.Count <= maxCache)
                return;

            var candidates = new List<(int Slice, int Dist)>();

            foreach (int slice in SliceCache.Keys)
            {
                if (PendingWrites.ContainsKey(slice))
                    continue;

                int minDist = int.MaxValue;
                for (int i = 0; i < Clusters.Length; i++)
                {
                    WorldCluster c = Clusters[i];
                    if (!c.Active)
                        continue;

                    int center = WrapGlobalSlice(c.GlobalOriginSlice + c.SliceCount / 2);
                    int rawDist = Math.Abs(slice - center);
                    if (LoopSliceCount > 0)
                        rawDist = Math.Min(rawDist, LoopSliceCount - rawDist);
                    int dist = rawDist - c.SliceCount / 2;
                    if (dist < minDist)
                        minDist = dist;
                }

                if (minDist > maxPrefetchRadius)
                    candidates.Add((slice, minDist));
            }

            candidates.Sort((a, b) => b.Dist.CompareTo(a.Dist));
            int toRemove = SliceCache.Count - maxCache;
            for (int i = 0; i < candidates.Count && toRemove > 0; i++)
            {
                int slice = candidates[i].Slice;
                if (SliceCache.TryRemove(slice, out SliceData evicted))
                {
                    if (!PendingWrites.ContainsKey(slice))
                        ReturnSliceDataToPool(evicted);
                    toRemove--;
                }
            }
        }

        private static SliceData CaptureSliceFromBuffer(int startX, bool isFramed, bool hasBeenBlended = false)
        {
            int count = SliceWidth * WindowHeight;
            SliceData data = RentSliceData(count, isFramed, hasBeenBlended, savedStartX: startX);

            if (IsColumnMajorTilemap())
            {
                CopyRegionFromTilemap(startX, data.Types);
                CopyRegionFromTilemap(startX, data.Walls);
                CopyRegionFromTilemap(startX, data.Liquids);
                CopyRegionFromTilemap(startX, data.States);
                CopyRegionFromTilemap(startX, data.Brightness);
            }
            else
            {
                int idx = 0;
                for (int dx = 0; dx < SliceWidth; dx++)
                {
                    int x = startX + dx;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        data.Types[idx] = tile.Get<TileTypeData>();
                        data.Walls[idx] = tile.Get<WallTypeData>();
                        data.Liquids[idx] = tile.Get<LiquidData>();
                        data.States[idx] = tile.Get<TileWallWireStateData>();
                        data.Brightness[idx] = tile.Get<TileWallBrightnessInvisibilityData>();
                        idx++;
                    }
                }
            }

            for (int i = 0; i < Main.maxChests; i++)
            {
                Chest c = Main.chest[i];
                if (c == null || c.x < startX || c.x >= startX + SliceWidth)
                    continue;

                var itemsTag = new TagCompound();
                for (int slot = 0; slot < Chest.maxItems; slot++)
                {
                    Item item = c.item[slot];
                    if (item != null && !item.IsAir)
                        itemsTag[slot.ToString()] = ItemIO.Save(item);
                }

                data.Chests.Add(new SerializedChest(c.x - startX, c.y, c.name ?? string.Empty, itemsTag));
            }

            for (int i = 0; i < Sign.maxSigns; i++)
            {
                Sign s = Main.sign[i];
                if (s != null && s.x >= startX && s.x < startX + SliceWidth)
                    data.Signs.Add(new SerializedSign(s.x - startX, s.y, s.text ?? string.Empty));
            }

            // Note: ModTile/ModWall string palettes are populated lazily on the background writer thread
            // inside WriteSliceToDisk so ShiftCluster pays zero main-thread tile-scan overhead.

            // Capture ALL TileEntities (Mannequins, Weapon/Hat Racks, Item Frames, Sensors, Pylons, ModTileEntities),
            // including modded WorldGen TileEntities generated during strip creation (e.g., Calamity Draedon Labs).
            CaptureTileEntitiesInSlice(startX, SliceWidth, data.TileEntities);
            if (!_isGeneratingStrip)
            {
                GlobalPylonSystem.CapturePylonsInSlice(startX, SliceWidth, data.LegacyPylons);
            }

            return data;
        }

        private static void PopulateModPalettes(SliceData data)
        {
            int vanillaTileCount = TileID.Count;
            if (TileLoader.TileCount > vanillaTileCount)
            {
                HashSet<ushort> seenTiles = null;
                TileTypeData[] types = data.Types;
                TileWallWireStateData[] states = data.States;
                for (int i = 0; i < types.Length; i++)
                {
                    if (!states[i].HasTile)
                        continue;

                    ushort tid = types[i].Type;
                    if (tid >= vanillaTileCount)
                        (seenTiles ??= new HashSet<ushort>()).Add(tid);
                }

                if (seenTiles != null)
                {
                    foreach (ushort tid in seenTiles)
                    {
                        ModTile mt = TileLoader.GetTile(tid);
                        if (mt != null)
                            data.TilePalette.Add((tid, mt.FullName));
                    }
                }
            }

            int vanillaWallCount = WallID.Count;
            if (WallLoader.WallCount > vanillaWallCount)
            {
                HashSet<ushort> seenWalls = null;
                WallTypeData[] walls = data.Walls;
                for (int i = 0; i < walls.Length; i++)
                {
                    ushort wid = walls[i].Type;
                    if (wid >= vanillaWallCount)
                        (seenWalls ??= new HashSet<ushort>()).Add(wid);
                }

                if (seenWalls != null)
                {
                    foreach (ushort wid in seenWalls)
                    {
                        ModWall mw = WallLoader.GetWall(wid);
                        if (mw != null)
                            data.WallPalette.Add((wid, mw.FullName));
                    }
                }
            }
        }

        private static void ApplyModPalettesOnLoad(SliceData data, int version)
        {
            const ushort MissingModSentinel = ushort.MaxValue;

            int vanillaTileCount = TileID.Count;
            int loadedTileCount = TileLoader.TileCount;

            if (version >= 5 && data.TilePalette.Count > 0)
            {
                int maxSavedId = 0;
                for (int i = 0; i < data.TilePalette.Count; i++)
                {
                    if (data.TilePalette[i].Id > maxSavedId)
                        maxSavedId = data.TilePalette[i].Id;
                }

                var remap = new ushort[maxSavedId + 1];
                for (int i = 0; i < remap.Length; i++)
                    remap[i] = i < vanillaTileCount ? (ushort)i : MissingModSentinel;

                bool needsRemap = false;
                var refreshedPalette = new List<(ushort Id, string FullName)>(data.TilePalette.Count);

                for (int i = 0; i < data.TilePalette.Count; i++)
                {
                    var (savedId, fullName) = data.TilePalette[i];
                    if (!string.IsNullOrEmpty(fullName) && ModContent.TryFind<ModTile>(fullName, out ModTile mt))
                    {
                        remap[savedId] = mt.Type;
                        if (mt.Type != savedId)
                            needsRemap = true;
                        refreshedPalette.Add((mt.Type, fullName));
                    }
                    else
                    {
                        remap[savedId] = MissingModSentinel;
                        needsRemap = true;
                        LogMissingModPaletteEntry("ModTile", fullName);
                    }
                }

                if (needsRemap)
                {
                    TileTypeData[] types = data.Types;
                    TileWallWireStateData[] states = data.States;
                    for (int i = 0; i < types.Length; i++)
                    {
                        if (!states[i].HasTile)
                            continue;

                        ushort tid = types[i].Type;
                        if (tid < vanillaTileCount)
                            continue;

                        ushort mapped = tid < remap.Length ? remap[tid] : MissingModSentinel;
                        if (mapped == MissingModSentinel || mapped >= loadedTileCount)
                        {
                            states[i].HasTile = false;
                            types[i].Type = 0;
                        }
                        else
                        {
                            types[i].Type = mapped;
                        }
                    }

                    data.TilePalette.Clear();
                    data.TilePalette.AddRange(refreshedPalette);
                }
            }
            else if (version < 5)
            {
                // Defensive safety guard for pre-v5 slices if a content mod was removed
                TileTypeData[] types = data.Types;
                TileWallWireStateData[] states = data.States;
                for (int i = 0; i < types.Length; i++)
                {
                    if (states[i].HasTile && types[i].Type >= loadedTileCount)
                    {
                        states[i].HasTile = false;
                        types[i].Type = 0;
                    }
                }
            }

            int vanillaWallCount = WallID.Count;
            int loadedWallCount = WallLoader.WallCount;

            if (version >= 5 && data.WallPalette.Count > 0)
            {
                int maxSavedId = 0;
                for (int i = 0; i < data.WallPalette.Count; i++)
                {
                    if (data.WallPalette[i].Id > maxSavedId)
                        maxSavedId = data.WallPalette[i].Id;
                }

                var remap = new ushort[maxSavedId + 1];
                for (int i = 0; i < remap.Length; i++)
                    remap[i] = i < vanillaWallCount ? (ushort)i : MissingModSentinel;

                bool needsRemap = false;
                var refreshedPalette = new List<(ushort Id, string FullName)>(data.WallPalette.Count);

                for (int i = 0; i < data.WallPalette.Count; i++)
                {
                    var (savedId, fullName) = data.WallPalette[i];
                    if (!string.IsNullOrEmpty(fullName) && ModContent.TryFind<ModWall>(fullName, out ModWall mw))
                    {
                        remap[savedId] = mw.Type;
                        if (mw.Type != savedId)
                            needsRemap = true;
                        refreshedPalette.Add((mw.Type, fullName));
                    }
                    else
                    {
                        remap[savedId] = MissingModSentinel;
                        needsRemap = true;
                        LogMissingModPaletteEntry("ModWall", fullName);
                    }
                }

                if (needsRemap)
                {
                    WallTypeData[] walls = data.Walls;
                    for (int i = 0; i < walls.Length; i++)
                    {
                        ushort wid = walls[i].Type;
                        if (wid < vanillaWallCount)
                            continue;

                        ushort mapped = wid < remap.Length ? remap[wid] : MissingModSentinel;
                        walls[i].Type = (mapped == MissingModSentinel || mapped >= loadedWallCount) ? (ushort)0 : mapped;
                    }

                    data.WallPalette.Clear();
                    data.WallPalette.AddRange(refreshedPalette);
                }
            }
            else if (version < 5)
            {
                WallTypeData[] walls = data.Walls;
                for (int i = 0; i < walls.Length; i++)
                {
                    if (walls[i].Type >= loadedWallCount)
                        walls[i].Type = 0;
                }
            }
        }

        private static void LogMissingModPaletteEntry(string kind, string fullName)
        {
            string key = $"{kind}:{fullName}";
            if (MissingModPaletteWarnings.TryAdd(key, 1))
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Slice referenced missing {kind} '{fullName}' (mod unloaded/removed); cleared cleanly.");
        }

        private static void CaptureTileEntitiesInSlice(int startX, int sliceWidth, List<SerializedTileEntity> dest)
        {
            dest.Clear();
            lock (TileEntity.EntityCreationLock)
            {
                foreach (TileEntity te in TileEntity.ByID.Values)
                {
                    if (te.Position.X < startX || te.Position.X >= startX + sliceWidth)
                        continue;

                    var entry = new SerializedTileEntity
                    {
                        IsModded = te is ModTileEntity,
                        VanillaType = te.type,
                        ModEntityFullName = te is ModTileEntity mte ? mte.FullName : string.Empty,
                        RelX = te.Position.X - startX,
                        Y = te.Position.Y
                    };

                    if (!entry.IsModded)
                    {
                        try
                        {
                            using var ms = new MemoryStream();
                            using (var bw = new BinaryWriter(ms))
                            {
                                te.WriteExtraData(bw, networkSend: false);
                            }
                            entry.ExtraBytes = ms.ToArray();
                        }
                        catch
                        {
                            entry.ExtraBytes = Array.Empty<byte>();
                        }
                    }
                    else
                    {
                        entry.ExtraBytes = Array.Empty<byte>();
                    }

                    if (te is ModTileEntity)
                    {
                        try
                        {
                            var modTag = new TagCompound();
                            te.SaveData(modTag);
                            if (modTag.Count > 0)
                                entry.ModData = modTag;
                        }
                        catch
                        {
                            entry.ModData = null;
                        }
                    }

                    dest.Add(entry);
                }
            }
        }

        private static void RestoreTileEntitiesInSlice(int startX, List<SerializedTileEntity> entities, int savedStartX)
        {
            if (entities == null || entities.Count == 0)
                return;

            int dxTiles = savedStartX >= 0 ? (startX - savedStartX) : 0;

            lock (TileEntity.EntityCreationLock)
            {
                foreach (SerializedTileEntity st in entities)
                {
                    int localX = startX + st.RelX;
                    if (localX < 5 || localX >= WindowWidth - 5 || st.Y < 5 || st.Y >= WindowHeight - 5)
                        continue;

                    var pos = new Point16(localX, st.Y);
                    if (TileEntity.ByPosition.ContainsKey(pos))
                        continue;

                    TileEntity instance = null;
                    try
                    {
                        if (st.IsModded)
                        {
                            if (!string.IsNullOrEmpty(st.ModEntityFullName)
                                && ModContent.TryFind<ModTileEntity>(st.ModEntityFullName, out ModTileEntity template))
                            {
                                instance = template.GenerateInstance();
                                // CRITICAL: ModTileEntity.GenerateInstance() leaves instance.type == 0 (vanilla TETrainingDummy).
                                // Must assign (byte)template.Type (matching ModTileEntity.Place) so WorldFile.SaveTileEntities
                                // does not serialize a ModTileEntity into the vanilla .wld section and break ValidateWorld!
                                if (instance != null)
                                    instance.type = (byte)template.Type;
                            }
                        }
                        else
                        {
                            instance = TileEntity.manager.GenerateInstance(st.VanillaType);
                            if (instance != null)
                                instance.type = st.VanillaType;
                        }
                    }
                    catch
                    {
                        instance = null;
                    }

                    if (instance == null)
                        continue;

                    instance.ID = TileEntity.AssignNewID();
                    instance.Position = pos;

                    try
                    {
                        if (st.ExtraBytes != null && st.ExtraBytes.Length > 0)
                        {
                            using var ms = new MemoryStream(st.ExtraBytes);
                            using var br = new BinaryReader(ms);
                            instance.ReadExtraData(br, networkSend: false);
                        }

                        if (st.ModData != null && st.ModData.Count > 0)
                        {
                            instance.LoadData(st.ModData);
                        }

                        if (dxTiles != 0)
                        {
                            MagicStorageCompat.ShiftTileEntityInternalPoints(instance, dxTiles);
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    TileEntity.ByID[instance.ID] = instance;
                    TileEntity.ByPosition[pos] = instance;
                }
            }
        }

        private static SliceData TryGetSliceDataForEdit(int globalSlice)
        {
            if (PendingWrites.TryGetValue(globalSlice, out SliceData data) || SliceCache.TryGetValue(globalSlice, out data))
                return data;

            string path = GetSlicePath(globalSlice);
            if (!File.Exists(path))
                return null;

            try
            {
                data = ReadSliceFromDisk(globalSlice, path);
                if (data != null)
                    SliceCache[globalSlice] = data;
                return data;
            }
            catch (Exception ex)
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Failed to read slice {globalSlice} for edit: {ex.Message}");
                return null;
            }
        }

        private static void CopySliceTilesToBuffer(SliceData data, int startX)
        {
            if (IsColumnMajorTilemap())
            {
                CopyRegionToTilemap(startX, data.Types);
                CopyRegionToTilemap(startX, data.Walls);
                CopyRegionToTilemap(startX, data.Liquids);
                CopyRegionToTilemap(startX, data.States);
                CopyRegionToTilemap(startX, data.Brightness);
            }
            else
            {
                int idx = 0;
                for (int dx = 0; dx < SliceWidth; dx++)
                {
                    int x = startX + dx;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        tile.Get<TileTypeData>() = data.Types[idx];
                        tile.Get<WallTypeData>() = data.Walls[idx];
                        tile.Get<LiquidData>() = data.Liquids[idx];
                        tile.Get<TileWallWireStateData>() = data.States[idx];
                        tile.Get<TileWallBrightnessInvisibilityData>() = data.Brightness[idx];
                        idx++;
                    }
                }
            }
        }

        private static void CopyBufferTilesIntoSlice(int startX, SliceData data)
        {
            if (IsColumnMajorTilemap())
            {
                CopyRegionFromTilemap(startX, data.Types);
                CopyRegionFromTilemap(startX, data.Walls);
                CopyRegionFromTilemap(startX, data.Liquids);
                CopyRegionFromTilemap(startX, data.States);
                CopyRegionFromTilemap(startX, data.Brightness);
            }
            else
            {
                int idx = 0;
                for (int dx = 0; dx < SliceWidth; dx++)
                {
                    int x = startX + dx;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        data.Types[idx] = tile.Get<TileTypeData>();
                        data.Walls[idx] = tile.Get<WallTypeData>();
                        data.Liquids[idx] = tile.Get<LiquidData>();
                        data.States[idx] = tile.Get<TileWallWireStateData>();
                        data.Brightness[idx] = tile.Get<TileWallBrightnessInvisibilityData>();
                        idx++;
                    }
                }
            }

            data.IsFramed = true;
            data.PalettesPopulated = false;
        }

        private static HashSet<int> CollectAllGeneratedStripIds()
        {
            var strips = new HashSet<int>(GeneratedStrips);
            foreach (StripMetadata meta in StripMetadataSystem.AllStrips)
                strips.Add(meta.StripId);

            string dir = GetSliceDirectory();
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "slice_*.bin"))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (name.Length > 6 && int.TryParse(name.AsSpan(6), out int globalSlice) && globalSlice >= 0 && globalSlice < TotalSlices)
                            strips.Add(GetStripId(globalSlice));
                    }
                }
                catch
                {
                }
            }

            return strips;
        }

        private static void LoadSliceIntoBuffer(int globalSlice, int localSlice, out bool wasPreFramed)
        {
            int startX = localSlice * SliceWidth;
            SliceData data = null;

            if (!PendingWrites.TryGetValue(globalSlice, out data) && !SliceCache.TryGetValue(globalSlice, out data))
            {
                string path = GetSlicePath(globalSlice);
                if (File.Exists(path))
                {
                    try
                    {
                        data = ReadSliceFromDisk(globalSlice, path);
                    }
                    catch (Exception ex)
                    {
                        ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Failed to read slice {globalSlice} from disk: {ex.Message}");
                        data = null;
                    }
                    if (data != null)
                        SliceCache[globalSlice] = data;
                }
            }

            if (data == null || data.Types.Length != SliceWidth * WindowHeight)
            {
                wasPreFramed = true;
                for (int x = startX; x < startX + SliceWidth; x++)
                {
                    for (int y = 0; y < WindowHeight; y++)
                        Main.tile[x, y].ClearEverything();
                }
                return;
            }

            wasPreFramed = data.IsFramed && IsSliceActuallyFramed(data);
            if (data.HasBeenBlended)
            {
                // Self-heal BlendedSeams across crash recovery
                if (globalSlice % StripSlices == 0)
                    BlendedSeams.Add(globalSlice);
                else if ((globalSlice + 1) % StripSlices == 0)
                    BlendedSeams.Add(globalSlice + 1);
            }

            if (IsColumnMajorTilemap())
            {
                CopyRegionToTilemap(startX, data.Types);
                CopyRegionToTilemap(startX, data.Walls);
                CopyRegionToTilemap(startX, data.Liquids);
                CopyRegionToTilemap(startX, data.States);
                CopyRegionToTilemap(startX, data.Brightness);
            }
            else
            {
                int idx = 0;
                for (int dx = 0; dx < SliceWidth; dx++)
                {
                    int x = startX + dx;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        tile.Get<TileTypeData>() = data.Types[idx];
                        tile.Get<WallTypeData>() = data.Walls[idx];
                        tile.Get<LiquidData>() = data.Liquids[idx];
                        tile.Get<TileWallWireStateData>() = data.States[idx];
                        tile.Get<TileWallBrightnessInvisibilityData>() = data.Brightness[idx];
                        idx++;
                    }
                }
            }

            int chestSlot = 0;
            foreach (SerializedChest sc in data.Chests)
            {
                while (chestSlot < Main.maxChests && Main.chest[chestSlot] != null)
                    chestSlot++;

                if (chestSlot >= Main.maxChests)
                    break;

                var chest = new Chest { x = startX + sc.RelX, y = sc.Y, name = sc.Name };
                for (int slot = 0; slot < Chest.maxItems; slot++)
                    chest.item[slot] = new Item();

                foreach (var kvp in sc.ItemsTag)
                {
                    if (int.TryParse(kvp.Key, out int slot) && slot >= 0 && slot < Chest.maxItems && kvp.Value is TagCompound itemTag)
                        chest.item[slot] = ItemIO.Load(itemTag);
                }

                Main.chest[chestSlot] = chest;
                chestSlot++;
            }

            int signSlot = 0;
            foreach (SerializedSign ss in data.Signs)
            {
                while (signSlot < Sign.maxSigns && Main.sign[signSlot] != null)
                    signSlot++;

                if (signSlot >= Sign.maxSigns)
                    break;

                Main.sign[signSlot] = new Sign { x = startX + ss.RelX, y = ss.Y, text = ss.Text };
                signSlot++;
            }

            // Restore universal TileEntities first (with Magic Storage Point16 delta remapping),
            // then run Pylon registry self-heal (also handles legacy v1..v3 slices)
            RestoreTileEntitiesInSlice(startX, data.TileEntities, data.SavedStartX);
            GlobalPylonSystem.RestorePylonsForLoadedSlice(globalSlice, startX, data.LegacyPylons);
        }

        /// <summary>
        /// Fast spot-check verifying that a slice marked IsFramed actually contains framed non-frameImportant
        /// solid tiles (not all TileFrameX == 0 && TileFrameY == 0 from an unframed .wld buffer).
        /// Automatically self-heals previously poisoned slices on load without slowing down framed slices.
        /// </summary>
        private static bool IsSliceActuallyFramed(SliceData data)
        {
            TileTypeData[] types = data.Types;
            TileWallWireStateData[] states = data.States;
            int len = types.Length;
            int sampledSolid = 0;
            int zeroFrameSolid = 0;

            // Sample with a prime stride across the slice (takes < 0.01ms)
            for (int i = 200; i < len && sampledSolid < 64; i += 389)
            {
                if (!states[i].HasTile)
                    continue;

                ushort tid = types[i].Type;
                if (tid >= TileLoader.TileCount || !Main.tileSolid[tid] || Main.tileFrameImportant[tid])
                    continue;

                sampledSolid++;
                if (states[i].TileFrameX == 0 && states[i].TileFrameY == 0)
                    zeroFrameSolid++;
            }

            // In a legitimately framed slice, (0, 0) is only an isolated top-left outer corner (< 5% of solid tiles).
            // In an unframed slice, ~95-100% of solid tiles have (0, 0).
            return !(sampledSolid >= 16 && zeroFrameSolid * 2 > sampledSolid);
        }

        private static void WriteSliceToDisk(int globalSlice, SliceData data)
        {
            string path = GetSlicePath(globalSlice);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = path + ".tmp";
            object fileLock = SliceFileLocks.GetOrAdd(globalSlice, _ => new object());

            lock (fileLock)
            {
                if (!data.PalettesPopulated)
                {
                    PopulateModPalettes(data);
                    data.PalettesPopulated = true;
                }

                long writtenBytes = 0;
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        using (var deflate = new DeflateStream(fs, CompressionLevel.Fastest, leaveOpen: true))
                        using (var writer = new BinaryWriter(deflate))
                        {
                            writer.Write(CurrentSliceFormatVersion);
                            byte flags = 0;
                            if (data.IsFramed) flags |= SliceFlagFramed;
                            if (data.HasBeenBlended) flags |= SliceFlagBlended;
                            writer.Write(flags);

                            writer.Write(MemoryMarshal.AsBytes(data.Types.AsSpan()));
                            writer.Write(MemoryMarshal.AsBytes(data.Walls.AsSpan()));
                            writer.Write(MemoryMarshal.AsBytes(data.Liquids.AsSpan()));
                            writer.Write(MemoryMarshal.AsBytes(data.States.AsSpan()));
                            writer.Write(MemoryMarshal.AsBytes(data.Brightness.AsSpan()));

                            writer.Write(data.Chests.Count);
                            foreach (SerializedChest c in data.Chests)
                            {
                                writer.Write(c.RelX);
                                writer.Write(c.Y);
                                writer.Write(c.Name);
                                TagIO.Write(c.ItemsTag, writer);
                            }

                            writer.Write(data.Signs.Count);
                            foreach (SerializedSign s in data.Signs)
                            {
                                writer.Write(s.RelX);
                                writer.Write(s.Y);
                                writer.Write(s.Text);
                            }

                            // v4 universal TileEntities
                            writer.Write(data.TileEntities.Count);
                            foreach (SerializedTileEntity te in data.TileEntities)
                            {
                                writer.Write(te.IsModded);
                                writer.Write(te.VanillaType);
                                writer.Write(te.ModEntityFullName ?? string.Empty);
                                writer.Write(te.RelX);
                                writer.Write(te.Y);

                                byte[] extra = te.ExtraBytes ?? Array.Empty<byte>();
                                writer.Write(extra.Length);
                                if (extra.Length > 0)
                                    writer.Write(extra);

                                bool hasModData = te.ModData != null && te.ModData.Count > 0;
                                writer.Write(hasModData);
                                if (hasModData)
                                    TagIO.Write(te.ModData, writer);
                            }

                            // v5 capture origin + per-slice ModTile/ModWall string palettes
                            writer.Write(data.SavedStartX);

                            writer.Write(data.TilePalette.Count);
                            foreach (var entry in data.TilePalette)
                            {
                                writer.Write(entry.Id);
                                writer.Write(entry.FullName ?? string.Empty);
                            }

                            writer.Write(data.WallPalette.Count);
                            foreach (var entry in data.WallPalette)
                            {
                                writer.Write(entry.Id);
                                writer.Write(entry.FullName ?? string.Empty);
                            }
                        }

                        writtenBytes = fs.Length;
                    }

                    File.Move(tmpPath, path, overwrite: true);
                    SliceDiskSizes[globalSlice] = writtenBytes;
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }
        }

        private static SliceData ReadSliceFromDisk(int globalSlice, string path)
        {
            object fileLock = SliceFileLocks.GetOrAdd(globalSlice, _ => new object());
            lock (fileLock)
            {
                if (!File.Exists(path))
                    return null;

                int count = SliceWidth * WindowHeight;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var deflate = new DeflateStream(fs, CompressionMode.Decompress);
                using var reader = new BinaryReader(deflate);

                int version = reader.ReadInt32();
                bool isFramed;
                bool hasBeenBlended = false;

                if (version >= 4)
                {
                    byte flags = reader.ReadByte();
                    isFramed = (flags & SliceFlagFramed) != 0;
                    hasBeenBlended = (flags & SliceFlagBlended) != 0;
                }
                else
                {
                    isFramed = version >= 2;
                }

                SliceData data = RentSliceData(count, isFramed, hasBeenBlended);

                deflate.ReadExactly(MemoryMarshal.AsBytes(data.Types.AsSpan()));
                deflate.ReadExactly(MemoryMarshal.AsBytes(data.Walls.AsSpan()));
                deflate.ReadExactly(MemoryMarshal.AsBytes(data.Liquids.AsSpan()));
                deflate.ReadExactly(MemoryMarshal.AsBytes(data.States.AsSpan()));
                deflate.ReadExactly(MemoryMarshal.AsBytes(data.Brightness.AsSpan()));

                int chestCount = reader.ReadInt32();
                for (int i = 0; i < chestCount; i++)
                {
                    int relX = reader.ReadInt32();
                    int y = reader.ReadInt32();
                    string name = reader.ReadString();
                    TagCompound itemsTag = TagIO.Read(reader);
                    data.Chests.Add(new SerializedChest(relX, y, name, itemsTag));
                }

                int signCount = reader.ReadInt32();
                for (int i = 0; i < signCount; i++)
                {
                    int relX = reader.ReadInt32();
                    int y = reader.ReadInt32();
                    string text = reader.ReadString();
                    data.Signs.Add(new SerializedSign(relX, y, text));
                }

                if (version == 3)
                {
                    int pylonCount = reader.ReadInt32();
                    for (int i = 0; i < pylonCount; i++)
                    {
                        int relX = reader.ReadInt32();
                        int y = reader.ReadInt32();
                        byte pylonType = reader.ReadByte();
                        string modPylonFullName = reader.ReadString();
                        data.LegacyPylons.Add(new SerializedPylon(relX, y, pylonType, modPylonFullName));
                    }
                }
                else if (version >= 4)
                {
                    int teCount = reader.ReadInt32();
                    for (int i = 0; i < teCount; i++)
                    {
                        bool isModded = reader.ReadBoolean();
                        byte vanillaType = reader.ReadByte();
                        string modFullName = reader.ReadString();
                        int relX = reader.ReadInt32();
                        short y = reader.ReadInt16();

                        int extraLen = reader.ReadInt32();
                        byte[] extraBytes = extraLen > 0 ? reader.ReadBytes(extraLen) : Array.Empty<byte>();

                        bool hasModData = reader.ReadBoolean();
                        TagCompound modData = hasModData ? TagIO.Read(reader) : null;

                        data.TileEntities.Add(new SerializedTileEntity
                        {
                            IsModded = isModded,
                            VanillaType = vanillaType,
                            ModEntityFullName = modFullName,
                            RelX = relX,
                            Y = y,
                            ExtraBytes = extraBytes,
                            ModData = modData
                        });
                    }
                }

                if (version >= 5)
                {
                    data.SavedStartX = reader.ReadInt32();

                    int tilePaletteCount = reader.ReadInt32();
                    for (int i = 0; i < tilePaletteCount; i++)
                    {
                        ushort savedId = reader.ReadUInt16();
                        string fullName = reader.ReadString();
                        data.TilePalette.Add((savedId, fullName));
                    }

                    int wallPaletteCount = reader.ReadInt32();
                    for (int i = 0; i < wallPaletteCount; i++)
                    {
                        ushort savedId = reader.ReadUInt16();
                        string fullName = reader.ReadString();
                        data.WallPalette.Add((savedId, fullName));
                    }
                }

                ApplyModPalettesOnLoad(data, version);
                data.PalettesPopulated = version >= 5;

                return data;
            }
        }

        private static void CopyRegionFromTilemap<T>(int startX, T[] dest) where T : unmanaged, ITileData
        {
            for (int dx = 0; dx < SliceWidth; dx++)
            {
                var src = MemoryMarshal.CreateSpan(ref Main.tile[startX + dx, 0].Get<T>(), WindowHeight);
                src.CopyTo(dest.AsSpan(dx * WindowHeight, WindowHeight));
            }
        }

        private static void CopyRegionToTilemap<T>(int startX, T[] src) where T : unmanaged, ITileData
        {
            for (int dx = 0; dx < SliceWidth; dx++)
            {
                var dst = MemoryMarshal.CreateSpan(ref Main.tile[startX + dx, 0].Get<T>(), WindowHeight);
                src.AsSpan(dx * WindowHeight, WindowHeight).CopyTo(dst);
            }
        }

        private static void RemoveObjectsInTileRange(int minX, int maxX)
        {
            for (int i = 0; i < Main.maxChests; i++)
            {
                Chest c = Main.chest[i];
                if (c != null && c.x >= minX && c.x < maxX)
                    Main.chest[i] = null;
            }

            for (int i = 0; i < Sign.maxSigns; i++)
            {
                Sign s = Main.sign[i];
                if (s != null && s.x >= minX && s.x < maxX)
                    Main.sign[i] = null;
            }

            lock (TileEntity.EntityCreationLock)
            {
                var toRemove = new List<TileEntity>();
                foreach (TileEntity te in TileEntity.ByID.Values)
                {
                    if (te.Position.X >= minX && te.Position.X < maxX)
                        toRemove.Add(te);
                }

                foreach (TileEntity te in toRemove)
                {
                    TileEntity.ByID.Remove(te.ID);
                    TileEntity.ByPosition.Remove(te.Position);
                }
            }
        }

        private static void ClearClusterRangeTilesAndObjects(int minX, int maxX, bool preserveEntities = false)
        {
            minX = Math.Clamp(minX, 0, WindowWidth);
            maxX = Math.Clamp(maxX, minX, WindowWidth);

            RemoveObjectsInTileRange(minX, maxX);

            if (!preserveEntities)
            {
                float minPix = minX * 16f;
                float maxPix = maxX * 16f;

                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    NPC npc = Main.npc[i];
                    if (npc.active && !npc.townNPC && npc.Center.X >= minPix && npc.Center.X < maxPix)
                        npc.active = false;
                }

                for (int i = 0; i < Main.maxProjectiles; i++)
                {
                    Projectile proj = Main.projectile[i];
                    if (proj.active && proj.Center.X >= minPix && proj.Center.X < maxPix)
                        proj.active = false;
                }

                for (int i = 0; i < Main.maxItems; i++)
                {
                    Item item = Main.item[i];
                    if (item.active && item.Center.X >= minPix && item.Center.X < maxPix)
                        item.active = false;
                }
            }

            for (int x = minX; x < maxX; x++)
            {
                for (int y = 0; y < WindowHeight; y++)
                    Main.tile[x, y].ClearEverything();
            }
        }

        private static void ClearActiveWindowObjects()
        {
            Array.Clear(Main.chest, 0, Main.chest.Length);
            Array.Clear(Main.sign, 0, Main.sign.Length);
            lock (TileEntity.EntityCreationLock)
            {
                TileEntity.ByID.Clear();
                TileEntity.ByPosition.Clear();
            }
            Main.tile.ClearEverything();
        }

        private sealed class SliceData
        {
            public readonly TileTypeData[] Types;
            public readonly WallTypeData[] Walls;
            public readonly LiquidData[] Liquids;
            public readonly TileWallWireStateData[] States;
            public readonly TileWallBrightnessInvisibilityData[] Brightness;
            public readonly List<SerializedChest> Chests = new();
            public readonly List<SerializedSign> Signs = new();
            public readonly List<SerializedTileEntity> TileEntities = new();
            public readonly List<SerializedPylon> LegacyPylons = new();
            public readonly List<(ushort Id, string FullName)> TilePalette = new();
            public readonly List<(ushort Id, string FullName)> WallPalette = new();
            public bool IsFramed;
            public bool HasBeenBlended;
            public int SavedStartX;
            public bool PalettesPopulated;

            public SliceData(int count, bool isFramed, bool hasBeenBlended = false, int savedStartX = -1)
            {
                Types = new TileTypeData[count];
                Walls = new WallTypeData[count];
                Liquids = new LiquidData[count];
                States = new TileWallWireStateData[count];
                Brightness = new TileWallBrightnessInvisibilityData[count];
                IsFramed = isFramed;
                HasBeenBlended = hasBeenBlended;
                SavedStartX = savedStartX;
            }

            public void ResetForReuse(bool isFramed, bool hasBeenBlended, int savedStartX)
            {
                Chests.Clear();
                Signs.Clear();
                TileEntities.Clear();
                LegacyPylons.Clear();
                TilePalette.Clear();
                WallPalette.Clear();
                IsFramed = isFramed;
                HasBeenBlended = hasBeenBlended;
                SavedStartX = savedStartX;
                PalettesPopulated = false;
            }
        }

        private sealed class SerializedTileEntity
        {
            public bool IsModded;
            public byte VanillaType;
            public string ModEntityFullName = string.Empty;
            public int RelX;
            public short Y;
            public byte[] ExtraBytes = Array.Empty<byte>();
            public TagCompound ModData;
        }

        private readonly record struct SerializedChest(int RelX, int Y, string Name, TagCompound ItemsTag);
        private readonly record struct SerializedSign(int RelX, int Y, string Text);
        internal readonly record struct SerializedPylon(int RelX, int Y, byte PylonType, string ModPylonFullName);
    }
}
