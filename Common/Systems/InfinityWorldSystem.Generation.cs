using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Events;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.WorldBuilding;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        private static int _idlePreGenCooldownTicks;
        private static int _pendingLiveGenStripId = -1;
        private static int _pendingLiveGenDelayTicks;
        private static Action _pendingDeferredTeleport;
        private static int _pendingDeferredTeleportDelayTicks;
        private static bool _suppressGenStartAnnouncement;

        // Reusable strip-generation scratch buffers (avoids 75-302 MB LOH churn per strip)
        private static LiveTileBufferBackup _cachedTileBackup;
        private static Chest[] _scratchChests;
        private static Sign[] _scratchSigns;
        private static NPC[] _scratchNpcs;
        private static Item[] _scratchItems;
        private static Projectile[] _scratchProjs;

        // Pending Pre-Hardmode ore override state consumed by ModifyWorldGenTasks after vanilla "Reset"
        private static bool _pendingAlternatePreHardmodeOres;
        private static int _pendingCopperTier;
        private static int _pendingIronTier;
        private static int _pendingSilverTier;
        private static int _pendingGoldTier;
        private static int _pendingGenCropStartX;
        private static int _pendingGenSliceCount;

        internal static void ReleaseWorldGenScratchBuffers()
        {
            _cachedTileBackup = null;
            _scratchChests = null;
            _scratchSigns = null;
            _scratchNpcs = null;
            _scratchItems = null;
            _scratchProjs = null;
        }

        private static void ApplyPendingPreHardmodeOreOverrides()
        {
            if (!_pendingAlternatePreHardmodeOres)
                return;

            GenVars.copper = _pendingCopperTier;
            GenVars.iron = _pendingIronTier;
            GenVars.silver = _pendingSilverTier;
            GenVars.gold = _pendingGoldTier;

            WorldGen.SavedOreTiers.Copper = _pendingCopperTier;
            WorldGen.SavedOreTiers.Iron = _pendingIronTier;
            WorldGen.SavedOreTiers.Silver = _pendingSilverTier;
            WorldGen.SavedOreTiers.Gold = _pendingGoldTier;
        }

        private static int FindRawTerrainSurfaceY(int x)
        {
            int maxY = Math.Min(Main.maxTilesY - 180, (int)Main.rockLayer + 80);
            for (int y = 40; y < maxY; y++)
            {
                if (Main.tile[x, y].HasTile)
                    return y;
            }

            return Math.Clamp((int)Main.worldSurface - 20, 120, Math.Max(140, Main.maxTilesY - 250));
        }

        private static int ComputeTerrainPassMasterOceanLevelY()
        {
            int width = Main.maxTilesX;
            Span<int> samples = stackalloc int[128];
            int count = 0;

            for (int d = 20; d <= 260 && count < samples.Length; d += 8)
            {
                samples[count++] = FindRawTerrainSurfaceY(d);
                if (count < samples.Length)
                    samples[count++] = FindRawTerrainSurfaceY(width - 1 - d);
            }

            if (count == 0)
                return Math.Clamp((int)(Main.worldSurface * 0.80), 140, Math.Max(150, (int)Main.worldSurface - 25));

            samples.Slice(0, count).Sort();
            int median = samples[count / 2];
            int minY = Math.Max(120, (int)(Main.worldSurface * 0.55));
            int maxY = Math.Min((int)Main.rockLayer - 55, Main.maxTilesY - 300);
            return Math.Clamp(median, minY, Math.Max(minY, maxY));
        }

        private static int GetOceanLevelShelfWidth()
        {
            int maxOceanWaterStart = Math.Max(GenVars.oceanWaterStartRandomMax, GenVars.oceanWaterForcedJungleLength);
            if (maxOceanWaterStart < 200)
                maxOceanWaterStart = 275;
            return Math.Clamp(maxOceanWaterStart + 18, 260, 340);
        }

        /// <summary>
        /// Runs immediately after vanilla's "Terrain" pass (before Sand, Caves, Dungeon, Beaches, and Shimmer exist)
        /// so coastal terrain naturally levels to MasterOceanLevelY with zero underground seams or sliced biomes.
        /// </summary>
        private static void LevelCoastalTerrainAfterTerrainPass()
        {
            int width = Main.maxTilesX;
            int height = Main.maxTilesY;

            if (MasterOceanLevelY <= 0)
                MasterOceanLevelY = ComputeTerrainPassMasterOceanLevelY();

            int minSafeY = Math.Max(110, (int)(Main.worldSurface * 0.50));
            int maxSafeY = Math.Min((int)Main.rockLayer - 50, height - 300);
            if (maxSafeY <= minSafeY)
                return;

            int targetSeaY = Math.Clamp(MasterOceanLevelY, minSafeY, maxSafeY);
            int shelfWidth = GetOceanLevelShelfWidth();
            const int rampWidth = 240;

            bool levelWest = !_isGeneratingStrip || _pendingGenCropStartX == 0;
            bool levelEast = !_isGeneratingStrip || _pendingGenCropStartX + _pendingGenSliceCount * SliceWidth >= width;

            if (levelWest)
                LevelCoastDirtSurface(isEastEdge: false, targetSeaY, shelfWidth, rampWidth, minSafeY, maxSafeY);
            if (levelEast)
                LevelCoastDirtSurface(isEastEdge: true, targetSeaY, shelfWidth, rampWidth, minSafeY, maxSafeY);
        }

        private static void LevelCoastDirtSurface(bool isEastEdge, int targetSeaY, int shelfWidth, int rampWidth, int minSafeY, int maxSafeY)
        {
            int width = Main.maxTilesX;
            int totalSpan = Math.Min(shelfWidth + rampWidth, width / 2 - 40);
            if (totalSpan <= shelfWidth + 20)
                return;

            for (int d = 0; d <= totalSpan; d++)
            {
                int x = isEastEdge ? width - 1 - d : d;
                int origY = FindRawTerrainSurfaceY(x);
                int targetY;

                if (d <= shelfWidth)
                {
                    targetY = targetSeaY;
                }
                else
                {
                    float t = (d - shelfWidth) / (float)rampWidth;
                    t = Math.Clamp(t, 0f, 1f);
                    float s = t * t * (3f - 2f * t);
                    float blended = MathHelper.Lerp(targetSeaY, origY, s);

                    // Ensure a subtle coastal dune lip right past the water so Ocean never spills into lower inland valleys
                    int inlandOffset = d - shelfWidth;
                    if (inlandOffset <= 36)
                    {
                        float dunePhase = MathF.Sin((inlandOffset / 36f) * MathF.PI);
                        float duneCap = targetSeaY - 3f * dunePhase;
                        if (blended > duneCap)
                            blended = duneCap;
                    }

                    targetY = Math.Clamp((int)Math.Round(blended), Math.Max(50, minSafeY - 30), maxSafeY + 30);
                }

                if (targetY > origY)
                {
                    for (int y = origY; y < targetY; y++)
                        Main.tile[x, y].ClearEverything();
                }
                else if (targetY < origY)
                {
                    for (int y = targetY; y <= origY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        tile.HasTile = true;
                        tile.TileType = TileID.Dirt;
                        tile.Slope = SlopeType.Solid;
                        tile.IsHalfBlock = false;
                        tile.IsActuated = false;
                        tile.LiquidAmount = 0;
                    }
                }
            }
        }

        /// <summary>
        /// Runs immediately before vanilla's "Beaches" pass so the exact columns where vanilla samples
        /// GenVars.shellStartYLeft / shellStartYRight remain pinned at MasterOceanLevelY even if earlier
        /// passes (Dunes, Sand Patches, Tunnels) nudged the beach surface by a few tiles.
        /// </summary>
        private static void PinOceanShelfBeforeBeaches()
        {
            if (MasterOceanLevelY <= 0)
                return;

            int width = Main.maxTilesX;
            int height = Main.maxTilesY;
            int minSafeY = Math.Max(110, (int)(Main.worldSurface * 0.50));
            int maxSafeY = Math.Min((int)Main.rockLayer - 50, height - 300);
            if (maxSafeY <= minSafeY)
                return;

            int targetSeaY = Math.Clamp(MasterOceanLevelY, minSafeY, maxSafeY);
            int shelfWidth = GetOceanLevelShelfWidth() - 4;

            bool pinWest = !_isGeneratingStrip || _pendingGenCropStartX == 0;
            bool pinEast = !_isGeneratingStrip || _pendingGenCropStartX + _pendingGenSliceCount * SliceWidth >= width;

            if (pinWest)
                PinSingleCoastBeforeBeaches(isEastEdge: false, targetSeaY, shelfWidth);
            if (pinEast)
                PinSingleCoastBeforeBeaches(isEastEdge: true, targetSeaY, shelfWidth);
        }

        private static void PinSingleCoastBeforeBeaches(bool isEastEdge, int targetSeaY, int shelfWidth)
        {
            int width = Main.maxTilesX;
            int clearTop = Math.Max(42, targetSeaY - 40);
            int fillBottom = Math.Min(Main.maxTilesY - 120, targetSeaY + 12);

            for (int d = 0; d <= shelfWidth; d++)
            {
                int x = isEastEdge ? width - 1 - d : d;

                for (int y = clearTop; y < targetSeaY; y++)
                {
                    Tile tile = Main.tile[x, y];
                    if (IsProtectedTile(tile))
                        continue;

                    ClearTileGeometry(tile);
                    tile.WallType = WallID.None;
                    tile.LiquidAmount = 0;
                }

                for (int y = targetSeaY; y <= fillBottom; y++)
                {
                    Tile tile = Main.tile[x, y];
                    if (tile.HasTile || IsProtectedTile(tile))
                        continue;

                    tile.HasTile = true;
                    tile.TileType = TileID.Sand;
                    tile.Slope = SlopeType.Solid;
                    tile.IsHalfBlock = false;
                    tile.IsActuated = false;
                    tile.LiquidAmount = 0;
                }
            }

            // Feather the 20 tiles right past shelfWidth so Dunes/Sand Patches don't leave a micro-step
            const int feather = 20;
            for (int i = 1; i <= feather; i++)
            {
                int x = isEastEdge ? width - 1 - (shelfWidth + i) : shelfWidth + i;
                int origY = FindNaturalSurfaceY(x);
                float t = i / (float)(feather + 1);
                float s = t * t * (3f - 2f * t);
                int targetY = (int)Math.Round(MathHelper.Lerp(targetSeaY, origY, s));

                if (targetY > origY)
                {
                    for (int y = origY; y < targetY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                            continue;

                        ClearTileGeometry(tile);
                        tile.WallType = WallID.None;
                        tile.LiquidAmount = 0;
                    }
                }
                else if (targetY < origY)
                {
                    for (int y = targetY; y <= origY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                            continue;

                        tile.HasTile = true;
                        tile.TileType = TileID.Sand;
                        tile.Slope = SlopeType.Solid;
                        tile.IsHalfBlock = false;
                        tile.IsActuated = false;
                        tile.LiquidAmount = 0;
                    }
                }
            }
        }

        public static int QueuePreGenStrips(int newCountPerSide, bool includeLeft, bool includeRight, int centerGlobalX, out int alreadyExisted, out int alreadyQueued)
        {
            alreadyExisted = 0;
            alreadyQueued = 0;
            int centerStrip = GetStripId(Math.Clamp(centerGlobalX, 0, TotalWorldWidth - 1) / SliceWidth);

            var queuedSet = new HashSet<int>(PreGenStripQueue);
            var rightNew = new List<int>(includeRight ? newCountPerSide : 0);
            var leftNew = new List<int>(includeLeft ? newCountPerSide : 0);

            if (includeRight)
            {
                for (int s = centerStrip + 1; s <= LastStripId && rightNew.Count < newCountPerSide; s++)
                {
                    if (IsStripAlreadyOnDisk(s))
                    {
                        alreadyExisted++;
                        continue;
                    }
                    if (!queuedSet.Add(s))
                    {
                        alreadyQueued++;
                        continue;
                    }
                    rightNew.Add(s);
                }
            }

            if (includeLeft)
            {
                for (int s = centerStrip - 1; s >= 0 && leftNew.Count < newCountPerSide; s--)
                {
                    if (IsStripAlreadyOnDisk(s))
                    {
                        alreadyExisted++;
                        continue;
                    }
                    if (!queuedSet.Add(s))
                    {
                        alreadyQueued++;
                        continue;
                    }
                    leftNew.Add(s);
                }
            }

            // Interleave right & left closest-first so both sides grow evenly
            var toQueue = new List<int>(rightNew.Count + leftNew.Count + 1);
            if (centerStrip >= 0 && centerStrip <= LastStripId && !IsStripAlreadyOnDisk(centerStrip) && queuedSet.Add(centerStrip))
                toQueue.Add(centerStrip);

            int maxLen = Math.Max(rightNew.Count, leftNew.Count);
            for (int i = 0; i < maxLen; i++)
            {
                if (i < rightNew.Count)
                    toQueue.Add(rightNew[i]);
                if (i < leftNew.Count)
                    toQueue.Add(leftNew[i]);
            }

            if (toQueue.Count == 0)
                return 0;

            if (PreGenStripQueue.Count == 0)
            {
                _preGenTotalQueued = 0;
                _preGenCompleted = 0;
                _preGenStopwatch = Stopwatch.StartNew();
            }

            foreach (int stripId in toQueue)
            {
                PreGenStripQueue.Enqueue(stripId);
                _preGenTotalQueued++;
            }

            _preGenCooldownTicks = 2;
            return toQueue.Count;
        }

        public static bool CancelPreGen(bool notify)
        {
            int remaining = PreGenStripQueue.Count;
            PreGenStripQueue.Clear();
            _preGenTotalQueued = 0;
            _preGenCompleted = 0;
            _preGenStopwatch?.Stop();

            if (notify && remaining > 0)
            {
                StripMetadataSystem.BroadcastRegistry();
                BroadcastLocalized("Messages.PreGenCancelled", Color.Orange, remaining);
            }

            return remaining > 0;
        }

        private static void ProcessNextPreGenStrip()
        {
            while (PreGenStripQueue.Count > 0)
            {
                int stripId = PreGenStripQueue.Dequeue();
                if (IsStripAlreadyOnDisk(stripId))
                {
                    _preGenTotalQueued = Math.Max(_preGenCompleted, _preGenTotalQueued - 1);
                    continue;
                }

                GenerateVanillaStripToDisk(stripId, notifyPlayer: false, cacheSlices: false, broadcastMetadata: false);
                _preGenCompleted++;

                int startGlobalX = stripId * StripSlices * SliceWidth;
                int endGlobalX = Math.Min(TotalWorldWidth, (stripId + 1) * StripSlices * SliceWidth);
                BroadcastLocalized("Messages.PreGenProgress", Color.LightSkyBlue, _preGenCompleted, _preGenTotalQueued, stripId, $"{ToDisplayX(startGlobalX):N0}", $"{ToDisplayX(endGlobalX):N0}");
                break;
            }

            if (PreGenStripQueue.Count == 0 && _preGenTotalQueued > 0)
            {
                _preGenStopwatch?.Stop();
                double seconds = _preGenStopwatch?.Elapsed.TotalSeconds ?? 0.0;
                StripMetadataSystem.BroadcastRegistry();
                BroadcastLocalized("Messages.PreGenComplete", Color.LightGreen, _preGenCompleted, $"{seconds:F1}");
                _preGenTotalQueued = 0;
                _preGenCompleted = 0;
                PrefetchSurroundingSlices();
            }
        }

        private static void TickIdleAutoPreGen()
        {
            if (!Main.dedServ || PreGenStripQueue.Count > 0 || !AllowNewContinentGeneration)
                return;

            int radius = InfinityServerConfig.Instance?.IdleAutoPreGenRadiusStrips ?? 0;
            if (radius <= 0)
                return;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (Main.player[i] != null && Main.player[i].active)
                {
                    _idlePreGenCooldownTicks = 120;
                    return;
                }
            }

            if (_idlePreGenCooldownTicks > 0)
            {
                _idlePreGenCooldownTicks--;
                return;
            }

            _idlePreGenCooldownTicks = 120;

            var anchors = new List<int> { GetStripId(Math.Clamp(GlobalSpawnX, 0, TotalWorldWidth - 1) / SliceWidth) };
            foreach (var pylon in GlobalPylonSystem.RegisteredPylons)
            {
                int strip = GetStripId(pylon.GlobalTileX / SliceWidth);
                if (!anchors.Contains(strip))
                    anchors.Add(strip);
            }

            for (int dist = 1; dist <= radius; dist++)
            {
                foreach (int anchor in anchors)
                {
                    if (TryGenerateIdleStrip(anchor + dist) || TryGenerateIdleStrip(anchor - dist))
                        return;
                }
            }

            // All strips within idle radius are already generated; sleep longer before checking again
            _idlePreGenCooldownTicks = 1200;
        }

        private static bool TryGenerateIdleStrip(int stripId)
        {
            if (stripId < 0 || stripId > LastStripId || IsStripAlreadyOnDisk(stripId))
                return false;

            Console.WriteLine($"[infiniteworlds] Idle auto-pregen: generating Strip #{stripId}...");
            GenerateVanillaStripToDisk(stripId, notifyPlayer: false, cacheSlices: false);
            Console.WriteLine($"[infiniteworlds] Idle auto-pregen: Strip #{stripId} complete.");
            return true;
        }

        private static bool IsStripAlreadyOnDisk(int stripId)
        {
            if (GeneratedStrips.Contains(stripId))
                return true;

            int firstSlice = stripId * StripSlices;
            int sliceCount = Math.Min(StripSlices, TotalSlices - firstSlice);
            if (sliceCount <= 0)
                return false;

            int lastSlice = firstSlice + sliceCount - 1;
            // Slice 0 is written last as the strip commit point; verify both endpoints exist
            if (File.Exists(GetSlicePath(firstSlice)) && File.Exists(GetSlicePath(lastSlice)))
            {
                GeneratedStrips.Add(stripId);
                return true;
            }

            return false;
        }

        internal static void ClearPendingLiveStripGeneration()
        {
            _pendingLiveGenStripId = -1;
            _pendingLiveGenDelayTicks = 0;
            _pendingDeferredTeleport = null;
            _pendingDeferredTeleportDelayTicks = 0;
            _suppressGenStartAnnouncement = false;
        }

        private const int MaxStoredGenDurationSamples = 200;

        internal static void RecordStripGenerationDuration(double seconds)
        {
            if (!double.IsFinite(seconds) || seconds <= 0.01)
                return;

            if (StripGenDurationsSeconds.Count >= MaxStoredGenDurationSamples)
                StripGenDurationsSeconds.RemoveAt(0);

            StripGenDurationsSeconds.Add((float)seconds);
        }

        internal static bool TryGetMedianWorldGenSeconds(out double medianSeconds)
        {
            int count = StripGenDurationsSeconds.Count;
            if (count == 0)
            {
                medianSeconds = 0.0;
                return false;
            }

            float[] sorted = StripGenDurationsSeconds.ToArray();
            Array.Sort(sorted);
            medianSeconds = (count & 1) == 1
                ? sorted[count / 2]
                : (sorted[count / 2 - 1] + sorted[count / 2]) * 0.5;
            return true;
        }

        internal static void BroadcastGeneratingStripNotice(int worldCount = 1)
        {
            int count = Math.Max(1, worldCount);
            if (TryGetMedianWorldGenSeconds(out double medianSeconds))
            {
                double estSeconds = Math.Max(0.1, medianSeconds * count);
                string estText = $"{estSeconds:F1}";
                if (count == 1)
                    BroadcastLocalized("Messages.GeneratingStripWithEstimate", Color.Yellow, estText);
                else
                    BroadcastLocalized("Messages.GeneratingMultipleStripsWithEstimate", Color.Yellow, count, estText);
                return;
            }

            if (count == 1)
                BroadcastLocalized("Messages.GeneratingStrip", Color.Yellow);
            else
                BroadcastLocalized("Messages.GeneratingMultipleStrips", Color.Yellow, count);
        }

        /// <summary>
        /// Counts how many distinct ungenerated worlds centering a window around targetGlobalX will require
        /// generating on disk (used by /tp to render the pre-freeze chat notice with an accurate time estimate).
        /// </summary>
        internal static int CountNewWorldsRequiredForTeleport(int targetGlobalX)
        {
            if (!AllowNewContinentGeneration)
                return 0;

            int targetSlice = Math.Clamp(targetGlobalX / SliceWidth, 0, TotalSlices - 1);
            int halfSlices = WindowSlices / 2;
            int origin = IsWorldLoopActive
                ? WrapGlobalSlice(targetSlice - halfSlices)
                : Math.Clamp(targetSlice - halfSlices, 0, TotalSlices - WindowSlices);

            int missingCount = 0;
            int lastStrip = -1;
            for (int offset = 0; offset < WindowSlices; offset++)
            {
                int stripId = GetStripId(WrapGlobalSlice(origin + offset));
                if (stripId == lastStrip)
                    continue;
                lastStrip = stripId;

                if (!IsStripAlreadyOnDisk(stripId))
                    missingCount++;
            }

            return missingCount;
        }

        /// <summary>
        /// Announces the world generation notice (with estimated time in seconds) and defers the teleport
        /// action by 2-3 frames so the chat message renders visibly on screen before WorldGen blocks the main thread.
        /// </summary>
        internal static void ScheduleDeferredTeleport(Action teleportAction, int worldCount = 1)
        {
            if (teleportAction == null)
                return;

            _pendingDeferredTeleport = teleportAction;
            _pendingDeferredTeleportDelayTicks = Main.netMode == NetmodeID.Server ? 3 : 2;
            BroadcastGeneratingStripNotice(worldCount);
        }

        private static void ScheduleLiveStripGeneration(int stripId)
        {
            if (_pendingLiveGenStripId == stripId)
                return;

            _pendingLiveGenStripId = stripId;
            // Give Singleplayer 2 frames to render the chat notice before WorldGen blocks the main thread,
            // and Dedicated/Host servers 3 ticks so clients receive and display the packet first.
            _pendingLiveGenDelayTicks = Main.netMode == NetmodeID.Server ? 3 : 2;
            BroadcastGeneratingStripNotice(1);
        }

        private static bool ProcessPendingLiveStripGeneration()
        {
            if (_pendingDeferredTeleport != null)
            {
                if (_pendingDeferredTeleportDelayTicks > 0)
                {
                    _pendingDeferredTeleportDelayTicks--;
                    return true;
                }

                Action action = _pendingDeferredTeleport;
                _pendingDeferredTeleport = null;
                _suppressGenStartAnnouncement = true;
                try
                {
                    action();
                }
                finally
                {
                    _suppressGenStartAnnouncement = false;
                }
                return true;
            }

            if (_pendingLiveGenStripId < 0)
                return false;

            if (_pendingLiveGenDelayTicks > 0)
            {
                _pendingLiveGenDelayTicks--;
                return true;
            }

            int stripId = _pendingLiveGenStripId;
            _pendingLiveGenStripId = -1;

            if (!IsStripAlreadyOnDisk(stripId))
            {
                GenerateVanillaStripToDisk(stripId, notifyPlayer: true, cacheSlices: true, broadcastMetadata: true, announceStart: false);
            }

            return true;
        }

        private static void EnsureStripExists(int stripId, bool notifyPlayer, bool cacheSlices)
        {
            if (IsStripAlreadyOnDisk(stripId))
                return;

            GenerateVanillaStripToDisk(stripId, notifyPlayer, cacheSlices);
        }

        private static void GenerateVanillaStripToDisk(int stripId, bool notifyPlayer, bool cacheSlices, bool broadcastMetadata = true, bool announceStart = true)
        {
            int stripStartSlice = stripId * StripSlices;
            int sliceCount = Math.Min(StripSlices, TotalSlices - stripStartSlice);
            if (sliceCount <= 0)
                return;

            int cropStartX = (stripId == LastStripId && sliceCount < WindowSlices)
                ? WindowWidth - sliceCount * SliceWidth
                : 0;

            if (notifyPlayer && announceStart && !_suppressGenStartAnnouncement)
            {
                BroadcastGeneratingStripNotice(1);
            }

            Stopwatch stripGenSw = Stopwatch.StartNew();

            LiveTileBufferBackup liveTileBackup = null;
            Chest[] savedChests = Main.chest;
            Sign[] savedSigns = Main.sign;
            NPC[] savedNpcs = Main.npc;
            Item[] savedItems = Main.item;
            Projectile[] savedProjs = Main.projectile;
            List<TileEntity> savedTileEntities = null;

            int savedNetMode = Main.netMode;
            bool savedWorldGen = WorldGen.gen;
            bool savedGeneratingWorld = WorldGen.generatingWorld;
            int savedGenRandSeed = WorldGen._genRandSeed;
            double savedTime = Main.time;
            bool savedDayTime = Main.dayTime;
            StripBiomeVisuals savedVisuals = StripBiomeVisuals.CaptureCurrent(cropStartX: 0);
            int savedNumLiquid = Liquid.numLiquid;
            int savedNumLiquidBuffer = LiquidBuffer.numLiquidBuffer;

            double savedSurface = Main.worldSurface;
            double savedRock = Main.rockLayer;
            int savedSpawnX = Main.spawnTileX;
            int savedSpawnY = Main.spawnTileY;
            int savedDungeonX = Main.dungeonX;
            int savedDungeonY = Main.dungeonY;
            bool savedCrimson = WorldGen.crimson;
            int savedEvilParam = WorldGen.WorldGenParam_Evil;
            int savedCopper = WorldGen.SavedOreTiers.Copper;
            int savedIron = WorldGen.SavedOreTiers.Iron;
            int savedSilver = WorldGen.SavedOreTiers.Silver;
            int savedGold = WorldGen.SavedOreTiers.Gold;
            int savedCobalt = WorldGen.SavedOreTiers.Cobalt;
            int savedMythril = WorldGen.SavedOreTiers.Mythril;
            int savedAdamantite = WorldGen.SavedOreTiers.Adamantite;
            bool savedHasCorruption = Main.ActiveWorldFileData?.HasCorruption ?? true;
            SpecialSeedState savedSeeds = SpecialSeedState.CaptureCurrent();
            ModWorldStateSnapshot savedModWorldState = ModWorldStateSnapshot.Capture();
            Point? savedFargoPyramid = FargosCompat.CaptureAndResetPyramidLocationForStripGen();
            int liveThoriumLodestone = ThoriumCompat.GetLodestoneSpawns();
            int liveThoriumValadium = ThoriumCompat.GetValadiumSpawns();
            bool liveThoriumIllumite = ThoriumCompat.IsIllumiteUnlocked();
            var savedRand = Main.rand;

            bool genIsCrimson = false;
            StripFlavor flavor = StripFlavor.Normal;
            bool genHasDungeon = false;
            int genDungeonGlobalX = 0;
            int genDungeonY = 0;
            StripBiomeVisuals genVisuals = null;
            bool generatedSuccessfully = false;

            try
            {
                _isGeneratingStrip = true;
                liveTileBackup = CaptureOrReuseTileBackup();

                lock (TileEntity.EntityCreationLock)
                {
                    savedTileEntities = new List<TileEntity>(TileEntity.ByID.Values);
                    TileEntity.ByID.Clear();
                    TileEntity.ByPosition.Clear();
                }

                // Suppress network tile broadcasts (e.g. WorldGen.Convert) during off-screen strip generation
                Main.netMode = NetmodeID.SinglePlayer;

                Main.tile.ClearEverything();
                PrepareScratchEntityArrays();
                Main.chest = _scratchChests;
                Main.sign = _scratchSigns;
                Main.npc = _scratchNpcs;
                Main.item = _scratchItems;
                Main.projectile = _scratchProjs;
                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;

                int stripSeed = unchecked(MasterSeed + stripId * 7919 + 104729);

                // Always alternate World Evil relative to the Spawn Strip so adjacent continents alternate Corruption <-> Crimson
                bool sameParityAsSpawn = ((stripId - StartStripId) & 1) == 0;
                bool stripIsCrimson = sameParityAsSpawn ? savedCrimson : !savedCrimson;
                WorldGen.WorldGenParam_Evil = stripIsCrimson ? 1 : 0;

                // Clear all special-seed flags first so host special-seed worlds don't stack unintentionally
                SpecialSeedState.ClearAll();

                bool rolledSpecial = false;
                int specialChance = InfinityServerConfig.Instance?.SpecialContinentChancePercent ?? 0;
                if (specialChance > 0 && stripId != StartStripId)
                {
                    uint roll = HashUInt(stripSeed, stripId, 0x517CC1B7) % 100u;
                    if (roll < (uint)specialChance)
                    {
                        // Roll uniformly across all 8 official Terraria special seeds (Drunk, Not the Bees,
                        // Celebrationmk10, For the Worthy, The Constant, No Traps, Don't Dig Up, Get Fixed Boi)
                        uint pick = HashUInt(stripSeed, stripId, 0x9E3779B9) % 8u;
                        flavor = (StripFlavor)(pick + 1);
                        SpecialSeedState.ApplyFlavor(flavor);
                        rolledSpecial = true;
                    }
                }

                if (!rolledSpecial)
                {
                    // Preserve the host world's special-seed flags (supports playing a full FTW / Drunk / Bees /
                    // Celebration / Constant / No Traps / Remix / Zenith infinite world)
                    savedSeeds.Restore();
                    flavor = savedSeeds.DetectFlavor();
                }

                // Always alternate Pre-Hardmode ore tiers relative to the Spawn Strip (applied right after vanilla "Reset")
                bool flipOres = !sameParityAsSpawn;
                int baseCopper = savedCopper == TileID.Tin ? TileID.Tin : TileID.Copper;
                int baseIron = savedIron == TileID.Lead ? TileID.Lead : TileID.Iron;
                int baseSilver = savedSilver == TileID.Tungsten ? TileID.Tungsten : TileID.Silver;
                int baseGold = savedGold == TileID.Platinum ? TileID.Platinum : TileID.Gold;

                _pendingAlternatePreHardmodeOres = true;
                _pendingCopperTier = flipOres ? (baseCopper == TileID.Copper ? TileID.Tin : TileID.Copper) : baseCopper;
                _pendingIronTier = flipOres ? (baseIron == TileID.Iron ? TileID.Lead : TileID.Iron) : baseIron;
                _pendingSilverTier = flipOres ? (baseSilver == TileID.Silver ? TileID.Tungsten : TileID.Silver) : baseSilver;
                _pendingGoldTier = flipOres ? (baseGold == TileID.Gold ? TileID.Platinum : TileID.Gold) : baseGold;

                if (MasterOceanLevelY <= 0)
                {
                    MasterOceanLevelY = Math.Clamp((int)(savedSurface * 0.80), 140, Math.Max(150, (int)savedSurface - 25));
                }

                _pendingGenCropStartX = cropStartX;
                _pendingGenSliceCount = sliceCount;
                WorldGen.GenerateWorld(stripSeed, new GenerationProgress());

                // Capture generated strip's Thorium structure coordinates (e.g., Blood Chamber / Depths) before restoring live ModSystems
                ThoriumCompat.CaptureStripCoordinates(stripId, cropStartX);

                // Restore live world's vanilla Hardmode / altar / downed boss flags BEFORE running progression upgrades
                // (WorldGen.GenerateWorld's Reset pass clears Main.hardMode, NPC.downed*, and WorldGen.altarCount).
                savedModWorldState.RestoreVanillaProgression();

                // Always apply Hardmode / Post-Mech / Post-Plantera upgrades with alternating Hardmode ore tiers
                int baseCobalt = savedCobalt == TileID.Palladium ? TileID.Palladium : TileID.Cobalt;
                int baseMythril = savedMythril == TileID.Orichalcum ? TileID.Orichalcum : TileID.Mythril;
                int baseAdamantite = savedAdamantite == TileID.Titanium ? TileID.Titanium : TileID.Adamantite;

                int hmCobalt = flipOres ? (baseCobalt == TileID.Cobalt ? TileID.Palladium : TileID.Cobalt) : baseCobalt;
                int hmMythril = flipOres ? (baseMythril == TileID.Mythril ? TileID.Orichalcum : TileID.Mythril) : baseMythril;
                int hmAdamantite = flipOres ? (baseAdamantite == TileID.Adamantite ? TileID.Titanium : TileID.Adamantite) : baseAdamantite;

                ApplyProgressionUpgradesToGeneratedStrip(
                    stripSeed,
                    cropStartX,
                    sliceCount,
                    hmCobalt,
                    hmMythril,
                    hmAdamantite,
                    liveThoriumLodestone,
                    liveThoriumValadium,
                    liveThoriumIllumite);

                bool dungeonDissolved = CleanSlicedEdgeDungeon(cropStartX, sliceCount);

                int genDungeonLocalX = Main.dungeonX - cropStartX;
                genHasDungeon = !dungeonDissolved && genDungeonLocalX > 50 && genDungeonLocalX < sliceCount * SliceWidth - 50;
                genDungeonGlobalX = stripStartSlice * SliceWidth + genDungeonLocalX;
                genDungeonY = Main.dungeonY;
                genIsCrimson = WorldGen.crimson;
                genVisuals = StripBiomeVisuals.CaptureCurrent(cropStartX);

                FrameTileColumns(2, WindowWidth - 3);
                SaveStripSlicesFromCurrentBuffer(stripId, cropStartX, sliceCount, cacheSlices);
                GeneratedStrips.Add(stripId);
                generatedSuccessfully = true;
            }
            finally
            {
                _pendingAlternatePreHardmodeOres = false;
                _pendingGenCropStartX = 0;
                _pendingGenSliceCount = 0;
                Main.netMode = savedNetMode;

                liveTileBackup?.Restore();
                Main.chest = savedChests;
                Main.sign = savedSigns;
                Main.npc = savedNpcs;
                Main.item = savedItems;
                Main.projectile = savedProjs;

                if (savedTileEntities != null)
                {
                    lock (TileEntity.EntityCreationLock)
                    {
                        TileEntity.ByID.Clear();
                        TileEntity.ByPosition.Clear();
                        foreach (TileEntity te in savedTileEntities)
                        {
                            TileEntity.ByID[te.ID] = te;
                            TileEntity.ByPosition[te.Position] = te;
                        }
                    }
                }

                Main.worldSurface = savedSurface;
                Main.rockLayer = savedRock;
                Main.spawnTileX = savedSpawnX;
                Main.spawnTileY = savedSpawnY;
                Main.dungeonX = savedDungeonX;
                Main.dungeonY = savedDungeonY;
                Main.time = savedTime;
                Main.dayTime = savedDayTime;
                savedVisuals.ApplyStyles(suppressFlash: true);
                savedVisuals.ApplyRawBounds();

                WorldGen.crimson = savedCrimson;
                WorldGen.WorldGenParam_Evil = savedEvilParam;
                WorldGen.SavedOreTiers.Copper = savedCopper;
                WorldGen.SavedOreTiers.Iron = savedIron;
                WorldGen.SavedOreTiers.Silver = savedSilver;
                WorldGen.SavedOreTiers.Gold = savedGold;
                WorldGen.SavedOreTiers.Cobalt = savedCobalt;
                WorldGen.SavedOreTiers.Mythril = savedMythril;
                WorldGen.SavedOreTiers.Adamantite = savedAdamantite;
                savedSeeds.Restore();
                savedModWorldState.Restore();
                FargosCompat.RestorePyramidLocationAfterStripGen(savedFargoPyramid);
                if (Main.ActiveWorldFileData != null)
                    Main.ActiveWorldFileData.HasCorruption = savedHasCorruption;

                Main.rand = savedRand;
                WorldGen._genRandSeed = savedGenRandSeed;
                WorldGen.gen = savedWorldGen;
                WorldGen.generatingWorld = savedGeneratingWorld;
                Liquid.numLiquid = savedNumLiquid;
                LiquidBuffer.numLiquidBuffer = savedNumLiquidBuffer;
                _isGeneratingStrip = false;
            }

            if (generatedSuccessfully)
            {
                stripGenSw.Stop();
                RecordStripGenerationDuration(stripGenSw.Elapsed.TotalSeconds);
                StripMetadataSystem.RecordStrip(stripId, genIsCrimson, flavor, genHasDungeon, genDungeonGlobalX, genDungeonY, broadcast: broadcastMetadata, visuals: genVisuals);

                if (notifyPlayer)
                {
                    int startGlobalX = stripStartSlice * SliceWidth;
                    int endGlobalX = (stripStartSlice + sliceCount) * SliceWidth;
                    string flavorName = StripMetadataSystem.GetFlavorDisplayName(flavor);
                    string flavorTag = !string.IsNullOrEmpty(flavorName) ? $" [{flavorName}]" : string.Empty;
                    BroadcastLocalized("Messages.GeneratedStrip", Color.LightSkyBlue, stripId, flavorTag, $"{ToDisplayX(startGlobalX):N0}", $"{ToDisplayX(endGlobalX):N0}");
                }
            }
        }

        internal readonly struct SpecialSeedState
        {
            private readonly bool _drunkGen, _drunkMain;
            private readonly bool _beesGen, _beesMain;
            private readonly bool _tenthGen, _tempTenthGen, _tenthMain;
            private readonly bool _goodGen, _goodMain;
            private readonly bool _constantGen, _constantMain;
            private readonly bool _noTrapsGen, _noTrapsMain;
            private readonly bool _remixGen, _tempRemixGen, _remixMain;
            private readonly bool _everythingGen, _zenithMain;

            private SpecialSeedState(
                bool drunkGen, bool drunkMain,
                bool beesGen, bool beesMain,
                bool tenthGen, bool tempTenthGen, bool tenthMain,
                bool goodGen, bool goodMain,
                bool constantGen, bool constantMain,
                bool noTrapsGen, bool noTrapsMain,
                bool remixGen, bool tempRemixGen, bool remixMain,
                bool everythingGen, bool zenithMain)
            {
                _drunkGen = drunkGen; _drunkMain = drunkMain;
                _beesGen = beesGen; _beesMain = beesMain;
                _tenthGen = tenthGen; _tempTenthGen = tempTenthGen; _tenthMain = tenthMain;
                _goodGen = goodGen; _goodMain = goodMain;
                _constantGen = constantGen; _constantMain = constantMain;
                _noTrapsGen = noTrapsGen; _noTrapsMain = noTrapsMain;
                _remixGen = remixGen; _tempRemixGen = tempRemixGen; _remixMain = remixMain;
                _everythingGen = everythingGen; _zenithMain = zenithMain;
            }

            public static SpecialSeedState CaptureCurrent() => new(
                WorldGen.drunkWorldGen, Main.drunkWorld,
                WorldGen.notTheBees, Main.notTheBeesWorld,
                WorldGen.tenthAnniversaryWorldGen, WorldGen.tempTenthAnniversaryWorldGen, Main.tenthAnniversaryWorld,
                WorldGen.getGoodWorldGen, Main.getGoodWorld,
                WorldGen.dontStarveWorldGen, Main.dontStarveWorld,
                WorldGen.noTrapsWorldGen, Main.noTrapsWorld,
                WorldGen.remixWorldGen, WorldGen.tempRemixWorldGen, Main.remixWorld,
                WorldGen.everythingWorldGen, Main.zenithWorld);

            public static void ClearAll()
            {
                WorldGen.drunkWorldGen = false; Main.drunkWorld = false;
                WorldGen.notTheBees = false; Main.notTheBeesWorld = false;
                WorldGen.tenthAnniversaryWorldGen = false; WorldGen.tempTenthAnniversaryWorldGen = false; Main.tenthAnniversaryWorld = false;
                WorldGen.getGoodWorldGen = false; Main.getGoodWorld = false;
                WorldGen.dontStarveWorldGen = false; Main.dontStarveWorld = false;
                WorldGen.noTrapsWorldGen = false; Main.noTrapsWorld = false;
                WorldGen.remixWorldGen = false; WorldGen.tempRemixWorldGen = false; Main.remixWorld = false;
                WorldGen.everythingWorldGen = false; Main.zenithWorld = false;
            }

            public void Restore()
            {
                WorldGen.drunkWorldGen = _drunkGen; Main.drunkWorld = _drunkMain;
                WorldGen.notTheBees = _beesGen; Main.notTheBeesWorld = _beesMain;
                WorldGen.tenthAnniversaryWorldGen = _tenthGen; WorldGen.tempTenthAnniversaryWorldGen = _tempTenthGen; Main.tenthAnniversaryWorld = _tenthMain;
                WorldGen.getGoodWorldGen = _goodGen; Main.getGoodWorld = _goodMain;
                WorldGen.dontStarveWorldGen = _constantGen; Main.dontStarveWorld = _constantMain;
                WorldGen.noTrapsWorldGen = _noTrapsGen; Main.noTrapsWorld = _noTrapsMain;
                WorldGen.remixWorldGen = _remixGen; WorldGen.tempRemixWorldGen = _tempRemixGen; Main.remixWorld = _remixMain;
                WorldGen.everythingWorldGen = _everythingGen; Main.zenithWorld = _zenithMain;
            }

            public static void ApplyFlavor(StripFlavor flavor)
            {
                switch (flavor)
                {
                    case StripFlavor.Drunk:
                        WorldGen.drunkWorldGen = true; Main.drunkWorld = true;
                        break;
                    case StripFlavor.NotTheBees:
                        WorldGen.notTheBees = true; Main.notTheBeesWorld = true;
                        break;
                    case StripFlavor.Celebration:
                        WorldGen.tenthAnniversaryWorldGen = true; WorldGen.tempTenthAnniversaryWorldGen = true; Main.tenthAnniversaryWorld = true;
                        break;
                    case StripFlavor.ForTheWorthy:
                        WorldGen.getGoodWorldGen = true; Main.getGoodWorld = true;
                        break;
                    case StripFlavor.TheConstant:
                        WorldGen.dontStarveWorldGen = true; Main.dontStarveWorld = true;
                        break;
                    case StripFlavor.NoTraps:
                        WorldGen.noTrapsWorldGen = true; Main.noTrapsWorld = true;
                        break;
                    case StripFlavor.DontDigUp:
                        WorldGen.remixWorldGen = true; WorldGen.tempRemixWorldGen = true; Main.remixWorld = true;
                        break;
                    case StripFlavor.GetFixedBoi:
                        WorldGen.everythingWorldGen = true; Main.zenithWorld = true;
                        WorldGen.drunkWorldGen = true; Main.drunkWorld = true;
                        WorldGen.notTheBees = true; Main.notTheBeesWorld = true;
                        WorldGen.tenthAnniversaryWorldGen = true; WorldGen.tempTenthAnniversaryWorldGen = true; Main.tenthAnniversaryWorld = true;
                        WorldGen.getGoodWorldGen = true; Main.getGoodWorld = true;
                        WorldGen.dontStarveWorldGen = true; Main.dontStarveWorld = true;
                        WorldGen.noTrapsWorldGen = true; Main.noTrapsWorld = true;
                        WorldGen.remixWorldGen = true; WorldGen.tempRemixWorldGen = true; Main.remixWorld = true;
                        break;
                }
            }

            public StripFlavor DetectFlavor()
            {
                if (_everythingGen || _zenithMain) return StripFlavor.GetFixedBoi;
                if (_remixGen || _remixMain) return StripFlavor.DontDigUp;
                if (_noTrapsGen || _noTrapsMain) return StripFlavor.NoTraps;
                if (_constantGen || _constantMain) return StripFlavor.TheConstant;
                if (_goodGen || _goodMain) return StripFlavor.ForTheWorthy;
                if (_tenthGen || _tenthMain) return StripFlavor.Celebration;
                if (_beesGen || _beesMain) return StripFlavor.NotTheBees;
                if (_drunkGen || _drunkMain) return StripFlavor.Drunk;
                return StripFlavor.Normal;
            }
        }

        private static LiveTileBufferBackup CaptureOrReuseTileBackup()
        {
            if (_cachedTileBackup == null || !_cachedTileBackup.MatchesDimensions(WindowWidth, WindowHeight))
                _cachedTileBackup = new LiveTileBufferBackup(WindowWidth, WindowHeight);

            _cachedTileBackup.CaptureFromCurrentTilemap();
            return _cachedTileBackup;
        }

        private static void PrepareScratchEntityArrays()
        {
            if (_scratchChests == null || _scratchChests.Length != Main.maxChests)
                _scratchChests = new Chest[Main.maxChests];
            else
                Array.Clear(_scratchChests, 0, _scratchChests.Length);

            if (_scratchSigns == null || _scratchSigns.Length != Sign.maxSigns)
                _scratchSigns = new Sign[Sign.maxSigns];
            else
                Array.Clear(_scratchSigns, 0, _scratchSigns.Length);

            if (_scratchNpcs == null || _scratchNpcs.Length != Main.maxNPCs + 1)
                _scratchNpcs = CreateEmptyArray(Main.maxNPCs + 1, () => new NPC());
            else
            {
                for (int i = 0; i < _scratchNpcs.Length; i++)
                    _scratchNpcs[i].active = false;
            }

            if (_scratchItems == null || _scratchItems.Length != Main.maxItems + 1)
                _scratchItems = CreateEmptyArray(Main.maxItems + 1, () => new Item());
            else
            {
                for (int i = 0; i < _scratchItems.Length; i++)
                    _scratchItems[i].active = false;
            }

            if (_scratchProjs == null || _scratchProjs.Length != Main.maxProjectiles + 1)
                _scratchProjs = CreateEmptyArray(Main.maxProjectiles + 1, () => new Projectile());
            else
            {
                for (int i = 0; i < _scratchProjs.Length; i++)
                    _scratchProjs[i].active = false;
            }
        }

        /// <summary>
        /// Seeds Hardmode Hallow, Hardmode ores, Chlorophyte, and Life Fruit into newly generated strips
        /// matching the world's current progression state so infinite exploration stays rewarding late-game.
        /// </summary>
        private static void ApplyProgressionUpgradesToGeneratedStrip(
            int stripSeed,
            int cropStartX,
            int sliceCount,
            int savedCobalt,
            int savedMythril,
            int savedAdamantite,
            int thoriumLodestoneSpawns = 0,
            int thoriumValadiumSpawns = 0,
            bool thoriumIllumiteUnlocked = false)
        {
            if (!Main.hardMode)
                return;

            int stripMinX = Math.Clamp(cropStartX + 40, 20, WindowWidth - 20);
            int stripMaxX = Math.Clamp(cropStartX + sliceCount * SliceWidth - 40, stripMinX + 100, WindowWidth - 20);
            int stripWidth = stripMaxX - stripMinX;
            var rng = new Random(unchecked(stripSeed ^ 0x5A3C91E7));

            int surfaceY = Math.Clamp((int)Main.worldSurface, 180, WindowHeight - 300);
            int rockY = Math.Clamp((int)Main.rockLayer, surfaceY + 80, WindowHeight - 250);
            int underworldY = Math.Clamp(Main.UnderworldLayer, rockY + 120, WindowHeight - 120);

            // 1. Classic Hardmode "V" (one diagonal Hallow arm + one diagonal World Evil arm from Underworld to Surface),
            // kept inland away from the Oceans.
            ApplyHardmodeVToBuffer(stripSeed, cropStartX, sliceCount, WorldGen.crimson);

            // 2. Vanilla Hardmode Ores matching WorldGen.SmashAltar() exactly (0 veins when WorldGen.altarCount == 0)
            ushort tier1 = savedCobalt > 0 ? (ushort)savedCobalt : TileID.Cobalt;
            ushort tier2 = savedMythril > 0 ? (ushort)savedMythril : TileID.Mythril;
            ushort tier3 = savedAdamantite > 0 ? (ushort)savedAdamantite : TileID.Adamantite;

            int altarsToApply = Math.Min(WorldGen.altarCount, 30);
            for (int a = 0; a < altarsToApply; a++)
                ApplyVanillaAltarOreWave(a, tier1, tier2, tier3, cropStartX, sliceCount);

            double areaScale = (stripWidth * (double)WindowHeight) / (4200.0 * 1200.0);

            // 3. Hardmode / Post-Mech / Post-Plantera Underground Jungle Chlorophyte & Life Fruit
            int chloroBaseAttempts = NPC.downedPlantBoss ? 220 : (NPC.downedMechBossAny ? 140 : 85);
            SeedJungleChlorophyteInBuffer(rng, stripMinX, stripMaxX, rockY, underworldY, areaScale, chloroBaseAttempts);

            if (NPC.downedMechBossAny || NPC.downedPlantBoss)
            {
                int lifeFruitTarget = (int)((NPC.downedPlantBoss ? 26 : 12) * areaScale);
                int placedFruit = 0;
                for (int attempt = 0; attempt < lifeFruitTarget * 45 && placedFruit < lifeFruitTarget; attempt++)
                {
                    int fx = rng.Next(stripMinX + 20, stripMaxX - 20);
                    int fy = rng.Next(rockY, underworldY - 30);

                    Tile floorL = Main.tile[fx, fy];
                    Tile floorR = Main.tile[fx + 1, fy];
                    if (!floorL.HasTile || !floorR.HasTile)
                        continue;
                    if (floorL.TileType != TileID.JungleGrass || floorR.TileType != TileID.JungleGrass)
                        continue;
                    if (floorL.Slope != SlopeType.Solid || floorL.IsHalfBlock || floorR.Slope != SlopeType.Solid || floorR.IsHalfBlock)
                        continue;

                    if (Main.tile[fx, fy - 1].HasTile || Main.tile[fx + 1, fy - 1].HasTile
                        || Main.tile[fx, fy - 2].HasTile || Main.tile[fx + 1, fy - 2].HasTile)
                        continue;

                    // WorldGen.Place2x2 anchors at bottom-right (x-1..x, y-1..y)
                    WorldGen.Place2x2(fx + 1, fy - 1, TileID.LifeFruit, rng.Next(3));
                    if (Main.tile[fx, fy - 1].HasTile && Main.tile[fx, fy - 1].TileType == TileID.LifeFruit)
                        placedFruit++;
                }
            }

            // 4. Thorium Mod Hardmode Ores (exact FallenBeholder / GenerateIllumiteChunks algorithms)
            ThoriumCompat.ApplyProgressionOresToGeneratedStrip(
                cropStartX,
                sliceCount,
                thoriumLodestoneSpawns,
                thoriumValadiumSpawns,
                thoriumIllumiteUnlocked);
        }

        /// <summary>
        /// Exact port of vanilla Terraria's WorldGen.SmashAltar() ore wave formula for altar index <paramref name="altarIndex"/>.
        /// </summary>
        private static void ApplyVanillaAltarOreWave(
            int altarIndex,
            ushort tier1,
            ushort tier2,
            ushort tier3,
            int cropStartX,
            int sliceCount)
        {
            int tier = altarIndex % 3;
            int cycle = altarIndex / 3 + 1;
            int stripWidth = sliceCount * SliceWidth;

            ushort oreTile = tier switch
            {
                0 => tier1,
                1 => tier2,
                _ => tier3
            };

            bool isAlternateOre = oreTile == TileID.Palladium || oreTile == TileID.Orichalcum || oreTile == TileID.Titanium;

            double count = ((stripWidth / 4200.0) * 310.0 - 85.0 * tier) * 0.85 / cycle;
            if (tier == 0)
                count *= 1.05;
            if (isAlternateOre)
                count *= 0.9;

            int minX = Math.Clamp(cropStartX + 100, 10, WindowWidth - 10);
            int maxX = Math.Clamp(cropStartX + stripWidth - 100, minX + 1, WindowWidth - 10);

            int minY;
            int maxY;
            if (Main.remixWorld)
            {
                minY = tier switch
                {
                    0 => Math.Clamp((int)Main.worldSurface, 50, WindowHeight - 160),
                    1 => Math.Clamp((int)Main.rockLayer, 50, WindowHeight - 160),
                    _ => Math.Clamp((int)(Main.rockLayer + 25.0), 50, WindowHeight - 160)
                };
                maxY = tier switch
                {
                    0 => Math.Clamp(WindowHeight - 150, minY + 1, WindowHeight - 10),
                    1 => Math.Clamp((int)((Main.rockLayer * 2.0 + WindowHeight - 350.0) / 3.0), minY + 1, WindowHeight - 10),
                    _ => Math.Clamp(WindowHeight - 150, minY + 1, WindowHeight - 10)
                };
            }
            else
            {
                minY = tier switch
                {
                    0 => Math.Clamp((int)Main.worldSurface, 50, WindowHeight - 160),
                    1 => Math.Clamp((int)Main.rockLayer, 50, WindowHeight - 160),
                    _ => Math.Clamp((int)((Main.rockLayer * 2.0 + WindowHeight) / 3.0), 50, WindowHeight - 160)
                };
                maxY = Math.Clamp(WindowHeight - 150, minY + 1, WindowHeight - 10);
            }

            int maxStrengthExclusive = tier == 0 ? 10 : 9;
            var rand = WorldGen.genRand;
            int veinCount = (int)count;
            for (int i = 0; i < veinCount; i++)
            {
                int x = rand.Next(minX, maxX);
                int y = rand.Next(minY, maxY);
                WorldGen.OreRunner(x, y, rand.Next(5, maxStrengthExclusive), rand.Next(5, maxStrengthExclusive), oreTile);
            }
        }

        private static void SeedJungleChlorophyteInBuffer(
            Random rng,
            int stripMinX,
            int stripMaxX,
            int rockY,
            int underworldY,
            double areaScale,
            int baseAttempts)
        {
            int minY = Math.Clamp((int)((Main.worldSurface + Main.rockLayer) * 0.5), 50, WindowHeight - 210);
            int maxY = Math.Clamp(WindowHeight - 200, minY + 1, WindowHeight - 20);
            if (stripMaxX <= stripMinX + 40 || maxY <= minY + 10)
                return;

            int chloroAttempts = (int)(baseAttempts * areaScale);
            for (int i = 0; i < chloroAttempts; i++)
            {
                int cx = rng.Next(stripMinX + 20, stripMaxX - 20);
                int cy = rng.Next(minY, maxY);
                Tile center = Main.tile[cx, cy];
                if (!center.HasTile || center.TileType != TileID.Mud)
                    continue;

                if (!IsInUndergroundJungleMud(cx, cy))
                    continue;

                if (!WorldGen.Chlorophyte(cx, cy))
                    continue;

                int radius = rng.Next(1, 3);
                for (int dx = -radius; dx <= radius; dx++)
                {
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        if (dx * dx + dy * dy > radius * radius + 1)
                            continue;

                        Tile t = Main.tile[cx + dx, cy + dy];
                        if (t.HasTile && t.TileType == TileID.Mud)
                            t.TileType = TileID.Chlorophyte;
                    }
                }
            }
        }

        private static bool IsInUndergroundJungleMud(int cx, int cy)
        {
            ushort wall = Main.tile[cx, cy].WallType;
            if (wall is WallID.JungleUnsafe or WallID.JungleUnsafe1 or WallID.JungleUnsafe2 or WallID.JungleUnsafe3 or WallID.JungleUnsafe4 or WallID.MudUnsafe)
                return true;

            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dy = -3; dy <= 3; dy++)
                {
                    int nx = cx + dx;
                    int ny = cy + dy;
                    if (nx < 1 || nx >= WindowWidth - 1 || ny < 1 || ny >= WindowHeight - 1)
                        continue;

                    Tile t = Main.tile[nx, ny];
                    if (t.HasTile && t.TileType == TileID.JungleGrass)
                        return true;
                }
            }

            return false;
        }

        private static void CheckAndQueueProgressionOreMilestones()
        {
            int curAltars = WorldGen.altarCount;
            int curLodestone = ThoriumCompat.GetLodestoneSpawns();
            int curValadium = ThoriumCompat.GetValadiumSpawns();
            bool curIllumite = ThoriumCompat.IsIllumiteUnlocked();

            bool altarIncreased = curAltars > _lastSyncedAltarCount;
            bool lodesIncreased = curLodestone > _lastSyncedThoriumLodestoneSpawns;
            bool valadIncreased = curValadium > _lastSyncedThoriumValadiumSpawns;
            bool illumIncreased = curIllumite && !_lastSyncedThoriumIllumite;

            if (!altarIncreased && !lodesIncreased && !valadIncreased && !illumIncreased)
                return;

            _lastSyncedAltarCount = Math.Max(_lastSyncedAltarCount, curAltars);
            _lastSyncedThoriumLodestoneSpawns = Math.Max(_lastSyncedThoriumLodestoneSpawns, curLodestone);
            _lastSyncedThoriumValadiumSpawns = Math.Max(_lastSyncedThoriumValadiumSpawns, curValadium);
            _lastSyncedThoriumIllumite |= curIllumite;

            // Vanilla / Thorium already generated these ores inside the currently active strip(s)
            var activeStripIds = new HashSet<int>();
            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active)
                    continue;

                int midGlobalX = c.LocalToGlobalX(c.LocalCenterX);
                int sid = GetStripId(Math.Clamp(midGlobalX, 0, TotalWorldWidth - 1) / SliceWidth);
                activeStripIds.Add(sid);
                if (StripMetadataSystem.TryGet(sid, out StripMetadata activeMeta))
                {
                    activeMeta.AppliedAltarCount = Math.Max(activeMeta.AppliedAltarCount, _lastSyncedAltarCount);
                    activeMeta.AppliedThoriumLodestoneSpawns = Math.Max(activeMeta.AppliedThoriumLodestoneSpawns, _lastSyncedThoriumLodestoneSpawns);
                    activeMeta.AppliedThoriumValadiumSpawns = Math.Max(activeMeta.AppliedThoriumValadiumSpawns, _lastSyncedThoriumValadiumSpawns);
                    activeMeta.AppliedThoriumIllumite |= _lastSyncedThoriumIllumite;
                }
            }

            var queuedSet = new HashSet<int>(PendingProgressionOreStrips);
            foreach (int stripId in CollectAllGeneratedStripIds())
            {
                if (activeStripIds.Contains(stripId) || stripId < 0 || stripId > LastStripId)
                    continue;
                if (!IsStripAlreadyOnDisk(stripId))
                    continue;
                if (queuedSet.Add(stripId))
                    PendingProgressionOreStrips.Enqueue(stripId);
            }
        }

        private static void ProcessNextPendingProgressionOreStrip()
        {
            while (PendingProgressionOreStrips.Count > 0)
            {
                int stripId = PendingProgressionOreStrips.Dequeue();
                if (!IsStripAlreadyOnDisk(stripId))
                    continue;

                ApplyPendingProgressionOresToExistingStrip(stripId);
                break;
            }
        }

        private static void ApplyPendingProgressionOresToExistingStrip(int stripId)
        {
            int stripStartSlice = stripId * StripSlices;
            int sliceCount = Math.Min(StripSlices, TotalSlices - stripStartSlice);
            if (sliceCount <= 0)
                return;

            if (!StripMetadataSystem.TryGet(stripId, out StripMetadata meta))
                return;

            int missingAltarStart = meta.AppliedAltarCount;
            int missingAltarEnd = Math.Min(_lastSyncedAltarCount, 30);
            int missingLodestone = Math.Max(0, _lastSyncedThoriumLodestoneSpawns - meta.AppliedThoriumLodestoneSpawns);
            int missingValadium = Math.Max(0, _lastSyncedThoriumValadiumSpawns - meta.AppliedThoriumValadiumSpawns);
            bool needIllumite = _lastSyncedThoriumIllumite && !meta.AppliedThoriumIllumite;

            if (missingAltarStart >= missingAltarEnd && missingLodestone <= 0 && missingValadium <= 0 && !needIllumite)
                return;

            bool anyLoadedInCluster = false;
            for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
            {
                WorldCluster c = Clusters[cIdx];
                if (!c.Active)
                    continue;

                for (int offset = 0; offset < c.SliceCount; offset++)
                {
                    int gs = c.GetGlobalSliceAtOffset(offset);
                    if (gs >= stripStartSlice && gs < stripStartSlice + sliceCount)
                    {
                        anyLoadedInCluster = true;
                        break;
                    }
                }
                if (anyLoadedInCluster)
                    break;
            }

            if (anyLoadedInCluster)
            {
                FlushActiveWindowToDisk(sync: true);
                FlushPendingDiskWrites();
            }

            var slices = new SliceData[sliceCount];
            for (int i = 0; i < sliceCount; i++)
            {
                SliceData sd = TryGetSliceDataForEdit(stripStartSlice + i);
                if (sd == null || sd.Types.Length != SliceWidth * WindowHeight)
                    return;
                slices[i] = sd;
            }

            bool sameParityAsSpawn = ((stripId - StartStripId) & 1) == 0;
            bool flipOres = !sameParityAsSpawn;
            int baseCobalt = WorldGen.SavedOreTiers.Cobalt == TileID.Palladium ? TileID.Palladium : TileID.Cobalt;
            int baseMythril = WorldGen.SavedOreTiers.Mythril == TileID.Orichalcum ? TileID.Orichalcum : TileID.Mythril;
            int baseAdamantite = WorldGen.SavedOreTiers.Adamantite == TileID.Titanium ? TileID.Titanium : TileID.Adamantite;

            ushort hmCobalt = (ushort)(flipOres ? (baseCobalt == TileID.Cobalt ? TileID.Palladium : TileID.Cobalt) : baseCobalt);
            ushort hmMythril = (ushort)(flipOres ? (baseMythril == TileID.Mythril ? TileID.Orichalcum : TileID.Mythril) : baseMythril);
            ushort hmAdamantite = (ushort)(flipOres ? (baseAdamantite == TileID.Adamantite ? TileID.Titanium : TileID.Adamantite) : baseAdamantite);

            int savedNetMode = Main.netMode;
            bool savedWorldGen = WorldGen.gen;
            Chest[] savedChests = Main.chest;
            Sign[] savedSigns = Main.sign;
            Item[] savedItems = Main.item;
            int savedNumLiquid = Liquid.numLiquid;
            int savedNumLiquidBuffer = LiquidBuffer.numLiquidBuffer;
            List<TileEntity> savedTileEntities = null;
            LiveTileBufferBackup liveTileBackup = null;
            bool applied = false;

            try
            {
                _isGeneratingStrip = true;
                WorldGen.gen = true;
                Main.netMode = NetmodeID.SinglePlayer;
                liveTileBackup = CaptureOrReuseTileBackup();

                lock (TileEntity.EntityCreationLock)
                {
                    savedTileEntities = new List<TileEntity>(TileEntity.ByID.Values);
                    TileEntity.ByID.Clear();
                    TileEntity.ByPosition.Clear();
                }

                PrepareScratchEntityArrays();
                Main.chest = _scratchChests;
                Main.sign = _scratchSigns;
                Main.item = _scratchItems;
                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;

                for (int i = 0; i < sliceCount; i++)
                    CopySliceTilesToBuffer(slices[i], i * SliceWidth);

                for (int a = missingAltarStart; a < missingAltarEnd; a++)
                    ApplyVanillaAltarOreWave(a, hmCobalt, hmMythril, hmAdamantite, cropStartX: 0, sliceCount);

                if (missingLodestone > 0 || missingValadium > 0)
                    ThoriumCompat.ApplyLodestoneValadiumWaves(missingLodestone, missingValadium, cropStartX: 0, sliceCount);

                if (needIllumite)
                    ThoriumCompat.ApplyIllumiteChunksExact();

                for (int i = 0; i < sliceCount; i++)
                    CopyBufferTilesIntoSlice(i * SliceWidth, slices[i]);

                applied = true;
            }
            catch (Exception ex)
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Failed to apply pending progression ores to strip {stripId}: {ex.Message}");
            }
            finally
            {
                liveTileBackup?.Restore();
                Main.chest = savedChests;
                Main.sign = savedSigns;
                Main.item = savedItems;

                if (savedTileEntities != null)
                {
                    lock (TileEntity.EntityCreationLock)
                    {
                        TileEntity.ByID.Clear();
                        TileEntity.ByPosition.Clear();
                        foreach (TileEntity te in savedTileEntities)
                        {
                            TileEntity.ByID[te.ID] = te;
                            TileEntity.ByPosition[te.Position] = te;
                        }
                    }
                }

                Liquid.numLiquid = savedNumLiquid;
                LiquidBuffer.numLiquidBuffer = savedNumLiquidBuffer;
                WorldGen.gen = savedWorldGen;
                Main.netMode = savedNetMode;
                _isGeneratingStrip = false;
            }

            if (!applied)
                return;

            meta.AppliedAltarCount = Math.Max(meta.AppliedAltarCount, _lastSyncedAltarCount);
            meta.AppliedThoriumLodestoneSpawns = Math.Max(meta.AppliedThoriumLodestoneSpawns, _lastSyncedThoriumLodestoneSpawns);
            meta.AppliedThoriumValadiumSpawns = Math.Max(meta.AppliedThoriumValadiumSpawns, _lastSyncedThoriumValadiumSpawns);
            meta.AppliedThoriumIllumite |= _lastSyncedThoriumIllumite;

            for (int i = 0; i < sliceCount; i++)
                EnqueueSliceSave(stripStartSlice + i, slices[i]);

            if (anyLoadedInCluster)
            {
                for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
                {
                    WorldCluster c = Clusters[cIdx];
                    if (!c.Active)
                        continue;

                    bool clusterTouched = false;
                    for (int offset = 0; offset < c.SliceCount; offset++)
                    {
                        int gs = c.GetGlobalSliceAtOffset(offset);
                        int relIdx = gs - stripStartSlice;
                        if (relIdx < 0 || relIdx >= sliceCount)
                            continue;

                        int localStartX = (c.LocalStartSlice + offset) * SliceWidth;
                        CopySliceTilesToBuffer(slices[relIdx], localStartX);
                        FrameTileColumns(Math.Max(c.LocalStartX + 2, localStartX), Math.Min(c.LocalEndX - 3, localStartX + SliceWidth - 1));
                        clusterTouched = true;
                    }

                    if (clusterTouched)
                    {
                        _mapDirty = true;
                        if (Main.netMode == NetmodeID.Server)
                            InvalidateServerClientSectionsForRange(c.LocalStartSlice, c.SliceCount);
                    }
                }
            }
        }

        private static void ApplyHardmodeVToBuffer(int stripSeed, int cropStartX, int sliceCount, bool stripIsCrimson)
        {
            int stripMinX = Math.Clamp(cropStartX + 40, 20, WindowWidth - 20);
            int stripMaxX = Math.Clamp(cropStartX + sliceCount * SliceWidth - 40, stripMinX + 100, WindowWidth - 20);
            int stripWidth = stripMaxX - stripMinX;
            var rng = new Random(unchecked(stripSeed ^ 0x5A3C91E7));

            int surfaceY = Math.Clamp((int)Main.worldSurface, 180, WindowHeight - 300);
            int rockY = Math.Clamp((int)Main.rockLayer, surfaceY + 80, WindowHeight - 250);
            int underworldY = Math.Clamp(Main.UnderworldLayer, rockY + 120, WindowHeight - 120);

            int inlandMinX = Math.Min(stripMaxX - 100, stripMinX + 420);
            int inlandMaxX = Math.Max(inlandMinX + 100, stripMaxX - 420);
            int centerXBase = (stripMinX + stripMaxX) / 2;
            int apexJitter = Math.Max(40, stripWidth / 12);
            int vApexX = Math.Clamp(centerXBase + rng.Next(-apexJitter, apexJitter + 1), inlandMinX + 200, Math.Max(inlandMinX + 200, inlandMaxX - 200));

            int stripeHalfWidth = Math.Clamp(stripWidth / 24, 45, 110);
            const double armSlope = 0.55;
            int evilConversionId = stripIsCrimson ? BiomeConversionID.Crimson : BiomeConversionID.Corruption;
            bool hallowOnRight = rng.Next(2) == 0;

            int leftConversion = hallowOnRight ? evilConversionId : BiomeConversionID.Hallow;
            int rightConversion = hallowOnRight ? BiomeConversionID.Hallow : evilConversionId;

            ApplyHardmodeVArm(vApexX, underworldY, surfaceY, -armSlope, stripeHalfWidth, inlandMinX, inlandMaxX, leftConversion, stripSeed);
            ApplyHardmodeVArm(vApexX, underworldY, surfaceY, +armSlope, stripeHalfWidth, inlandMinX, inlandMaxX, rightConversion, unchecked(stripSeed ^ 0x2F6E2B1));
        }

        private static void QueueHardmodeVForExistingStrips()
        {
            _hardmodeVProcessed = true;

            // Vanilla StartHardmode() paints its V centered around Main.maxTilesX / 2; skip that strip to avoid a double V,
            // but still seed initial Hardmode Chlorophyte across the active window's Underground Jungle.
            WorldCluster centerCluster = GetClusterForLocalX(WindowWidth / 2);
            int vanillaVStripId = centerCluster != null && centerCluster.Active
                ? GetStripId(centerCluster.LocalToGlobalX(WindowWidth / 2) / SliceWidth)
                : -1;

            if (centerCluster != null && centerCluster.Active)
            {
                int surfaceY = Math.Clamp((int)Main.worldSurface, 180, WindowHeight - 300);
                int rockY = Math.Clamp((int)Main.rockLayer, surfaceY + 80, WindowHeight - 250);
                int underworldY = Math.Clamp(Main.UnderworldLayer, rockY + 120, WindowHeight - 120);
                int minX = Math.Clamp(centerCluster.LocalStartX + 40, 20, WindowWidth - 20);
                int maxX = Math.Clamp(centerCluster.LocalEndX - 40, minX + 100, WindowWidth - 20);
                double areaScale = ((maxX - minX) * (double)WindowHeight) / (4200.0 * 1200.0);
                var rng = new Random(unchecked(MasterSeed ^ vanillaVStripId * 7919 ^ 0x3B9ACA07));
                SeedJungleChlorophyteInBuffer(rng, minX, maxX, rockY, underworldY, areaScale, baseAttempts: 85);
                _mapDirty = true;
                if (Main.netMode == NetmodeID.Server)
                    InvalidateServerClientSectionsForRange(centerCluster.LocalStartSlice, centerCluster.SliceCount);
            }

            HashSet<int> allStrips = CollectAllGeneratedStripIds();
            var alreadyQueued = new HashSet<int>(PendingHardmodeVStrips);
            int added = 0;

            foreach (int stripId in allStrips)
            {
                if (stripId == vanillaVStripId || stripId < 0 || stripId > LastStripId)
                    continue;
                if (!IsStripAlreadyOnDisk(stripId))
                    continue;
                if (alreadyQueued.Add(stripId))
                {
                    PendingHardmodeVStrips.Enqueue(stripId);
                    added++;
                }
            }

            if (added > 0)
            {
                FlushActiveWindowToDisk(sync: true);
                FlushPendingDiskWrites();
                ModContent.GetInstance<infiniteworlds>()?.Logger.Info($"[infiniteworlds] Queued Hardmode V generation for {added} existing world(s).");
            }
        }

        private static void ProcessNextPendingHardmodeVStrip()
        {
            while (PendingHardmodeVStrips.Count > 0)
            {
                int stripId = PendingHardmodeVStrips.Dequeue();
                if (!IsStripAlreadyOnDisk(stripId))
                    continue;

                ApplyHardmodeVToExistingStrip(stripId);
                break;
            }
        }

        private static void ApplyHardmodeVToExistingStrip(int stripId)
        {
            int stripStartSlice = stripId * StripSlices;
            int sliceCount = Math.Min(StripSlices, TotalSlices - stripStartSlice);
            if (sliceCount <= 0)
                return;

            // If any slice of this strip is currently loaded in an active cluster, flush its latest player edits first
            bool anyLoadedInCluster = false;
            for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
            {
                WorldCluster c = Clusters[cIdx];
                if (!c.Active)
                    continue;

                for (int offset = 0; offset < c.SliceCount; offset++)
                {
                    int gs = c.GetGlobalSliceAtOffset(offset);
                    if (gs >= stripStartSlice && gs < stripStartSlice + sliceCount)
                    {
                        anyLoadedInCluster = true;
                        break;
                    }
                }
                if (anyLoadedInCluster)
                    break;
            }

            if (anyLoadedInCluster)
            {
                FlushActiveWindowToDisk(sync: true);
                FlushPendingDiskWrites();
            }

            var slices = new SliceData[sliceCount];
            for (int i = 0; i < sliceCount; i++)
            {
                SliceData sd = TryGetSliceDataForEdit(stripStartSlice + i);
                if (sd == null || sd.Types.Length != SliceWidth * WindowHeight)
                    return;
                slices[i] = sd;
            }

            bool stripIsCrimson = StripMetadataSystem.TryGet(stripId, out StripMetadata meta)
                ? meta.IsCrimson
                : ((((stripId - StartStripId) & 1) == 0) ? WorldGen.crimson : !WorldGen.crimson);

            int stripSeed = unchecked(MasterSeed + stripId * 7919 + 104729);
            int savedNetMode = Main.netMode;
            bool savedWorldGen = WorldGen.gen;
            Chest[] savedChests = Main.chest;
            Sign[] savedSigns = Main.sign;
            Item[] savedItems = Main.item;
            int savedNumLiquid = Liquid.numLiquid;
            int savedNumLiquidBuffer = LiquidBuffer.numLiquidBuffer;
            List<TileEntity> savedTileEntities = null;
            LiveTileBufferBackup liveTileBackup = null;
            bool applied = false;

            try
            {
                _isGeneratingStrip = true;
                WorldGen.gen = true;
                Main.netMode = NetmodeID.SinglePlayer;
                liveTileBackup = CaptureOrReuseTileBackup();

                lock (TileEntity.EntityCreationLock)
                {
                    savedTileEntities = new List<TileEntity>(TileEntity.ByID.Values);
                    TileEntity.ByID.Clear();
                    TileEntity.ByPosition.Clear();
                }

                PrepareScratchEntityArrays();
                Main.chest = _scratchChests;
                Main.sign = _scratchSigns;
                Main.item = _scratchItems;
                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;

                for (int i = 0; i < sliceCount; i++)
                    CopySliceTilesToBuffer(slices[i], i * SliceWidth);

                ApplyHardmodeVToBuffer(stripSeed, cropStartX: 0, sliceCount, stripIsCrimson);

                int surfaceY = Math.Clamp((int)Main.worldSurface, 180, WindowHeight - 300);
                int rockY = Math.Clamp((int)Main.rockLayer, surfaceY + 80, WindowHeight - 250);
                int underworldY = Math.Clamp(Main.UnderworldLayer, rockY + 120, WindowHeight - 120);
                int stripMinX = Math.Clamp(40, 20, WindowWidth - 20);
                int stripMaxX = Math.Clamp(sliceCount * SliceWidth - 40, stripMinX + 100, WindowWidth - 20);
                double areaScale = ((stripMaxX - stripMinX) * (double)WindowHeight) / (4200.0 * 1200.0);
                var chloroRng = new Random(unchecked(stripSeed ^ 0x3B9ACA07));
                SeedJungleChlorophyteInBuffer(chloroRng, stripMinX, stripMaxX, rockY, underworldY, areaScale, baseAttempts: 85);

                for (int i = 0; i < sliceCount; i++)
                    CopyBufferTilesIntoSlice(i * SliceWidth, slices[i]);

                applied = true;
            }
            catch (Exception ex)
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"Failed to apply Hardmode V to strip {stripId}: {ex.Message}");
            }
            finally
            {
                liveTileBackup?.Restore();
                Main.chest = savedChests;
                Main.sign = savedSigns;
                Main.item = savedItems;

                if (savedTileEntities != null)
                {
                    lock (TileEntity.EntityCreationLock)
                    {
                        TileEntity.ByID.Clear();
                        TileEntity.ByPosition.Clear();
                        foreach (TileEntity te in savedTileEntities)
                        {
                            TileEntity.ByID[te.ID] = te;
                            TileEntity.ByPosition[te.Position] = te;
                        }
                    }
                }

                Liquid.numLiquid = savedNumLiquid;
                LiquidBuffer.numLiquidBuffer = savedNumLiquidBuffer;
                WorldGen.gen = savedWorldGen;
                Main.netMode = savedNetMode;
                _isGeneratingStrip = false;
            }

            if (!applied)
                return;

            for (int i = 0; i < sliceCount; i++)
                EnqueueSliceSave(stripStartSlice + i, slices[i]);

            // If any slices of this strip are currently visible in an active cluster, update them live
            if (anyLoadedInCluster)
            {
                for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
                {
                    WorldCluster c = Clusters[cIdx];
                    if (!c.Active)
                        continue;

                    bool clusterTouched = false;
                    for (int offset = 0; offset < c.SliceCount; offset++)
                    {
                        int gs = c.GetGlobalSliceAtOffset(offset);
                        int relIdx = gs - stripStartSlice;
                        if (relIdx < 0 || relIdx >= sliceCount)
                            continue;

                        int localStartX = (c.LocalStartSlice + offset) * SliceWidth;
                        CopySliceTilesToBuffer(slices[relIdx], localStartX);
                        FrameTileColumns(Math.Max(c.LocalStartX + 2, localStartX), Math.Min(c.LocalEndX - 3, localStartX + SliceWidth - 1));
                        clusterTouched = true;
                    }

                    if (clusterTouched)
                    {
                        _mapDirty = true;
                        if (Main.netMode == NetmodeID.Server)
                            InvalidateServerClientSectionsForRange(c.LocalStartSlice, c.SliceCount);
                    }
                }
            }
        }

        private static void ApplyHardmodeVArm(
            int apexX,
            int underworldY,
            int surfaceY,
            double horizontalPerRiseY,
            int halfWidth,
            int minX,
            int maxX,
            int biomeConversionId,
            int seed)
        {
            // WorldGen.Convert skips tiles with |k - i| + |l - j| >= 6.
            // Using size: 2 guarantees every tile in the 5x5 block satisfies |dx| + |dy| <= 4 < 6,
            // so stepping by 5 in X and Y fills the diagonal stripe solidly with zero grid-dot artifacts.
            const int convertSize = 2;
            const int step = convertSize * 2 + 1; // 5
            int topY = Math.Max(80, surfaceY - 100);
            uint uSeed = unchecked((uint)seed);

            for (int y = topY; y < underworldY; y += step)
            {
                int rise = underworldY - y;
                double meander = Math.Sin(y * 0.018 + (uSeed & 0xFF) * 0.05) * 10.0;
                int centerX = (int)Math.Round(apexX + rise * horizontalPerRiseY + meander);

                // Subtle organic left/right edge variation so the V boundary looks natural like vanilla GERunner
                int leftJitter = (int)(HashUInt(y, 17, uSeed) % 7u) - 3;
                int rightJitter = (int)(HashUInt(y, 53, uSeed) % 7u) - 3;
                int startX = Math.Max(minX, centerX - halfWidth + leftJitter);
                int endX = Math.Min(maxX, centerX + halfWidth + rightJitter);
                if (startX > endX)
                    continue;

                for (int tx = startX; tx <= endX; tx += step)
                {
                    WorldGen.Convert(tx, y, biomeConversionId, size: convertSize, tiles: true, walls: true);
                }

                // Cover any trailing 1..4 tiles at the right edge cleanly
                if ((endX - startX) % step != 0)
                {
                    WorldGen.Convert(endX, y, biomeConversionId, size: convertSize, tiles: true, walls: true);
                }
            }
        }

        /// <summary>
        /// Prevents a vanilla Dungeon from being sliced along the cropped left edge of the final world strip.
        /// Returns true if a sliced edge Dungeon was dissolved.
        /// </summary>
        private static bool CleanSlicedEdgeDungeon(int cropStartX, int sliceCount)
        {
            if (cropStartX <= 0)
                return false;

            const int edgeBand = 160;
            if (!RegionHasDungeonBrick(cropStartX - 8, cropStartX + edgeBand))
                return false;

            int clearStartX = Math.Max(10, cropStartX - 10);
            int clearEndX = Math.Min(WindowWidth - 10, cropStartX + 650);
            DissolveDungeonInRange(clearStartX, clearEndX, preservePlayerBuilds: false);
            return true;
        }

        private static bool RegionHasDungeonBrick(int minX, int maxX)
        {
            int startX = Math.Clamp(minX, 10, WindowWidth - 10);
            int endX = Math.Clamp(maxX, startX, WindowWidth - 10);
            int minY = Math.Max(60, (int)(Main.worldSurface * 0.45));
            int maxY = Math.Min(WindowHeight - 40, Main.UnderworldLayer);

            for (int x = startX; x <= endX; x += 4)
            {
                for (int y = minY; y <= maxY; y += 4)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && IsDungeonBrick(t.TileType))
                        return true;
                }
            }
            return false;
        }

        private static bool IsDungeonBrick(ushort tileType)
        {
            return tileType is TileID.BlueDungeonBrick
                or TileID.GreenDungeonBrick
                or TileID.PinkDungeonBrick
                or TileID.CrackedBlueDungeonBrick
                or TileID.CrackedGreenDungeonBrick
                or TileID.CrackedPinkDungeonBrick;
        }

        private static bool IsDungeonWall(ushort wallType)
        {
            return wallType is WallID.BlueDungeonUnsafe
                or WallID.BlueDungeonSlabUnsafe
                or WallID.BlueDungeonTileUnsafe
                or WallID.GreenDungeonUnsafe
                or WallID.GreenDungeonSlabUnsafe
                or WallID.GreenDungeonTileUnsafe
                or WallID.PinkDungeonUnsafe
                or WallID.PinkDungeonSlabUnsafe
                or WallID.PinkDungeonTileUnsafe;
        }

        private static void DissolveDungeonInRange(int startX, int endX, bool preservePlayerBuilds)
        {
            int minX = Math.Clamp(startX, 10, WindowWidth - 10);
            int maxX = Math.Clamp(endX, minX, WindowWidth - 10);
            int surfaceY = Math.Clamp((int)Main.worldSurface, 160, WindowHeight - 200);
            int rockY = Math.Clamp((int)Main.rockLayer, surfaceY + 60, WindowHeight - 150);

            // Only clear dungeon chests during fresh generation; on live worlds preserve player storage
            if (!preservePlayerBuilds)
            {
                for (int i = 0; i < Main.maxChests; i++)
                {
                    Chest c = Main.chest[i];
                    if (c == null || c.x + 1 < minX || c.x > maxX || c.y < 1 || c.y >= WindowHeight - 2)
                        continue;

                    Tile t = Main.tile[c.x, c.y];
                    if (IsDungeonWall(t.WallType) || IsDungeonBrick(Main.tile[c.x, c.y + 2].TileType))
                    {
                        // Clear full 2x2 chest tile footprint so no orphaned half-chest remains
                        for (int cx = c.x; cx <= c.x + 1 && cx < WindowWidth; cx++)
                        {
                            for (int cy = c.y; cy <= c.y + 1 && cy < WindowHeight; cy++)
                                ClearTileGeometry(Main.tile[cx, cy]);
                        }
                        Main.chest[i] = null;
                    }
                }
            }

            for (int x = minX; x <= maxX; x++)
            {
                for (int y = 60; y < WindowHeight - 20; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (preservePlayerBuilds && t.WallType > WallID.None && Main.wallHouse[t.WallType])
                        continue;

                    bool isDungeonTile = t.HasTile && (IsDungeonBrick(t.TileType) || t.TileType == TileID.Spikes);
                    bool isDungeonBg = IsDungeonWall(t.WallType);
                    if (!isDungeonTile && !isDungeonBg)
                        continue;

                    if (preservePlayerBuilds && !isDungeonTile && (IsProtectedTile(t) || HasProtectedTileAbove(x, y)))
                        continue;

                    if (y < surfaceY - 15)
                    {
                        if (!preservePlayerBuilds || isDungeonTile || !IsProtectedTile(t))
                            ClearTileGeometry(t);
                        t.WallType = WallID.None;
                        t.LiquidAmount = 0;
                    }
                    else
                    {
                        if (isDungeonTile)
                        {
                            t.TileType = y < rockY ? TileID.Dirt : TileID.Stone;
                            t.Slope = SlopeType.Solid;
                            t.IsHalfBlock = false;
                        }
                        else if (t.HasTile && !IsBlendableTerrainTile(t.TileType) && (!preservePlayerBuilds || !IsProtectedTile(t)))
                        {
                            ClearTileGeometry(t);
                        }

                        if (isDungeonBg)
                            t.WallType = y < rockY ? WallID.DirtUnsafe : WallID.CaveUnsafe;
                    }
                }
            }
        }

        private static uint HashUInt(int a, int b, uint seed)
        {
            unchecked
            {
                uint h = (uint)a * 374761393u + (uint)b * 668265263u + seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }

        private static T[] CreateEmptyArray<T>(int length, Func<T> factory)
        {
            var arr = new T[length];
            for (int i = 0; i < length; i++)
                arr[i] = factory();
            return arr;
        }

        private sealed class LiveTileBufferBackup
        {
            private readonly int _width;
            private readonly int _height;
            private readonly TileTypeData[] _types;
            private readonly WallTypeData[] _walls;
            private readonly LiquidData[] _liquids;
            private readonly TileWallWireStateData[] _states;
            private readonly TileWallBrightnessInvisibilityData[] _brightness;

            public LiveTileBufferBackup(int width, int height)
            {
                _width = width;
                _height = height;
                int count = width * height;
                _types = new TileTypeData[count];
                _walls = new WallTypeData[count];
                _liquids = new LiquidData[count];
                _states = new TileWallWireStateData[count];
                _brightness = new TileWallBrightnessInvisibilityData[count];
            }

            public bool MatchesDimensions(int width, int height) => _width == width && _height == height;

            public void CaptureFromCurrentTilemap()
            {
                if (IsColumnMajorTilemap())
                {
                    CopyWindowFromTilemap(_types);
                    CopyWindowFromTilemap(_walls);
                    CopyWindowFromTilemap(_liquids);
                    CopyWindowFromTilemap(_states);
                    CopyWindowFromTilemap(_brightness);
                }
                else
                {
                    int idx = 0;
                    for (int x = 0; x < _width; x++)
                    {
                        for (int y = 0; y < _height; y++)
                        {
                            Tile tile = Main.tile[x, y];
                            _types[idx] = tile.Get<TileTypeData>();
                            _walls[idx] = tile.Get<WallTypeData>();
                            _liquids[idx] = tile.Get<LiquidData>();
                            _states[idx] = tile.Get<TileWallWireStateData>();
                            _brightness[idx] = tile.Get<TileWallBrightnessInvisibilityData>();
                            idx++;
                        }
                    }
                }
            }

            public void Restore()
            {
                if (IsColumnMajorTilemap())
                {
                    CopyWindowToTilemap(_types);
                    CopyWindowToTilemap(_walls);
                    CopyWindowToTilemap(_liquids);
                    CopyWindowToTilemap(_states);
                    CopyWindowToTilemap(_brightness);
                }
                else
                {
                    int idx = 0;
                    for (int x = 0; x < _width; x++)
                    {
                        for (int y = 0; y < _height; y++)
                        {
                            Tile tile = Main.tile[x, y];
                            tile.Get<TileTypeData>() = _types[idx];
                            tile.Get<WallTypeData>() = _walls[idx];
                            tile.Get<LiquidData>() = _liquids[idx];
                            tile.Get<TileWallWireStateData>() = _states[idx];
                            tile.Get<TileWallBrightnessInvisibilityData>() = _brightness[idx];
                            idx++;
                        }
                    }
                }
            }

            private void CopyWindowFromTilemap<T>(T[] dest) where T : unmanaged, ITileData
            {
                for (int x = 0; x < _width; x++)
                {
                    var src = MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), _height);
                    src.CopyTo(dest.AsSpan(x * _height, _height));
                }
            }

            private void CopyWindowToTilemap<T>(T[] src) where T : unmanaged, ITileData
            {
                for (int x = 0; x < _width; x++)
                {
                    var dst = MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), _height);
                    src.AsSpan(x * _height, _height).CopyTo(dst);
                }
            }
        }

        /// <summary>
        /// Snapshots all other loaded mods' ModSystem world data (via SaveWorldData/LoadWorldData)
        /// and vanilla world progression flags before off-screen strip generation runs WorldGen.GenerateWorld,
        /// preventing mods (Fargo's Mutant, Fargo's Souls, The Stars Above, etc.) from resetting live
        /// progression, Eternity/Masochist mode, or world flags during mid-playthrough continent generation.
        /// </summary>
        private sealed class ModWorldStateSnapshot
        {
            private readonly List<(ModSystem System, TagCompound Tag)> _modSystems = new();

            private bool _hardMode;
            private bool _downedBoss1, _downedBoss2, _downedBoss3;
            private bool _downedSlimeKing, _downedQueenBee, _downedQueenSlime, _downedDeerclops;
            private bool _downedMech1, _downedMech2, _downedMech3, _downedMechAny;
            private bool _downedPlant, _downedGolem, _downedFishron, _downedEmpress, _downedCultist, _downedMoonlord;
            private bool _downedSolar, _downedVortex, _downedNebula, _downedStardust;
            private bool _downedGoblins, _downedPirates, _downedMartians, _downedFrost;
            private bool _downedHalloweenTree, _downedHalloweenKing;
            private bool _downedChristmasTree, _downedChristmasSantank, _downedChristmasIceQueen;
            private bool _downedClown;
            private bool _dd2T1, _dd2T2, _dd2T3;
            private bool _savedGoblin, _savedWizard, _savedMechanic, _savedStylist, _savedAngler, _savedTaxCollector, _savedGolfer, _savedBartender;
            private bool _combatBook1, _combatBook2, _peddlersSatchel;
            private bool _shadowOrbSmashed;
            private int _altarCount;
            private bool _bloodMoon, _eclipse, _slimeRain;
            private int _invasionType, _invasionSize, _invasionSizeStart;
            private double _invasionX;

            public static ModWorldStateSnapshot Capture()
            {
                var snap = new ModWorldStateSnapshot
                {
                    _hardMode = Main.hardMode,
                    _downedBoss1 = NPC.downedBoss1,
                    _downedBoss2 = NPC.downedBoss2,
                    _downedBoss3 = NPC.downedBoss3,
                    _downedSlimeKing = NPC.downedSlimeKing,
                    _downedQueenBee = NPC.downedQueenBee,
                    _downedQueenSlime = NPC.downedQueenSlime,
                    _downedDeerclops = NPC.downedDeerclops,
                    _downedMech1 = NPC.downedMechBoss1,
                    _downedMech2 = NPC.downedMechBoss2,
                    _downedMech3 = NPC.downedMechBoss3,
                    _downedMechAny = NPC.downedMechBossAny,
                    _downedPlant = NPC.downedPlantBoss,
                    _downedGolem = NPC.downedGolemBoss,
                    _downedFishron = NPC.downedFishron,
                    _downedEmpress = NPC.downedEmpressOfLight,
                    _downedCultist = NPC.downedAncientCultist,
                    _downedMoonlord = NPC.downedMoonlord,
                    _downedSolar = NPC.downedTowerSolar,
                    _downedVortex = NPC.downedTowerVortex,
                    _downedNebula = NPC.downedTowerNebula,
                    _downedStardust = NPC.downedTowerStardust,
                    _downedGoblins = NPC.downedGoblins,
                    _downedPirates = NPC.downedPirates,
                    _downedMartians = NPC.downedMartians,
                    _downedFrost = NPC.downedFrost,
                    _downedHalloweenTree = NPC.downedHalloweenTree,
                    _downedHalloweenKing = NPC.downedHalloweenKing,
                    _downedChristmasTree = NPC.downedChristmasTree,
                    _downedChristmasSantank = NPC.downedChristmasSantank,
                    _downedChristmasIceQueen = NPC.downedChristmasIceQueen,
                    _downedClown = NPC.downedClown,
                    _dd2T1 = DD2Event.DownedInvasionT1,
                    _dd2T2 = DD2Event.DownedInvasionT2,
                    _dd2T3 = DD2Event.DownedInvasionT3,
                    _savedGoblin = NPC.savedGoblin,
                    _savedWizard = NPC.savedWizard,
                    _savedMechanic = NPC.savedMech,
                    _savedStylist = NPC.savedStylist,
                    _savedAngler = NPC.savedAngler,
                    _savedTaxCollector = NPC.savedTaxCollector,
                    _savedGolfer = NPC.savedGolfer,
                    _savedBartender = NPC.savedBartender,
                    _combatBook1 = NPC.combatBookWasUsed,
                    _combatBook2 = NPC.combatBookVolumeTwoWasUsed,
                    _peddlersSatchel = NPC.peddlersSatchelWasUsed,
                    _shadowOrbSmashed = WorldGen.shadowOrbSmashed,
                    _altarCount = WorldGen.altarCount,
                    _bloodMoon = Main.bloodMoon,
                    _eclipse = Main.eclipse,
                    _slimeRain = Main.slimeRain,
                    _invasionType = Main.invasionType,
                    _invasionSize = Main.invasionSize,
                    _invasionSizeStart = Main.invasionSizeStart,
                    _invasionX = Main.invasionX
                };

                Mod[] mods = ModLoader.Mods;
                if (mods != null)
                {
                    for (int i = 0; i < mods.Length; i++)
                    {
                        Mod mod = mods[i];
                        if (mod == null || mod.Name == "ModLoader" || mod.Name == "infiniteworlds")
                            continue;

                        foreach (ModSystem sys in mod.GetContent<ModSystem>())
                        {
                            if (sys == null)
                                continue;

                            try
                            {
                                var saveMethod = sys.GetType().GetMethod("SaveWorldData");
                                if (saveMethod == null || saveMethod.DeclaringType == typeof(ModSystem))
                                    continue;

                                var tag = new TagCompound();
                                sys.SaveWorldData(tag);
                                snap._modSystems.Add((sys, tag));
                            }
                            catch
                            {
                                // Defensive: never let a third-party ModSystem break strip generation
                            }
                        }
                    }
                }

                return snap;
            }

            public void RestoreVanillaProgression()
            {
                Main.hardMode = _hardMode;
                NPC.downedBoss1 = _downedBoss1;
                NPC.downedBoss2 = _downedBoss2;
                NPC.downedBoss3 = _downedBoss3;
                NPC.downedSlimeKing = _downedSlimeKing;
                NPC.downedQueenBee = _downedQueenBee;
                NPC.downedQueenSlime = _downedQueenSlime;
                NPC.downedDeerclops = _downedDeerclops;
                NPC.downedMechBoss1 = _downedMech1;
                NPC.downedMechBoss2 = _downedMech2;
                NPC.downedMechBoss3 = _downedMech3;
                NPC.downedMechBossAny = _downedMechAny;
                NPC.downedPlantBoss = _downedPlant;
                NPC.downedGolemBoss = _downedGolem;
                NPC.downedFishron = _downedFishron;
                NPC.downedEmpressOfLight = _downedEmpress;
                NPC.downedAncientCultist = _downedCultist;
                NPC.downedMoonlord = _downedMoonlord;
                NPC.downedTowerSolar = _downedSolar;
                NPC.downedTowerVortex = _downedVortex;
                NPC.downedTowerNebula = _downedNebula;
                NPC.downedTowerStardust = _downedStardust;
                NPC.downedGoblins = _downedGoblins;
                NPC.downedPirates = _downedPirates;
                NPC.downedMartians = _downedMartians;
                NPC.downedFrost = _downedFrost;
                NPC.downedHalloweenTree = _downedHalloweenTree;
                NPC.downedHalloweenKing = _downedHalloweenKing;
                NPC.downedChristmasTree = _downedChristmasTree;
                NPC.downedChristmasSantank = _downedChristmasSantank;
                NPC.downedChristmasIceQueen = _downedChristmasIceQueen;
                NPC.downedClown = _downedClown;
                DD2Event.DownedInvasionT1 = _dd2T1;
                DD2Event.DownedInvasionT2 = _dd2T2;
                DD2Event.DownedInvasionT3 = _dd2T3;
                NPC.savedGoblin = _savedGoblin;
                NPC.savedWizard = _savedWizard;
                NPC.savedMech = _savedMechanic;
                NPC.savedStylist = _savedStylist;
                NPC.savedAngler = _savedAngler;
                NPC.savedTaxCollector = _savedTaxCollector;
                NPC.savedGolfer = _savedGolfer;
                NPC.savedBartender = _savedBartender;
                NPC.combatBookWasUsed = _combatBook1;
                NPC.combatBookVolumeTwoWasUsed = _combatBook2;
                NPC.peddlersSatchelWasUsed = _peddlersSatchel;
                WorldGen.shadowOrbSmashed = _shadowOrbSmashed;
                WorldGen.altarCount = _altarCount;
                Main.bloodMoon = _bloodMoon;
                Main.eclipse = _eclipse;
                Main.slimeRain = _slimeRain;
                Main.invasionType = _invasionType;
                Main.invasionSize = _invasionSize;
                Main.invasionSizeStart = _invasionSizeStart;
                Main.invasionX = _invasionX;
            }

            public void Restore()
            {
                RestoreVanillaProgression();

                for (int i = 0; i < _modSystems.Count; i++)
                {
                    try
                    {
                        _modSystems[i].System.LoadWorldData(_modSystems[i].Tag);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
