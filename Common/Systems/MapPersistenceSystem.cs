using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Client-side & Singleplayer persistent fog-of-war cache for Main.Map.
    /// Saves explored MapTile columns per character & world slice so Pylons, Beds, /tp, and cluster shifts
    /// never wipe explored continents from the player's map.
    /// </summary>
    public static class MapPersistenceSystem
    {
        private const int MaxCachedMapSlices = 64;
        private const int MaxPooledMapBuffers = 16;
        private const int ProgressiveHalfWidth = 240;
        private const int ProgressiveHalfHeight = 180;
        private const int ProgressiveColumnsPerFrame = 200;

        private static readonly FieldInfo MapColorLookupField = typeof(MapHelper).GetField(
            "colorLookup", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo MapModPositionField = typeof(MapHelper).GetField(
            "modPosition", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        private static int GetColorLookupLength()
        {
            return (MapColorLookupField?.GetValue(null) as Array)?.Length ?? 0;
        }

        private static int GetModMapPosition()
        {
            return MapModPositionField?.GetValue(null) is ushort pos ? pos : int.MaxValue;
        }

        private readonly record struct PendingWriteEntry(string FilePath, MapTile[] Data);

        private static readonly ConcurrentDictionary<int, MapTile[]> MapSliceCache = new();
        private static readonly ConcurrentDictionary<int, PendingWriteEntry> PendingWrites = new();
        private static readonly ConcurrentQueue<int> WriteQueue = new();
        private static readonly ConcurrentDictionary<int, byte> PrefetchInFlight = new();
        private static readonly ConcurrentDictionary<int, byte> SanitizedSlices = new();
        private static readonly ConcurrentBag<MapTile[]> MapBufferPool = new();
        private static readonly ConcurrentDictionary<int, object> FileLocks = new();
        private static readonly object WorkerLock = new();
        private static Task _workerTask = Task.CompletedTask;
        private static bool _workerRunning;
        private static string _cachedDirKey;
        private static string _cachedDirPath;
        private static bool _dirCreated;
        private static int _worldGeneration;

        // Progressive map render-target rebuild cursor (eliminates 30-120ms full-map redraw spikes on treadmill shifts)
        private static bool _progressiveRebuildActive;
        private static int _progressiveNextX;
        private static int _progressiveEndX;
        private static int _progressiveSkipMinX;
        private static int _progressiveSkipMaxX;
        private static int _progressiveSkipMinY;
        private static int _progressiveSkipMaxY;

        public static bool HasPendingProgressiveRebuild => _progressiveRebuildActive;

        public static void Clear()
        {
            Interlocked.Increment(ref _worldGeneration);
            FlushPendingWrites();
            MapSliceCache.Clear();
            PendingWrites.Clear();
            while (WriteQueue.TryDequeue(out _)) { }
            PrefetchInFlight.Clear();
            SanitizedSlices.Clear();
            while (MapBufferPool.TryTake(out _)) { }
            FileLocks.Clear();
            _cachedDirKey = null;
            _cachedDirPath = null;
            _dirCreated = false;
            _progressiveRebuildActive = false;
        }

        private static MapTile[] RentMapBuffer(int length)
        {
            while (MapBufferPool.TryTake(out MapTile[] pooled))
            {
                if (pooled != null && pooled.Length == length)
                    return pooled;
            }
            return new MapTile[length];
        }

        private static void ReturnMapBufferToPool(MapTile[] buffer)
        {
            if (buffer != null && MapBufferPool.Count < MaxPooledMapBuffers)
                MapBufferPool.Add(buffer);
        }

        private static string GetMapCacheDirectory()
        {
            string playerName = Main.ActivePlayerFileData?.Name ?? Main.LocalPlayer?.name ?? "default";
            string worldKey = $"world_{Main.worldID}_{unchecked((uint)InfinityWorldSystem.MasterSeed):X8}";
            string combinedKey = $"{playerName}|{worldKey}";

            if (_cachedDirKey == combinedKey && !string.IsNullOrEmpty(_cachedDirPath))
                return _cachedDirPath;

            string safePlayer = SanitizePathSegment(playerName);
            _cachedDirKey = combinedKey;
            _cachedDirPath = Path.Combine(Main.PlayerPath, "InfinityMapCache", safePlayer, worldKey);
            _dirCreated = false;
            return _cachedDirPath;
        }

        private static string SanitizePathSegment(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return "default";

            char[] invalid = Path.GetInvalidFileNameChars();
            char[] buf = input.ToCharArray();
            for (int i = 0; i < buf.Length; i++)
            {
                if (Array.IndexOf(invalid, buf[i]) >= 0)
                    buf[i] = '_';
            }
            return new string(buf).Trim();
        }

        private static string GetMapSlicePath(int globalSlice)
        {
            return Path.Combine(GetMapCacheDirectory(), $"map_{globalSlice:D5}.bin");
        }

        public static void SaveActiveClusterMap(WorldCluster cluster)
        {
            if (Main.dedServ || Main.Map == null || !InfinityWorldSystem.IsInfinityWorld || cluster == null || !cluster.Active)
                return;

            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                SaveMapSlice(cluster.GetGlobalSliceAtOffset(offset), cluster.LocalStartSlice + offset);
            }
        }

        public static void LoadActiveClusterMap(WorldCluster cluster)
        {
            if (Main.dedServ || Main.Map == null || !InfinityWorldSystem.IsInfinityWorld)
                return;

            Main.Map.Clear();

            if (cluster == null || !cluster.Active)
                return;

            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                LoadMapSlice(cluster.GetGlobalSliceAtOffset(offset), cluster.LocalStartSlice + offset);
            }

            if (Main.mapFullscreen)
                RebuildMapRenderTargets();
            else
                BeginProgressiveMapRebuild(Main.LocalPlayer);
        }

        /// <summary>
        /// Fast shift-frame map update: clears GPU map targets (~0.05ms) and immediately re-rasterizes ONLY
        /// the ~480x360 viewport around the player (~0.3ms) so Minimap &amp; Overlay Map stay pixel-perfect
        /// with zero stutter, while the remaining slices fill incrementally at 1 slice/frame in PostUpdateWorld.
        /// </summary>
        public static void BeginProgressiveMapRebuild(Player focusPlayer)
        {
            if (Main.dedServ || Main.Map == null || !Main.mapEnabled)
                return;

            if (Main.mapFullscreen || focusPlayer == null || !focusPlayer.active)
            {
                RebuildMapRenderTargets();
                return;
            }

            int width = Math.Min(InfinityWorldSystem.WindowWidth, Main.maxTilesX);
            int height = Math.Min(InfinityWorldSystem.WindowHeight, Main.maxTilesY);
            if (width <= 0 || height <= 0)
                return;

            int centerX = Math.Clamp((int)(focusPlayer.Center.X / 16f), 0, width - 1);
            int centerY = Math.Clamp((int)(focusPlayer.Center.Y / 16f), 0, height - 1);

            int localMinX = Math.Clamp(centerX - ProgressiveHalfWidth, 0, width - 1);
            int localMaxX = Math.Clamp(centerX + ProgressiveHalfWidth, localMinX, width - 1);
            int localMinY = Math.Clamp(centerY - ProgressiveHalfHeight, 0, height - 1);
            int localMaxY = Math.Clamp(centerY + ProgressiveHalfHeight, localMinY, height - 1);

            MarkMapRegionChanged(localMinX, localMaxX, localMinY, localMaxY, width, height);

            Main.clearMap = true;
            Main.loadMap = false;
            Main.loadMapLock = false;
            Main.refreshMap = false;
            Main.updateMap = true;
            Main.mapMinX = localMinX;
            Main.mapMaxX = localMaxX;
            Main.mapMinY = localMinY;
            Main.mapMaxY = localMaxY;

            int rangeStartX = 0;
            int rangeEndX = width - 1;
            if (InfinityWorldSystem.IsSplitMode)
            {
                WorldCluster activeCluster = InfinityWorldSystem.GetClusterForPlayer(focusPlayer);
                if (activeCluster != null && activeCluster.Active)
                {
                    rangeStartX = Math.Clamp(activeCluster.LocalStartX, 0, width - 1);
                    rangeEndX = Math.Clamp(activeCluster.LocalEndX - 1, rangeStartX, width - 1);
                }
            }

            _progressiveRebuildActive = true;
            _progressiveNextX = rangeStartX;
            _progressiveEndX = rangeEndX;
            _progressiveSkipMinX = localMinX;
            _progressiveSkipMaxX = localMaxX;
            _progressiveSkipMinY = localMinY;
            _progressiveSkipMaxY = localMaxY;
        }

        /// <summary>
        /// Advances progressive GPU map target fill by 1 slice (~200 columns, &lt;0.5ms) per frame.
        /// If the player opens the fullscreen map, finishes immediately so the whole map is visible.
        /// </summary>
        public static void TickProgressiveMapRebuild()
        {
            if (!_progressiveRebuildActive || Main.dedServ || Main.Map == null || !Main.mapEnabled)
            {
                _progressiveRebuildActive = false;
                return;
            }

            if (Main.mapFullscreen)
            {
                RebuildMapRenderTargets();
                return;
            }

            // Wait if Main.DrawToMap hasn't consumed the previous update slice yet
            if (Main.updateMap)
                return;

            int width = Math.Min(InfinityWorldSystem.WindowWidth, Main.maxTilesX);
            int height = Math.Min(InfinityWorldSystem.WindowHeight, Main.maxTilesY);
            if (_progressiveNextX > _progressiveEndX || _progressiveNextX >= width)
            {
                _progressiveRebuildActive = false;
                return;
            }

            int startX = _progressiveNextX;
            int endX = Math.Min(_progressiveEndX, Math.Min(width - 1, startX + ProgressiveColumnsPerFrame - 1));
            _progressiveNextX = endX + 1;

            bool anyMarked = MarkMapRegionChanged(startX, endX, 0, height - 1, width, height,
                skipMinX: _progressiveSkipMinX, skipMaxX: _progressiveSkipMaxX,
                skipMinY: _progressiveSkipMinY, skipMaxY: _progressiveSkipMaxY);

            if (anyMarked)
            {
                Main.mapMinX = startX;
                Main.mapMaxX = endX;
                Main.mapMinY = 0;
                Main.mapMaxY = height - 1;
                Main.updateMap = true;
            }

            if (_progressiveNextX > _progressiveEndX || _progressiveNextX >= width)
                _progressiveRebuildActive = false;
        }

        private static bool MarkMapRegionChanged(
            int minX, int maxX, int minY, int maxY, int width, int height,
            int skipMinX = -1, int skipMaxX = -1, int skipMinY = -1, int skipMaxY = -1)
        {
            int colorLookupLen = GetColorLookupLength();
            bool anyExplored = false;

            if (InfinityWorldSystem.TryGetMapTilesArray(out MapTile[,] mapTiles)
                && mapTiles.GetLength(0) >= width
                && mapTiles.GetLength(1) >= height)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    bool inSkipX = x >= skipMinX && x <= skipMaxX;
                    Span<MapTile> col = MemoryMarshal.CreateSpan(ref mapTiles[x, 0], height);
                    for (int y = minY; y <= maxY; y++)
                    {
                        if (inSkipX && y >= skipMinY && y <= skipMaxY)
                            continue;

                        ref MapTile mt = ref col[y];
                        if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                            mt = MapTile.Create(0, mt.Light, 0);

                        bool explored = mt.Light > 0;
                        mt.IsChanged = explored;
                        if (explored)
                            anyExplored = true;
                    }
                }
            }
            else
            {
                for (int x = minX; x <= maxX; x++)
                {
                    bool inSkipX = x >= skipMinX && x <= skipMaxX;
                    for (int y = minY; y <= maxY; y++)
                    {
                        if (inSkipX && y >= skipMinY && y <= skipMaxY)
                            continue;

                        MapTile mt = Main.Map[x, y];
                        bool clamped = false;
                        if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                        {
                            mt = MapTile.Create(0, mt.Light, 0);
                            clamped = true;
                        }
                        bool explored = mt.Light > 0;
                        if (explored)
                            anyExplored = true;
                        if (clamped || mt.IsChanged != explored)
                        {
                            mt.IsChanged = explored;
                            Main.Map.SetTile(x, y, ref mt);
                        }
                    }
                }
            }

            return anyExplored;
        }

        /// <summary>
        /// Clears Terraria's GPU map render targets and marks every explored MapTile (Light > 0)
        /// as changed so unexplored slices are guaranteed to render solid black on the minimap,
        /// overlay map, and fullscreen map while preserving all explored tiles.
        /// </summary>
        public static void RebuildMapRenderTargets()
        {
            _progressiveRebuildActive = false;
            if (Main.dedServ || Main.Map == null || !Main.mapEnabled)
                return;

            int width = Math.Min(InfinityWorldSystem.WindowWidth, Main.maxTilesX);
            int height = Math.Min(InfinityWorldSystem.WindowHeight, Main.maxTilesY);
            int colorLookupLen = GetColorLookupLength();

            if (InfinityWorldSystem.TryGetMapTilesArray(out MapTile[,] mapTiles)
                && mapTiles.GetLength(0) >= width
                && mapTiles.GetLength(1) >= height)
            {
                int dim1 = mapTiles.GetLength(1);
                if (dim1 == height)
                {
                    Span<MapTile> span = MemoryMarshal.CreateSpan(ref mapTiles[0, 0], width * height);
                    for (int i = 0; i < span.Length; i++)
                    {
                        ref MapTile mt = ref span[i];
                        if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                            mt = MapTile.Create(0, mt.Light, 0);
                        mt.IsChanged = mt.Light > 0;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        Span<MapTile> col = MemoryMarshal.CreateSpan(ref mapTiles[x, 0], height);
                        for (int y = 0; y < height; y++)
                        {
                            ref MapTile mt = ref col[y];
                            if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                                mt = MapTile.Create(0, mt.Light, 0);
                            mt.IsChanged = mt.Light > 0;
                        }
                    }
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    for (int y = 0; y < height; y++)
                    {
                        MapTile mt = Main.Map[x, y];
                        bool clamped = false;
                        if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                        {
                            mt = MapTile.Create(0, mt.Light, 0);
                            clamped = true;
                        }
                        bool explored = mt.Light > 0;
                        if (clamped || mt.IsChanged != explored)
                        {
                            mt.IsChanged = explored;
                            Main.Map.SetTile(x, y, ref mt);
                        }
                    }
                }
            }

            Main.clearMap = true;
            Main.loadMap = true;
            Main.loadMapLastX = 0;
            Main.loadMapLock = false;
            Main.updateMap = true;
            Main.refreshMap = true;
            Main.mapMinX = 0;
            Main.mapMaxX = Math.Max(0, width - 1);
            Main.mapMinY = 0;
            Main.mapMaxY = Math.Max(0, height - 1);
            Main.sectionManager?.ClearMapDraw();
        }

        public static void SaveMapSlice(int globalSlice, int localSlice)
        {
            if (Main.dedServ || Main.Map == null || !InfinityWorldSystem.IsInfinityWorld)
                return;

            if (globalSlice < 0 || globalSlice >= InfinityWorldSystem.TotalSlices)
                return;

            int startX = localSlice * InfinityWorldSystem.SliceWidth;
            int width = InfinityWorldSystem.SliceWidth;
            int height = InfinityWorldSystem.WindowHeight;
            if (startX < 0 || startX + width > InfinityWorldSystem.WindowWidth)
                return;

            MapTile[] buffer;

            if (InfinityWorldSystem.TryGetMapTilesArray(out MapTile[,] mapTiles)
                && mapTiles.GetLength(0) >= startX + width
                && mapTiles.GetLength(1) >= height)
            {
                // Scan first so completely unexplored slices never allocate a 1.92 MB LOH buffer!
                if (!HasAnyExploredTile(mapTiles, startX, width, height))
                    return;

                buffer = RentMapBuffer(width * height);
                int dim1 = mapTiles.GetLength(1);
                if (dim1 == height)
                {
                    MemoryMarshal.CreateSpan(ref mapTiles[startX, 0], width * height).CopyTo(buffer);
                }
                else
                {
                    for (int dx = 0; dx < width; dx++)
                        MemoryMarshal.CreateSpan(ref mapTiles[startX + dx, 0], height).CopyTo(buffer.AsSpan(dx * height, height));
                }
            }
            else
            {
                bool anyExplored = false;
                for (int dx = 0; dx < width && !anyExplored; dx++)
                {
                    int srcX = startX + dx;
                    for (int y = 0; y < height; y++)
                    {
                        if (Main.Map[srcX, y].Light > 0)
                        {
                            anyExplored = true;
                            break;
                        }
                    }
                }

                if (!anyExplored)
                    return;

                buffer = RentMapBuffer(width * height);
                int idx = 0;
                for (int dx = 0; dx < width; dx++)
                {
                    int srcX = startX + dx;
                    for (int y = 0; y < height; y++)
                        buffer[idx++] = Main.Map[srcX, y];
                }
            }

            // Snapshot resolved path on the main thread so background writes can never race with ClearWorld()
            string targetPath = GetMapSlicePath(globalSlice);
            MapSliceCache[globalSlice] = buffer;
            SanitizedSlices[globalSlice] = 1;
            PendingWrites[globalSlice] = new PendingWriteEntry(targetPath, buffer);
            WriteQueue.Enqueue(globalSlice);
            StartWorkerIfNeeded();
            TrimCache(globalSlice);
        }

        /// <summary>
        /// Asynchronously decompresses an upcoming map slice into RAM cache ahead of a treadmill shift,
        /// eliminating synchronous DeflateStream disk reads on the main thread during shifts.
        /// </summary>
        public static void PrefetchMapSliceAsync(int globalSlice)
        {
            if (Main.dedServ || !InfinityWorldSystem.IsInfinityWorld)
                return;

            if (globalSlice < 0 || globalSlice >= InfinityWorldSystem.TotalSlices)
                return;

            if (PendingWrites.ContainsKey(globalSlice) || MapSliceCache.ContainsKey(globalSlice))
                return;

            string path = GetMapSlicePath(globalSlice);
            if (!File.Exists(path))
                return;

            if (!PrefetchInFlight.TryAdd(globalSlice, 1))
                return;

            int gen = Volatile.Read(ref _worldGeneration);
            int expectedLen = InfinityWorldSystem.SliceWidth * InfinityWorldSystem.WindowHeight;
            Task.Run(() =>
            {
                try
                {
                    MapTile[] data = ReadFromDisk(globalSlice, path, expectedLen);
                    if (data != null && (Volatile.Read(ref _worldGeneration) != gen || !MapSliceCache.TryAdd(globalSlice, data)))
                        ReturnMapBufferToPool(data);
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

        private static bool HasAnyExploredTile(MapTile[,] mapTiles, int startX, int width, int height)
        {
            for (int dx = 0; dx < width; dx++)
            {
                int srcX = startX + dx;
                for (int y = 0; y < height; y++)
                {
                    if (mapTiles[srcX, y].Light > 0)
                        return true;
                }
            }
            return false;
        }

        public static void LoadMapSlice(int globalSlice, int localSlice)
        {
            if (Main.dedServ || Main.Map == null || !InfinityWorldSystem.IsInfinityWorld)
                return;

            if (globalSlice < 0 || globalSlice >= InfinityWorldSystem.TotalSlices)
                return;

            int startX = localSlice * InfinityWorldSystem.SliceWidth;
            int width = InfinityWorldSystem.SliceWidth;
            int height = InfinityWorldSystem.WindowHeight;
            if (startX < 0 || startX + width > InfinityWorldSystem.WindowWidth)
                return;

            MapTile[] buffer = null;
            if (PendingWrites.TryGetValue(globalSlice, out PendingWriteEntry pending))
            {
                buffer = pending.Data;
            }
            else if (!MapSliceCache.TryGetValue(globalSlice, out buffer))
            {
                string path = GetMapSlicePath(globalSlice);
                if (File.Exists(path))
                {
                    buffer = ReadFromDisk(globalSlice, path, width * height);
                    if (buffer != null)
                    {
                        MapSliceCache[globalSlice] = buffer;
                        TrimCache(globalSlice);
                    }
                }
            }

            if (buffer == null || buffer.Length != width * height)
            {
                ClearLocalMapSlice(startX, width, height);
                return;
            }

            // Only sanitize slices once when first loaded from disk (skips 240K-480K scan on RAM cache hits)
            if (SanitizedSlices.TryAdd(globalSlice, 1))
                SanitizeLoadedMapBuffer(buffer, startX, width, height);

            if (InfinityWorldSystem.TryGetMapTilesArray(out MapTile[,] mapTiles)
                && mapTiles.GetLength(0) >= startX + width
                && mapTiles.GetLength(1) >= height)
            {
                int dim1 = mapTiles.GetLength(1);
                if (dim1 == height)
                {
                    buffer.AsSpan().CopyTo(MemoryMarshal.CreateSpan(ref mapTiles[startX, 0], width * height));
                }
                else
                {
                    for (int dx = 0; dx < width; dx++)
                        buffer.AsSpan(dx * height, height).CopyTo(MemoryMarshal.CreateSpan(ref mapTiles[startX + dx, 0], height));
                }
            }
            else
            {
                int idx = 0;
                for (int dx = 0; dx < width; dx++)
                {
                    int dstX = startX + dx;
                    for (int y = 0; y < height; y++)
                    {
                        MapTile mt = buffer[idx++];
                        Main.Map.SetTile(dstX, y, ref mt);
                    }
                }
            }
        }

        private static void SanitizeLoadedMapBuffer(MapTile[] buffer, int startX, int width, int height)
        {
            int colorLookupLen = GetColorLookupLength();
            int modPos = GetModMapPosition();
            int threshold = colorLookupLen > 0 ? Math.Min(modPos, colorLookupLen) : modPos;
            if (threshold == int.MaxValue)
                return;

            bool canRefreshFromTiles = Main.netMode != NetmodeID.MultiplayerClient
                && startX >= 0
                && startX + width <= Main.maxTilesX
                && height <= Main.maxTilesY;

            int idx = 0;
            for (int dx = 0; dx < width; dx++)
            {
                int tileX = startX + dx;
                for (int y = 0; y < height; y++, idx++)
                {
                    MapTile mt = buffer[idx];
                    if (mt.Type < threshold)
                        continue;

                    if (mt.Light == 0)
                    {
                        buffer[idx] = default;
                        continue;
                    }

                    if (canRefreshFromTiles)
                    {
                        MapTile refreshed = MapHelper.CreateMapTile(tileX, y, mt.Light);
                        buffer[idx] = (colorLookupLen > 0 && refreshed.Type >= colorLookupLen)
                            ? MapTile.Create(0, mt.Light, 0)
                            : refreshed;
                    }
                    else if (colorLookupLen > 0 && mt.Type >= colorLookupLen)
                    {
                        buffer[idx] = MapTile.Create(0, mt.Light, 0);
                    }
                }
            }
        }

        private static void ClearLocalMapSlice(int startX, int width, int height)
        {
            if (InfinityWorldSystem.TryGetMapTilesArray(out MapTile[,] mapTiles)
                && mapTiles.GetLength(0) >= startX + width
                && mapTiles.GetLength(1) >= height)
            {
                int dim1 = mapTiles.GetLength(1);
                if (dim1 == height)
                {
                    MemoryMarshal.CreateSpan(ref mapTiles[startX, 0], width * height).Clear();
                }
                else
                {
                    for (int dx = 0; dx < width; dx++)
                        MemoryMarshal.CreateSpan(ref mapTiles[startX + dx, 0], height).Clear();
                }
            }
            else
            {
                MapTile empty = default;
                for (int dx = 0; dx < width; dx++)
                {
                    int dstX = startX + dx;
                    for (int y = 0; y < height; y++)
                        Main.Map.SetTile(dstX, y, ref empty);
                }
            }
        }

        public static void FlushPendingWrites()
        {
            Task worker;
            lock (WorkerLock)
            {
                worker = _workerTask;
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

        private static void StartWorkerIfNeeded()
        {
            lock (WorkerLock)
            {
                if (!_workerRunning)
                {
                    _workerRunning = true;
                    _workerTask = Task.Run(DrainWriteQueueLoop);
                }
            }
        }

        private static void DrainWriteQueueLoop()
        {
            while (true)
            {
                DrainWriteQueue();
                lock (WorkerLock)
                {
                    if (WriteQueue.IsEmpty)
                    {
                        _workerRunning = false;
                        return;
                    }
                }
            }
        }

        private static void DrainWriteQueue()
        {
            while (WriteQueue.TryDequeue(out int globalSlice))
            {
                if (!PendingWrites.TryGetValue(globalSlice, out PendingWriteEntry snapshot))
                    continue;

                try
                {
                    WriteToDisk(globalSlice, snapshot.FilePath, snapshot.Data);
                }
                catch (Exception ex)
                {
                    ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Failed to write map slice {globalSlice} to disk: {ex.Message}");
                }
                finally
                {
                    PendingWrites.TryRemove(new KeyValuePair<int, PendingWriteEntry>(globalSlice, snapshot));
                }
            }
        }

        private static void WriteToDisk(int globalSlice, string path, MapTile[] data)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && (!_dirCreated || !Directory.Exists(dir)))
            {
                Directory.CreateDirectory(dir);
                _dirCreated = true;
            }

            string tmp = path + ".tmp";
            object fileLock = FileLocks.GetOrAdd(globalSlice, _ => new object());

            lock (fileLock)
            {
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var deflate = new DeflateStream(fs, CompressionLevel.Fastest))
                    {
                        Span<byte> lenBytes = stackalloc byte[4];
                        BinaryPrimitives.WriteInt32LittleEndian(lenBytes, data.Length);
                        deflate.Write(lenBytes);
                        deflate.Write(MemoryMarshal.AsBytes(data.AsSpan()));
                    }

                    File.Move(tmp, path, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw;
                }
            }
        }

        private static MapTile[] ReadFromDisk(int globalSlice, string path, int expectedLength)
        {
            object fileLock = FileLocks.GetOrAdd(globalSlice, _ => new object());
            lock (fileLock)
            {
                if (!File.Exists(path))
                    return null;

                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var deflate = new DeflateStream(fs, CompressionMode.Decompress);

                    Span<byte> lenBytes = stackalloc byte[4];
                    deflate.ReadExactly(lenBytes);
                    int len = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
                    if (len != expectedLength)
                        return null;

                    MapTile[] data = RentMapBuffer(len);
                    deflate.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
                    return data;
                }
                catch
                {
                    return null;
                }
            }
        }

        private static void TrimCache(int anchorSlice)
        {
            if (MapSliceCache.Count <= MaxCachedMapSlices)
                return;

            var candidates = new List<(int Slice, int Dist)>();
            foreach (int slice in MapSliceCache.Keys)
            {
                if (PendingWrites.ContainsKey(slice))
                    continue;
                candidates.Add((slice, Math.Abs(slice - anchorSlice)));
            }

            candidates.Sort((a, b) => b.Dist.CompareTo(a.Dist));
            int toRemove = MapSliceCache.Count - MaxCachedMapSlices;
            for (int i = 0; i < candidates.Count && toRemove > 0; i++)
            {
                int slice = candidates[i].Slice;
                if (MapSliceCache.TryRemove(slice, out MapTile[] evicted))
                {
                    SanitizedSlices.TryRemove(slice, out _);
                    if (!PendingWrites.ContainsKey(slice))
                        ReturnMapBufferToPool(evicted);
                    toRemove--;
                }
            }
        }
    }
}
