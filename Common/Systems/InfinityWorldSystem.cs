using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.GameContent.Generation;
using Terraria.ID;
using Terraria.Localization;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.WorldBuilding;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem : ModSystem
    {
        public const int TotalWorldWidth = 20_000_000;
        public const int SliceWidth = 200;
        public const int TotalSlices = TotalWorldWidth / SliceWidth; // 100,000 slices (0..99,999)

        // Dynamic runtime world buffer dimensions (Small: 4200x1200, Medium: 6400x1800, Large: 8400x2400)
        // Each strip is the full world size (uncut, keeping both West and East Oceans on every strip).
        public static int WindowWidth { get; private set; } = 4200;
        public static int WindowHeight { get; private set; } = 1200;
        public static int WindowSlices { get; private set; } = 21;
        public static int StripSlices { get; private set; } = 21;
        public static int LastStripId { get; private set; } = (TotalSlices - 1) / 21;
        public static int StartStripId { get; private set; } = (TotalSlices / 2) / 21;
        public static int MaxClusters { get; private set; } = 2;

        internal const int BlendHalfWidth = 120; // 240-tile smooth transition across every strip seam
        internal const int CurrentSliceFormatVersion = 5;
        internal const int CurrentSeamBlendVersion = 2;
        internal const int MaxCachedSlices = 64;
        internal const int TetherEdgeMargin = 400; // Minimum back-edge margin when unified or when all slots are full
        internal const int SplitEdgeMargin = 240;  // Minimum back-edge margin inside a split cluster
        internal const int NpcActiveEdgeMargin = 60;
        internal const int NpcSpawnEdgeMargin = 80;

        public static bool IsInfinityWorld;
        public static bool IsSplitMode;
        public static bool IsDenseLargeLayout;
        public static int GlobalSpawnX;
        public static int MasterSeed;
        public static int MasterOceanLevelY;
        public static int LoopStartSlice { get; internal set; }
        public static int LoopSliceCount { get; internal set; }
        public static bool IsWorldLoopActive => LoopSliceCount > 0;
        public static bool AllowNewContinentGeneration => InfinityServerConfig.Instance?.AllowNewContinentGeneration ?? true;

        public static WorldCluster[] Clusters { get; private set; } = CreateUnifiedClusters(21, 0);

        public static int GlobalOriginSlice
        {
            get => Clusters.Length > 0 ? Clusters[0].GlobalOriginSlice : 0;
            set
            {
                if (Clusters.Length > 0)
                    Clusters[0].GlobalOriginSlice = value;
            }
        }

        internal static bool IsGeneratingStrip => _isGeneratingStrip;
        internal static bool IsShifting => _isShifting;

        private static readonly HashSet<int> GeneratedStrips = new();
        private static readonly HashSet<int> BlendedSeams = new();
        private static readonly HashSet<(int Left, int Right)> BlendedLoopSeams = new();

        // Async disk I/O & RAM cache state (Singleplayer + Server only)
        private static readonly ConcurrentDictionary<int, SliceData> SliceCache = new();
        private static readonly ConcurrentDictionary<int, SliceData> PendingWrites = new();
        private static readonly ConcurrentQueue<int> WriteQueue = new();
        private static readonly ConcurrentDictionary<int, byte> PrefetchInFlight = new();
        private static readonly ConcurrentDictionary<int, object> SliceFileLocks = new();
        private static readonly object WriterWorkerLock = new();
        private static Task _writerWorkerTask = Task.CompletedTask;
        private static string _cachedSliceDirectory;

        // Incremental /gen queue state
        private static readonly Queue<int> PreGenStripQueue = new();
        private static readonly List<float> StripGenDurationsSeconds = new();
        private static readonly Queue<int> PendingHardmodeVStrips = new();
        private static readonly Queue<int> PendingProgressionOreStrips = new();
        private static bool _hardmodeVProcessed;
        private static volatile bool _hardmodeGenPendingOrRunning;
        private static volatile bool _hardmodeCallbackRunning;
        private static int _hardmodePendingWaitTicks;
        private static int _hardmodeGenPostDelayTicks;

        internal static bool IsHardmodeGenerationActive =>
            _hardmodeGenPendingOrRunning || _hardmodeCallbackRunning || WorldGen.IsGeneratingHardMode;
        private static int _lastSyncedAltarCount;
        private static int _lastSyncedThoriumLodestoneSpawns;
        private static int _lastSyncedThoriumValadiumSpawns;
        private static bool _lastSyncedThoriumIllumite;
        private static int _preGenTotalQueued;
        private static int _preGenCompleted;
        private static int _preGenCooldownTicks;
        private static Stopwatch _preGenStopwatch;

        private static readonly int[] TetherWarnCooldown = new int[Main.maxPlayers];
        private static int _singleClusterCollapseTicks;

        private static readonly FieldInfo MapTilesField = Array.Find(
            typeof(WorldMap).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
            f => f.FieldType == typeof(MapTile[,]));

        private static bool _isGeneratingStrip;
        private static bool _isShifting;
        private static bool _needsInitialFrame;
        private static bool _pendingConvertExistingWorld;
        private static bool _mapDirty;
        private static int _registryScanCooldown;

        // Cached HUD string state (eliminates 60 string allocations/sec when coordinates don't change)
        private static int _hudLastDisplayX = int.MinValue;
        private static int _hudLastRegionId = -2;
        private static int _hudLastPreGenDone = -1;
        private static int _hudLastPreGenTotal = -1;
        private static bool _hudLastShowCoords;
        private static GameCulture _hudLastCulture;
        private static string _hudCachedText = string.Empty;

        public static bool IsSupportedWorldSize(int width, int height)
        {
            return (width == 4200 && height == 1200)
                || (width == 6400 && height == 1800)
                || (width == 8400 && height == 2400);
        }

        internal static void ConfigureWorldDimensions(int width, int height)
        {
            if (width == 6400 && height == 1800)
            {
                WindowWidth = 6400;
                WindowHeight = 1800;
                WindowSlices = 32;
                StripSlices = 32;       // Full Medium world (6,400 tiles) per strip, keeping both Oceans
                IsDenseLargeLayout = false;
                MaxClusters = 3;
            }
            else if (width == 8400 && height == 2400)
            {
                WindowWidth = 8400;
                WindowHeight = 2400;
                WindowSlices = 42;
                StripSlices = 42;       // Full Large world (8,400 tiles) per strip, keeping both Oceans
                IsDenseLargeLayout = InfinityServerConfig.UseDenseLargeClusters;
                MaxClusters = IsDenseLargeLayout ? 5 : 4;
            }
            else
            {
                WindowWidth = 4200;
                WindowHeight = 1200;
                WindowSlices = 21;
                StripSlices = 21;       // Full Small world (4,200 tiles) per strip, keeping both Oceans
                IsDenseLargeLayout = false;
                MaxClusters = 2;
            }

            LastStripId = (TotalSlices - 1) / StripSlices;
            StartStripId = (TotalSlices / 2) / StripSlices;
        }

        public static int WrapGlobalSlice(int globalSlice)
        {
            if (LoopSliceCount <= 0)
                return globalSlice;

            int rel = (globalSlice - LoopStartSlice) % LoopSliceCount;
            if (rel < 0)
                rel += LoopSliceCount;
            return LoopStartSlice + rel;
        }

        public static int WrapGlobalX(int globalX)
        {
            if (LoopSliceCount <= 0)
                return globalX;

            int startX = LoopStartSlice * SliceWidth;
            int width = LoopSliceCount * SliceWidth;
            int rel = (globalX - startX) % width;
            if (rel < 0)
                rel += width;
            return startX + rel;
        }

        internal static bool IsStripGeneratedOrOnDisk(int stripId) => IsStripAlreadyOnDisk(stripId);

        internal static (int StartSlice, int EndSlice) GetContiguousGeneratedSliceRange(int anchorSlice)
        {
            int anchorStrip = Math.Clamp(GetStripId(anchorSlice), 0, LastStripId);
            if (!IsStripAlreadyOnDisk(anchorStrip))
                anchorStrip = StartStripId;

            int minStrip = anchorStrip;
            while (minStrip > 0 && IsStripAlreadyOnDisk(minStrip - 1))
                minStrip--;

            int maxStrip = anchorStrip;
            while (maxStrip < LastStripId && IsStripAlreadyOnDisk(maxStrip + 1))
                maxStrip++;

            int startSlice = minStrip * StripSlices;
            int endSlice = Math.Min(TotalSlices, (maxStrip + 1) * StripSlices);
            return (startSlice, endSlice);
        }

        internal static bool RefreshLoopBounds()
        {
            int prevStart = LoopStartSlice;
            int prevCount = LoopSliceCount;

            bool loopEnabled = InfinityServerConfig.Instance?.LoopWorldEdges ?? false;
            if (!loopEnabled)
            {
                LoopStartSlice = 0;
                LoopSliceCount = 0;
            }
            else if (AllowNewContinentGeneration)
            {
                LoopStartSlice = 0;
                LoopSliceCount = TotalSlices;
            }
            else
            {
                WorldCluster primary = GetPrimaryActiveCluster();
                int anchorSlice = primary != null ? primary.GlobalOriginSlice : StartStripId * StripSlices;
                var (startSlice, endSlice) = GetContiguousGeneratedSliceRange(anchorSlice);
                int count = endSlice - startSlice;
                if (count >= WindowSlices)
                {
                    LoopStartSlice = startSlice;
                    LoopSliceCount = count;
                }
                else
                {
                    LoopStartSlice = 0;
                    LoopSliceCount = 0;
                }
            }

            return prevStart != LoopStartSlice || prevCount != LoopSliceCount;
        }

        internal static void ApplyLiveClusterConfigChange()
        {
            if (!IsInfinityWorld || Main.netMode == NetmodeID.MultiplayerClient)
                return;

            bool changed = false;

            if (!AllowNewContinentGeneration && PreGenStripQueue.Count > 0)
                CancelPreGen(notify: true);

            // Snapshot any cluster currently straddling a wrap boundary BEFORE changing loop bounds
            int oldLoopStart = LoopStartSlice;
            int oldLoopCount = LoopSliceCount;
            bool needUnwrapReload = false;
            var unwrapPlayerGlobalXs = new List<(Player Player, int GlobalX, float PosY)>();

            if (oldLoopCount > 0)
            {
                bool willLoop = InfinityServerConfig.Instance?.LoopWorldEdges ?? false;
                if (!willLoop)
                {
                    for (int i = 0; i < Clusters.Length; i++)
                    {
                        WorldCluster c = Clusters[i];
                        if (c.Active && c.GlobalOriginSlice + c.SliceCount > oldLoopStart + oldLoopCount)
                        {
                            needUnwrapReload = true;
                            break;
                        }
                    }

                    if (needUnwrapReload)
                    {
                        for (int pIdx = 0; pIdx < Main.maxPlayers; pIdx++)
                        {
                            Player p = Main.player[pIdx];
                            if (p != null && p.active && !p.dead)
                                unwrapPlayerGlobalXs.Add((p, LocalToGlobalX((int)(p.Center.X / 16f)), p.position.Y));
                        }

                        // Persist active wrapped slices while old loop math still maps them to exact disk indices
                        FlushActiveWindowToDisk(sync: false);
                    }
                }
            }

            if (RefreshLoopBounds())
                changed = true;

            if (needUnwrapReload)
            {
                int centerGlobalX = unwrapPlayerGlobalXs.Count > 0 ? unwrapPlayerGlobalXs[0].GlobalX : GlobalSpawnX;
                if (IsSplitMode)
                {
                    CollapseToUnifiedCenteredAt(centerGlobalX);
                }
                else
                {
                    int targetOrigin = Math.Clamp(centerGlobalX / SliceWidth - WindowSlices / 2, 0, TotalSlices - WindowSlices);
                    ReloadClusterToOrigin(Clusters[0], targetOrigin, forceReload: true, broadcast: false);
                }

                foreach (var entry in unwrapPlayerGlobalXs)
                {
                    if (TryGlobalToLocalX(entry.GlobalX, out int lx, out WorldCluster dest))
                    {
                        int clampedX = Math.Clamp(lx, dest.LocalStartX + 40, dest.LocalEndX - 42);
                        TeleportPlayerCleanly(entry.Player, new Vector2(clampedX * 16f - entry.Player.width * 0.5f, entry.PosY), TeleportationStyleID.RodOfDiscord);
                    }
                }
                changed = true;
            }

            if (WindowSlices == 42 && !IsSplitMode)
            {
                bool dense = InfinityServerConfig.UseDenseLargeClusters;
                if (dense != IsDenseLargeLayout)
                {
                    IsDenseLargeLayout = dense;
                    MaxClusters = dense ? 5 : 4;
                    int currentOrigin = Clusters.Length > 0 ? Clusters[0].GlobalOriginSlice : 0;
                    Clusters = CreateUnifiedClusters(WindowSlices, currentOrigin);
                    changed = true;
                }
            }

            if (changed && Main.netMode == NetmodeID.Server)
                BroadcastSyncClustersPacket();
        }

        internal static bool TryGetMapTilesArray(out MapTile[,] mapTiles)
        {
            if (Main.Map != null && MapTilesField?.GetValue(Main.Map) is MapTile[,] arr)
            {
                mapTiles = arr;
                return true;
            }

            mapTiles = null;
            return false;
        }

        private static WorldCluster[] CreateUnifiedClusters(int windowSlices, int originSlice)
        {
            bool dense = windowSlices == 42 && IsDenseLargeLayout;
            var layout = WorldCluster.GetSplitSlotLayout(windowSlices, dense);
            var clusters = new WorldCluster[layout.Length];
            for (int i = 0; i < layout.Length; i++)
            {
                clusters[i] = new WorldCluster
                {
                    Id = i,
                    Active = i == 0,
                    LocalStartSlice = i == 0 ? 0 : layout[i].StartSlice,
                    SliceCount = i == 0 ? windowSlices : layout[i].SliceCount,
                    GlobalOriginSlice = i == 0 ? originSlice : 0,
                    EmptyTicks = 0
                };
            }
            return clusters;
        }

        public static WorldCluster GetClusterForLocalX(int localX)
        {
            if (Clusters == null || Clusters.Length == 0)
                return null;

            if (!IsSplitMode)
                return Clusters[0];

            WorldCluster nearest = null;
            int bestDist = int.MaxValue;

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active)
                    continue;

                if (localX >= c.LocalStartX && localX < c.LocalEndX)
                    return c;

                int dist = localX < c.LocalStartX ? c.LocalStartX - localX : localX - c.LocalEndX;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    nearest = c;
                }
            }

            return nearest ?? Clusters[0];
        }

        public static WorldCluster GetClusterForPlayer(Player player)
        {
            if (player == null)
                return Clusters.Length > 0 ? Clusters[0] : null;

            return GetClusterForLocalX((int)(player.Center.X / 16f));
        }

        public static WorldCluster GetClusterForGlobalX(int globalX, int margin = 0)
        {
            if (Clusters == null)
                return null;

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (c.ContainsGlobalX(globalX, margin))
                    return c;
            }

            return null;
        }

        public static WorldCluster GetClusterContainingGlobalSlice(int globalSlice, WorldCluster exclude = null)
        {
            if (Clusters == null)
                return null;

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active || c == exclude)
                    continue;

                if (c.ContainsGlobalSlice(globalSlice))
                    return c;
            }

            return null;
        }

        public static int CountActiveClusters()
        {
            int count = 0;
            for (int i = 0; i < Clusters.Length; i++)
            {
                if (Clusters[i].Active)
                    count++;
            }
            return count;
        }

        public static int LocalToGlobalX(int localX)
        {
            WorldCluster c = GetClusterForLocalX(localX);
            return c != null ? c.LocalToGlobalX(localX) : localX;
        }

        /// <summary>Converts internal global tile X (0..TotalWorldWidth) to spawn-centered coordinate (spawn = 0, negative West, positive East).</summary>
        public static int ToDisplayX(int internalGlobalX) => internalGlobalX - GlobalSpawnX;

        /// <summary>Converts spawn-centered coordinate (spawn = 0, negative West, positive East) to internal global tile X.</summary>
        public static int FromDisplayX(long displayX)
        {
            long safeOffset = Math.Clamp(displayX, -TotalWorldWidth, TotalWorldWidth);
            return (int)Math.Clamp((long)GlobalSpawnX + safeOffset, 50L, TotalWorldWidth - 50L);
        }

        public static Vector2 GetSafeTeleportPosition(int localX, Player player, int? explicitFloorY = null)
        {
            int clampedX = Math.Clamp(localX, 50, WindowWidth - 52);
            int floorY = explicitFloorY.HasValue
                ? Math.Clamp(explicitFloorY.Value, 50, WindowHeight - 50)
                : FindSafeTeleportY(clampedX);
            float halfWidth = player != null ? player.width * 0.5f : 10f;
            float height = player != null ? player.height : 42f;
            return new Vector2(clampedX * 16f + 8f - halfWidth, floorY * 16f - height);
        }

        internal static List<string> BuildActiveRegionsSummary()
        {
            var lines = new List<string>(Clusters.Length);
            var playersByCluster = new List<string>[Clusters.Length];
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active)
                    continue;

                WorldCluster c = GetClusterForPlayer(p);
                if (c != null && c.Active && c.Id >= 0 && c.Id < playersByCluster.Length)
                {
                    playersByCluster[c.Id] ??= new List<string>(4);
                    playersByCluster[c.Id].Add(p.name);
                }
            }

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active)
                    continue;

                string who = playersByCluster[i] != null && playersByCluster[i].Count > 0
                    ? string.Join(", ", playersByCluster[i])
                    : ModLocalization.Get("Commands.Towns.Empty");
                int firstSlice = c.GetGlobalSliceAtOffset(0);
                int lastSlice = c.GetGlobalSliceAtOffset(Math.Max(0, c.SliceCount - 1));
                int stripStart = GetStripId(firstSlice);
                int stripEnd = GetStripId(lastSlice);
                string stripRange = stripStart == stripEnd
                    ? ModLocalization.Format("Commands.Towns.StripSingle", stripStart)
                    : ModLocalization.Format("Commands.Towns.StripRange", stripStart, stripEnd);
                lines.Add(ModLocalization.Format("Commands.Towns.RegionLine", c.Id + 1, $"{ToDisplayX(firstSlice * SliceWidth):N0}", $"{ToDisplayX((lastSlice + 1) * SliceWidth):N0}", stripRange, who));
            }

            return lines;
        }

        public static bool TryGlobalToLocalX(int globalX, out int localX, out WorldCluster cluster)
        {
            cluster = GetClusterForGlobalX(globalX);
            if (cluster != null)
            {
                localX = cluster.GlobalToLocalX(globalX);
                return true;
            }

            localX = -1;
            return false;
        }

        public static int GlobalToLocalX(int globalX)
        {
            if (TryGlobalToLocalX(globalX, out int localX, out _))
                return localX;

            WorldCluster fallback = !Main.dedServ && Main.LocalPlayer != null && Main.LocalPlayer.active
                ? GetClusterForPlayer(Main.LocalPlayer)
                : (Clusters.Length > 0 ? Clusters[0] : null);

            return fallback != null ? fallback.GlobalToLocalX(globalX) : globalX;
        }

        public static bool IsGlobalXLoaded(int globalX, int margin = 0)
        {
            return GetClusterForGlobalX(globalX, margin) != null;
        }

        public static int GetStripId(int globalSlice) => Math.Clamp(globalSlice, 0, TotalSlices - 1) / StripSlices;

        public static void ResetTetherWarnCooldown(int whoAmI)
        {
            if (whoAmI >= 0 && whoAmI < TetherWarnCooldown.Length)
                TetherWarnCooldown[whoAmI] = 0;
        }

        public static bool IsAdminCaller(CommandCaller caller)
        {
            if (Main.netMode == NetmodeID.SinglePlayer)
                return true;

            if (caller.CommandType == CommandType.Console || caller.Player == null)
                return true;

            if (!(InfinityServerConfig.Instance?.RestrictAdminCommands ?? true))
                return true;

            return NetMessage.DoesPlayerSlotCountAsAHost(caller.Player.whoAmI);
        }

        public override void Load()
        {
            SubworldLibraryCompat.Load();
            MagicStorageCompat.Load();
            FargosCompat.Load();
            StarsAboveCompat.Load();
            ThoriumCompat.Load();
            InfinitySpawnPlayer.LoadHooks();
            TownNpcRegistrySystem.Load();
            GlobalPylonSystem.Load();
            TravelItemsSystem.Load();
            OceanBiomeSystem.Load();
            StripMetadataSystem.Load();
            LoadMultiplayerHooks();
            LoadVisualShiftHooks();
            On_WorldGen.GenerateWorld += HookGenerateWorld;
            On_WorldGen.StartHardmode += HookStartHardmode;
            On_WorldGen.smCallBack += HookHardmodeCallback;
        }

        public override void Unload()
        {
            On_WorldGen.GenerateWorld -= HookGenerateWorld;
            On_WorldGen.StartHardmode -= HookStartHardmode;
            On_WorldGen.smCallBack -= HookHardmodeCallback;
            SubworldLibraryCompat.Unload();
            MagicStorageCompat.Unload();
            FargosCompat.Unload();
            StarsAboveCompat.Unload();
            ThoriumCompat.Unload();
            InfinitySpawnPlayer.UnloadHooks();
            TownNpcRegistrySystem.Unload();
            GlobalPylonSystem.Unload();
            TravelItemsSystem.Unload();
            OceanBiomeSystem.Unload();
            StripMetadataSystem.Unload();
            UnloadMultiplayerHooks();
            UnloadVisualShiftHooks();

            MapPersistenceSystem.Clear();
            StripMetadataSystem.Clear();
            ContinentAtlasOverlay.ClearCaches();
            InfinityPylonsMapLayer.ClearCaches();
            CancelPreGen(notify: false);
            ClearPendingLiveStripGeneration();
            FlushPendingDiskWrites();
            ClearCaches();
            ReleaseWorldGenScratchBuffers();
            IsInfinityWorld = false;
            IsSplitMode = false;
            _pendingConvertExistingWorld = false;
            _cachedSliceDirectory = null;
            _hudLastDisplayX = int.MinValue;
            _hudLastCulture = null;
            _hudCachedText = string.Empty;
            GeneratedStrips.Clear();
            StripGenDurationsSeconds.Clear();
            PendingHardmodeVStrips.Clear();
            PendingProgressionOreStrips.Clear();
            _hardmodeVProcessed = false;
            _hardmodeGenPendingOrRunning = false;
            _hardmodeCallbackRunning = false;
            _hardmodePendingWaitTicks = 0;
            _hardmodeGenPostDelayTicks = 0;
            _lastSyncedAltarCount = 0;
            _lastSyncedThoriumLodestoneSpawns = 0;
            _lastSyncedThoriumValadiumSpawns = 0;
            _lastSyncedThoriumIllumite = false;
            BlendedSeams.Clear();
            BlendedLoopSeams.Clear();
            Clusters = CreateUnifiedClusters(21, 0);
            _clusterPlayerBuckets = Array.Empty<List<Player>>();
        }

        public override void OnWorldLoad()
        {
            if (IsInfinityWorld || _isGeneratingStrip || SubworldLibraryCompat.IsSubworldActive || Main.netMode == NetmodeID.MultiplayerClient)
                return;

            // Defer pre-existing world conversion until tick 1 of PostUpdateWorld(), after WorldIO.Load()
            // has restored .twld modded tiles and called LoadWorldData() on every loaded mod.
            _pendingConvertExistingWorld = true;
        }

        private void ConvertExistingWorldToInfinity()
        {
            ConfigureWorldDimensions(Main.maxTilesX, Main.maxTilesY);
            IsInfinityWorld = true;
            IsSplitMode = false;

            int seed = Main.ActiveWorldFileData?.Seed ?? WorldGen._genRandSeed;
            if (seed == 0)
                seed = Main.worldID != 0 ? Main.worldID : unchecked((Main.worldName?.GetHashCode() ?? 0x517CC1B7) ^ 0x1F123BB5);
            MasterSeed = seed;

            _cachedSliceDirectory = GetSliceDirectory();
            Directory.CreateDirectory(_cachedSliceDirectory);
            _needsInitialFrame = false;

            TownNpcRegistrySystem.Clear();
            GlobalPylonSystem.Clear();
            StripMetadataSystem.Clear();
            GeneratedStrips.Clear();
            StripGenDurationsSeconds.Clear();
            PendingHardmodeVStrips.Clear();
            PendingProgressionOreStrips.Clear();
            BlendedSeams.Clear();
            BlendedLoopSeams.Clear();
            _hardmodeVProcessed = Main.hardMode;
            _lastSyncedAltarCount = WorldGen.altarCount;
            _lastSyncedThoriumLodestoneSpawns = ThoriumCompat.GetLodestoneSpawns();
            _lastSyncedThoriumValadiumSpawns = ThoriumCompat.GetValadiumSpawns();
            _lastSyncedThoriumIllumite = ThoriumCompat.IsIllumiteUnlocked();

            MasterOceanLevelY = ComputeInitialMasterOceanLevelY();

            int origSpawnX = Math.Clamp(Main.spawnTileX, 400, WindowWidth - 400);
            int startStripFirstSlice = StartStripId * StripSlices;
            GlobalSpawnX = startStripFirstSlice * SliceWidth + origSpawnX;
            int initialOrigin = Math.Clamp(startStripFirstSlice, 0, TotalSlices - WindowSlices);
            Clusters = CreateUnifiedClusters(WindowSlices, initialOrigin);

            // Snapshot the existing world as StartStripId without altering player-built frames or wiping existing .map exploration
            SaveStripSlicesFromCurrentBuffer(StartStripId, cropStartX: 0, sliceCount: StripSlices, cacheSlices: false);
            GeneratedStrips.Add(StartStripId);

            StripBiomeVisuals spawnVisuals = StripBiomeVisuals.CaptureCurrent(cropStartX: 0);
            StripMetadataSystem.RecordStrip(
                StartStripId,
                WorldGen.crimson,
                SpecialSeedState.CaptureCurrent().DetectFlavor(),
                hasDungeon: Main.dungeonX > 50 && Main.dungeonX < WindowWidth - 50,
                dungeonGlobalX: startStripFirstSlice * SliceWidth + Main.dungeonX,
                dungeonTileY: Main.dungeonY,
                broadcast: false,
                visuals: spawnVisuals);
            ThoriumCompat.CaptureStripCoordinates(StartStripId, cropStartX: 0);

            TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
            GlobalPylonSystem.CaptureActivePylonsIntoRegistry();

            RefreshLoopBounds();
            SyncWindowRegistriesAndCompat();
            BeginAsyncDiskDiagnosticsScan();

            Mod.Logger.Info($"[infiniteworlds] Expanded pre-existing world '{Main.worldName}' ({WindowWidth}x{WindowHeight}) into an Infinite World at Strip #{StartStripId}.");
        }

        public override void OnWorldUnload()
        {
            // Flush map whenever an active Infinity World is unloading (including before entering a SubworldLibrary subworld;
            // inside a subworld IsInfinityWorld is already false so subworlds never overwrite main-world maps).
            if (IsInfinityWorld && !Main.dedServ && Main.LocalPlayer != null)
            {
                MapPersistenceSystem.SaveActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
            }
            MapPersistenceSystem.Clear();
            ContinentAtlasOverlay.ResetScroll();
            CancelPreGen(notify: false);
            ClearPendingLiveStripGeneration();
            FlushPendingDiskWrites();
            ClearCaches();
            ReleaseWorldGenScratchBuffers();
        }

        public override void ClearWorld()
        {
            if (_isGeneratingStrip)
                return;

            // Flush map persistence BEFORE zeroing MasterSeed so pending writes go to the right world directory
            MapPersistenceSystem.Clear();
            ContinentAtlasOverlay.ResetScroll();
            CancelPreGen(notify: false);
            ClearPendingLiveStripGeneration();
            FlushPendingDiskWrites();
            ClearCaches();
            ReleaseWorldGenScratchBuffers();

            IsInfinityWorld = false;
            IsSplitMode = false;
            ConfigureWorldDimensions(4200, 1200);
            Clusters = CreateUnifiedClusters(WindowSlices, 0);
            GlobalSpawnX = 0;
            MasterSeed = 0;
            MasterOceanLevelY = 0;
            LoopStartSlice = 0;
            LoopSliceCount = 0;
            _needsInitialFrame = false;
            _pendingConvertExistingWorld = false;
            _mapDirty = false;
            _registryScanCooldown = 0;
            _singleClusterCollapseTicks = 0;
            _idlePreGenCooldownTicks = 0;
            _cachedSliceDirectory = null;
            _hudLastDisplayX = int.MinValue;
            ResetBackgroundParallaxOffset();
            Array.Clear(TetherWarnCooldown, 0, TetherWarnCooldown.Length);
            GeneratedStrips.Clear();
            StripGenDurationsSeconds.Clear();
            PendingHardmodeVStrips.Clear();
            PendingProgressionOreStrips.Clear();
            _hardmodeVProcessed = false;
            _hardmodeGenPendingOrRunning = false;
            _hardmodeCallbackRunning = false;
            _hardmodePendingWaitTicks = 0;
            _hardmodeGenPostDelayTicks = 0;
            _lastSyncedAltarCount = 0;
            _lastSyncedThoriumLodestoneSpawns = 0;
            _lastSyncedThoriumValadiumSpawns = 0;
            _lastSyncedThoriumIllumite = false;
            BlendedSeams.Clear();
            BlendedLoopSeams.Clear();
            TownNpcRegistrySystem.Clear();
            GlobalPylonSystem.Clear();
            StripMetadataSystem.Clear();
            FargosCompat.ClearWorldState();
            ThoriumCompat.ClearWorldState();
        }

        public override void ModifyWorldGenTasks(List<GenPass> tasks, ref double totalWeight)
        {
            if (SubworldLibraryCompat.IsSubworldActive)
                return;

            // Fargo's Souls' "GuaranteePyramid" pass runs an unguarded 1,000-iteration DunesBiome.Place() loop
            // whenever vanilla "Dunes" rolls 0 pyramids (or on Not the Bees / Remix / Zenith strips without Sand),
            // taking ~30s and piling dunes up to y = 0 which crashes vanilla "Mount Caves" and "Dungeon" (DungeonEnt).
            // Skip only that retry pass during off-screen strip gen and special seeds; Fargo's "GuaranteePyramidAgain"
            // and "CursedCoffinArena" still place the Pyramid and Cursed Coffin Arena cleanly via their own fallbacks.
            if (_isGeneratingStrip || WorldGen.notTheBees || WorldGen.remixWorldGen || WorldGen.everythingWorldGen)
            {
                tasks.RemoveAll(p => p.Name == "GuaranteePyramid");
            }

            // Defensive guard: ensure y = 0..25 stays clear before vanilla "Mount Caves" (which reads Main.tile[x, y - 25])
            int mountCavesIdx = tasks.FindIndex(p => p.Name == "Mount Caves");
            if (mountCavesIdx >= 0)
            {
                tasks.Insert(mountCavesIdx, new PassLegacy("Infinity: Sky Ceiling Safety", (_, _) =>
                {
                    int w = Main.maxTilesX;
                    for (int x = 0; x < w; x++)
                    {
                        for (int y = 0; y <= 25; y++)
                        {
                            Tile t = Main.tile[x, y];
                            if (t.HasTile)
                                t.HasTile = false;
                        }
                    }
                }));
            }

            if (_isGeneratingStrip && _pendingAlternatePreHardmodeOres)
            {
                int resetIdx = tasks.FindIndex(p => p.Name == "Reset");
                if (resetIdx >= 0)
                {
                    tasks.Insert(resetIdx + 1, new PassLegacy("Infinity: Strip Ore Tiers", (_, _) =>
                    {
                        ApplyPendingPreHardmodeOreOverrides();
                    }));
                }
            }

            if (IsSupportedWorldSize(Main.maxTilesX, Main.maxTilesY))
            {
                int terrainIdx = tasks.FindIndex(p => p.Name == "Terrain");
                if (terrainIdx >= 0)
                {
                    tasks.Insert(terrainIdx + 1, new PassLegacy("Infinity: Level Coastal Terrain", (_, _) =>
                    {
                        LevelCoastalTerrainAfterTerrainPass();
                    }));
                }
                else
                {
                    int dunesIdx = tasks.FindIndex(p => p.Name == "Dunes" || p.Name == "Ocean Sand");
                    if (dunesIdx >= 0)
                    {
                        tasks.Insert(dunesIdx, new PassLegacy("Infinity: Level Coastal Terrain", (_, _) =>
                        {
                            LevelCoastalTerrainAfterTerrainPass();
                        }));
                    }
                }

                int beachesIdx = tasks.FindIndex(p => p.Name == "Beaches");
                if (beachesIdx >= 0)
                {
                    tasks.Insert(beachesIdx, new PassLegacy("Infinity: Pin Ocean Sea Level", (_, _) =>
                    {
                        PinOceanShelfBeforeBeaches();
                    }));
                }
            }
        }

        public override void PreWorldGen()
        {
            if (_isGeneratingStrip || SubworldLibraryCompat.IsSubworldActive)
                return;

            ClearWorld();

            string dir = GetSliceDirectory();
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch
                {
                }
            }
        }

        public override void SaveWorldData(TagCompound tag)
        {
            // IsInfinityWorld is guaranteed false inside every subworld (cleared in ClearWorld / LoadWorldData),
            // so checking IsInfinityWorld without bailing on SubworldLibraryCompat.IsSubworldActive guarantees
            // main-world slices flush cleanly even if SubworldLibrary sets Current early during Enter().
            if (!IsInfinityWorld || _isGeneratingStrip || Main.netMode == NetmodeID.MultiplayerClient)
                return;

            TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
            GlobalPylonSystem.CaptureActivePylonsIntoRegistry();

            if (!Main.dedServ && Main.LocalPlayer != null)
            {
                MapPersistenceSystem.SaveActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                MapPersistenceSystem.FlushPendingWrites();
            }

            CancelPreGen(notify: false);
            ClearPendingLiveStripGeneration();
            // Drain older queued async writes FIRST so a stale background snapshot can never overwrite
            // the fresh synchronous flush of the active window below.
            FlushPendingDiskWrites();
            FlushActiveWindowToDisk(sync: true);
            FlushPendingDiskWrites();

            WorldCluster primary = GetPrimaryActiveCluster();
            int maxSaveOrigin = IsWorldLoopActive ? TotalSlices - 1 : TotalSlices - WindowSlices;
            int savedOrigin = primary != null
                ? Math.Clamp(primary.GlobalOriginSlice, 0, maxSaveOrigin)
                : 0;

            tag["IsInfinityWorld"] = true;
            tag["WindowWidth"] = WindowWidth;
            tag["WindowHeight"] = WindowHeight;
            tag["GlobalOriginSlice"] = savedOrigin;
            tag["GlobalSpawnX"] = GlobalSpawnX;
            tag["MasterSeed"] = MasterSeed;
            tag["MasterOceanLevelY"] = MasterOceanLevelY;
            tag["GeneratedStrips"] = new List<int>(GeneratedStrips);
            tag["StripGenDurationsSeconds"] = new List<float>(StripGenDurationsSeconds);
            tag["HardmodeVProcessed"] = _hardmodeVProcessed;
            if (PendingHardmodeVStrips.Count > 0)
                tag["PendingHardmodeVStrips"] = new List<int>(PendingHardmodeVStrips);
            tag["LastSyncedAltarCount"] = _lastSyncedAltarCount;
            tag["LastSyncedThoriumLodestone"] = _lastSyncedThoriumLodestoneSpawns;
            tag["LastSyncedThoriumValadium"] = _lastSyncedThoriumValadiumSpawns;
            tag["LastSyncedThoriumIllumite"] = _lastSyncedThoriumIllumite;
            if (PendingProgressionOreStrips.Count > 0)
                tag["PendingProgressionOreStrips"] = new List<int>(PendingProgressionOreStrips);
            tag["BlendedSeams"] = new List<int>(BlendedSeams);
            tag["SeamBlendVersion"] = CurrentSeamBlendVersion;

            TownNpcRegistrySystem.SaveToTag(tag);
            GlobalPylonSystem.SaveToTag(tag);
            StripMetadataSystem.SaveToTag(tag);
            ThoriumCompat.SaveToTag(tag);
        }

        public override void LoadWorldData(TagCompound tag)
        {
            if (_isGeneratingStrip)
                return;

            if (SubworldLibraryCompat.IsSubworldActive)
            {
                IsInfinityWorld = false;
                return;
            }

            IsInfinityWorld = tag.GetBool("IsInfinityWorld");
            if (!IsInfinityWorld)
                return;

            int savedW = tag.ContainsKey("WindowWidth") ? tag.GetInt("WindowWidth") : Main.maxTilesX;
            int savedH = tag.ContainsKey("WindowHeight") ? tag.GetInt("WindowHeight") : Main.maxTilesY;
            ConfigureWorldDimensions(savedW, savedH);

            _cachedSliceDirectory = GetSliceDirectory();
            _needsInitialFrame = true;
            _pendingConvertExistingWorld = false;
            IsSplitMode = false;

            int rawLoadedOrigin = tag.GetInt("GlobalOriginSlice");
            GlobalSpawnX = Math.Clamp(tag.GetInt("GlobalSpawnX"), 50, TotalWorldWidth - 50);
            MasterSeed = tag.GetInt("MasterSeed");
            MasterOceanLevelY = tag.ContainsKey("MasterOceanLevelY") ? tag.GetInt("MasterOceanLevelY") : 0;

            GeneratedStrips.Clear();
            foreach (int s in tag.GetList<int>("GeneratedStrips"))
                GeneratedStrips.Add(s);

            StripGenDurationsSeconds.Clear();
            if (tag.ContainsKey("StripGenDurationsSeconds"))
            {
                foreach (float sec in tag.GetList<float>("StripGenDurationsSeconds"))
                {
                    if (float.IsFinite(sec) && sec > 0.01f)
                        StripGenDurationsSeconds.Add(sec);
                }
            }

            _hardmodeVProcessed = tag.ContainsKey("HardmodeVProcessed")
                ? tag.GetBool("HardmodeVProcessed")
                : Main.hardMode;
            PendingHardmodeVStrips.Clear();
            if (tag.ContainsKey("PendingHardmodeVStrips"))
            {
                foreach (int s in tag.GetList<int>("PendingHardmodeVStrips"))
                {
                    if (s >= 0 && s <= LastStripId)
                        PendingHardmodeVStrips.Enqueue(s);
                }
            }

            _lastSyncedAltarCount = tag.ContainsKey("LastSyncedAltarCount") ? tag.GetInt("LastSyncedAltarCount") : WorldGen.altarCount;
            _lastSyncedThoriumLodestoneSpawns = tag.ContainsKey("LastSyncedThoriumLodestone") ? tag.GetInt("LastSyncedThoriumLodestone") : ThoriumCompat.GetLodestoneSpawns();
            _lastSyncedThoriumValadiumSpawns = tag.ContainsKey("LastSyncedThoriumValadium") ? tag.GetInt("LastSyncedThoriumValadium") : ThoriumCompat.GetValadiumSpawns();
            _lastSyncedThoriumIllumite = tag.ContainsKey("LastSyncedThoriumIllumite") ? tag.GetBool("LastSyncedThoriumIllumite") : ThoriumCompat.IsIllumiteUnlocked();
            PendingProgressionOreStrips.Clear();
            if (tag.ContainsKey("PendingProgressionOreStrips"))
            {
                foreach (int s in tag.GetList<int>("PendingProgressionOreStrips"))
                {
                    if (s >= 0 && s <= LastStripId)
                        PendingProgressionOreStrips.Enqueue(s);
                }
            }

            BlendedSeams.Clear();
            BlendedLoopSeams.Clear();
            int savedBlendVer = tag.ContainsKey("SeamBlendVersion") ? tag.GetInt("SeamBlendVersion") : 1;
            if (savedBlendVer >= CurrentSeamBlendVersion)
            {
                foreach (int s in tag.GetList<int>("BlendedSeams"))
                    BlendedSeams.Add(s);
            }

            TownNpcRegistrySystem.LoadFromTag(tag);
            GlobalPylonSystem.LoadFromTag(tag);
            StripMetadataSystem.LoadFromTag(tag);
            StripMetadataSystem.EnsureSpawnStripHasVisuals();
            ThoriumCompat.LoadFromTag(tag);

            // Create initial unified cluster, refresh loop bounds from loaded strips/config, and normalize origin
            Clusters = CreateUnifiedClusters(WindowSlices, Math.Clamp(rawLoadedOrigin, 0, TotalSlices - 1));
            RefreshLoopBounds();
            Clusters[0].GlobalOriginSlice = IsWorldLoopActive
                ? WrapGlobalSlice(rawLoadedOrigin)
                : Math.Clamp(rawLoadedOrigin, 0, TotalSlices - WindowSlices);

            BeginAsyncDiskDiagnosticsScan();
        }

        public override void NetSend(BinaryWriter writer)
        {
            bool activeInfinity = IsInfinityWorld && !SubworldLibraryCompat.IsSubworldActive;
            writer.Write(activeInfinity);
            if (!activeInfinity)
                return;

            writer.Write(WindowWidth);
            writer.Write(WindowHeight);
            writer.Write(GlobalSpawnX);
            writer.Write(MasterSeed);
            WriteClustersState(writer);
            TownNpcRegistrySystem.WriteRegistry(writer);
            GlobalPylonSystem.WriteRegistry(writer);
            StripMetadataSystem.WriteRegistry(writer);
            ThoriumCompat.WriteRegistry(writer);
        }

        public override void NetReceive(BinaryReader reader)
        {
            IsInfinityWorld = reader.ReadBoolean();
            if (!IsInfinityWorld)
                return;

            int w = reader.ReadInt32();
            int h = reader.ReadInt32();
            ConfigureWorldDimensions(w, h);

            GlobalSpawnX = reader.ReadInt32();
            MasterSeed = reader.ReadInt32();
            ReadClustersState(reader);
            TownNpcRegistrySystem.ReadRegistry(reader);
            GlobalPylonSystem.ReadRegistry(reader);
            StripMetadataSystem.ReadRegistry(reader);
            ThoriumCompat.ReadRegistry(reader);
            SyncWindowRegistriesAndCompat(refreshVanillaPylons: false);
        }

        internal static void SyncWindowRegistriesAndCompat(bool refreshVanillaPylons = true)
        {
            if (refreshVanillaPylons)
                GlobalPylonSystem.RefreshVanillaPylons();

            StripMetadataSystem.SyncActiveDungeonCoordinates();
            StripMetadataSystem.SyncActiveStripVisuals(allowFlash: false);
            InfinitySpawnPlayer.SyncAllLocalBedsForCurrentWindow();
            MagicStorageCompat.SyncAllPlayerLocatorsForCurrentWindow();
            FargosCompat.SyncWorldCoordinatesForCurrentWindow();
            ThoriumCompat.SyncWorldCoordinatesForCurrentWindow();
        }

        internal static void WriteClustersState(BinaryWriter writer)
        {
            writer.Write(IsSplitMode);
            writer.Write(IsDenseLargeLayout);
            writer.Write(LoopStartSlice);
            writer.Write(LoopSliceCount);
            writer.Write((byte)Clusters.Length);
            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                writer.Write(c.Active);
                writer.Write((short)c.LocalStartSlice);
                writer.Write((short)c.SliceCount);
                writer.Write(c.GlobalOriginSlice);
            }
        }

        internal static void ReadClustersState(BinaryReader reader)
        {
            IsSplitMode = reader.ReadBoolean();
            IsDenseLargeLayout = reader.ReadBoolean();
            LoopStartSlice = reader.ReadInt32();
            LoopSliceCount = reader.ReadInt32();
            int count = reader.ReadByte();
            MaxClusters = count;
            var clusters = new WorldCluster[count];
            for (int i = 0; i < count; i++)
            {
                clusters[i] = new WorldCluster
                {
                    Id = i,
                    Active = reader.ReadBoolean(),
                    LocalStartSlice = reader.ReadInt16(),
                    SliceCount = reader.ReadInt16(),
                    GlobalOriginSlice = reader.ReadInt32(),
                    EmptyTicks = 0
                };
            }
            Clusters = clusters;
        }

        /// <summary>
        /// Runs strictly AFTER WorldGen.GenerateWorld (including ALL mods' ModifyWorldGenTasks AND PostWorldGen())
        /// has completely finished. Prevents nesting strip WorldGen.GenerateWorld calls inside SystemLoader.PostWorldGen(),
        /// which would otherwise clobber static WorldGen state for mods loaded alphabetically after infiniteworlds (e.g. SOTS).
        /// </summary>
        private static void HookGenerateWorld(On_WorldGen.orig_GenerateWorld orig, int seed, GenerationProgress customProgressObject)
        {
            bool isMainWorldGen = !_isGeneratingStrip && !SubworldLibraryCompat.IsSubworldActive;
            Stopwatch mainGenSw = isMainWorldGen ? Stopwatch.StartNew() : null;

            orig(seed, customProgressObject);

            if (!isMainWorldGen)
                return;

            FinalizeInfinityWorldAfterWorldGen(mainGenSw);
        }

        private static void HookStartHardmode(On_WorldGen.orig_StartHardmode orig)
        {
            bool willStart = Main.netMode != NetmodeID.MultiplayerClient && !Main.hardMode;
            if (willStart)
            {
                _hardmodeGenPendingOrRunning = true;
                _hardmodePendingWaitTicks = 0;
                _hardmodeGenPostDelayTicks = 15;
            }

            try
            {
                orig();
                if (willStart && !Main.hardMode && !_hardmodeCallbackRunning && !WorldGen.IsGeneratingHardMode)
                    _hardmodeGenPendingOrRunning = false;
            }
            catch
            {
                if (willStart && !_hardmodeCallbackRunning && !WorldGen.IsGeneratingHardMode)
                    _hardmodeGenPendingOrRunning = false;
                throw;
            }
        }

        private static void HookHardmodeCallback(On_WorldGen.orig_smCallBack orig, object threadContext)
        {
            _hardmodeGenPendingOrRunning = true;
            _hardmodeCallbackRunning = true;
            try
            {
                orig(threadContext);
            }
            finally
            {
                _hardmodeCallbackRunning = false;
                _hardmodeGenPendingOrRunning = false;
                _hardmodeGenPostDelayTicks = 15;
            }
        }

        private static void FinalizeInfinityWorldAfterWorldGen(Stopwatch mainGenSw)
        {
            if (_isGeneratingStrip || SubworldLibraryCompat.IsSubworldActive)
                return;

            if (!IsSupportedWorldSize(Main.maxTilesX, Main.maxTilesY))
                return;

            ConfigureWorldDimensions(Main.maxTilesX, Main.maxTilesY);
            IsInfinityWorld = true;
            IsSplitMode = false;
            _pendingConvertExistingWorld = false;
            _hardmodeVProcessed = Main.hardMode;
            _lastSyncedAltarCount = WorldGen.altarCount;
            _lastSyncedThoriumLodestoneSpawns = ThoriumCompat.GetLodestoneSpawns();
            _lastSyncedThoriumValadiumSpawns = ThoriumCompat.GetValadiumSpawns();
            _lastSyncedThoriumIllumite = ThoriumCompat.IsIllumiteUnlocked();
            MasterSeed = Main.ActiveWorldFileData?.Seed ?? WorldGen._genRandSeed;
            _cachedSliceDirectory = GetSliceDirectory();
            Directory.CreateDirectory(_cachedSliceDirectory);
            TownNpcRegistrySystem.Clear();
            GlobalPylonSystem.Clear();

            if (MasterOceanLevelY <= 0)
                MasterOceanLevelY = ComputeInitialMasterOceanLevelY();

            FrameTileColumns(2, WindowWidth - 3);

            int origSpawnX = Math.Clamp(Main.spawnTileX, 400, WindowWidth - 400);
            int origSpawnY = Main.spawnTileY;
            double masterSurface = Main.worldSurface;
            double masterRock = Main.rockLayer;

            int startStripFirstSlice = StartStripId * StripSlices;
            GlobalSpawnX = startStripFirstSlice * SliceWidth + origSpawnX;
            int initialOrigin = Math.Clamp(startStripFirstSlice, 0, TotalSlices - WindowSlices);
            Clusters = CreateUnifiedClusters(WindowSlices, initialOrigin);

            // Save the full uncut starting world (including both West and East Oceans) as StartStripId
            SaveStripSlicesFromCurrentBuffer(StartStripId, cropStartX: 0, sliceCount: StripSlices, cacheSlices: false);
            GeneratedStrips.Add(StartStripId);
            if (mainGenSw != null)
            {
                mainGenSw.Stop();
                RecordStripGenerationDuration(mainGenSw.Elapsed.TotalSeconds);
            }
            StripBiomeVisuals spawnVisuals = StripBiomeVisuals.CaptureCurrent(cropStartX: 0);
            StripMetadataSystem.RecordStrip(
                StartStripId,
                WorldGen.crimson,
                SpecialSeedState.CaptureCurrent().DetectFlavor(),
                hasDungeon: Main.dungeonX > 50 && Main.dungeonX < WindowWidth - 50,
                dungeonGlobalX: startStripFirstSlice * SliceWidth + Main.dungeonX,
                dungeonTileY: Main.dungeonY,
                visuals: spawnVisuals);
            ThoriumCompat.CaptureStripCoordinates(StartStripId, cropStartX: 0);

            // Pre-generate immediate neighbor strips so exploring past either Ocean has zero freeze
            if (AllowNewContinentGeneration)
            {
                GenerateVanillaStripToDisk(StartStripId - 1, notifyPlayer: false, cacheSlices: false);
                GenerateVanillaStripToDisk(StartStripId + 1, notifyPlayer: false, cacheSlices: false);
            }

            RefreshLoopBounds();

            Main.worldSurface = masterSurface;
            Main.rockLayer = masterRock;
            Main.spawnTileX = origSpawnX;
            Main.spawnTileY = origSpawnY;

            if (!NPC.AnyNPCs(NPCID.Guide))
            {
                NPC.NewNPC(new EntitySource_WorldGen(), Main.spawnTileX * 16, Main.spawnTileY * 16, NPCID.Guide);
            }
            TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();

            FlushActiveWindowToDisk(sync: true);
        }

        public override void PostUpdateWorld()
        {
            if (_pendingConvertExistingWorld)
            {
                _pendingConvertExistingWorld = false;
                if (!IsInfinityWorld
                    && !_isGeneratingStrip
                    && !SubworldLibraryCompat.IsSubworldActive
                    && Main.netMode != NetmodeID.MultiplayerClient
                    && IsSupportedWorldSize(Main.maxTilesX, Main.maxTilesY))
                {
                    ConvertExistingWorldToInfinity();
                }
            }

            if (!IsInfinityWorld || _isGeneratingStrip || _isShifting || SubworldLibraryCompat.IsSubworldActive)
                return;

            // Clients only refresh their minimap & active world biome visuals; the server owns cluster streaming, pre-gen, and registries
            if (Main.netMode == NetmodeID.MultiplayerClient)
            {
                StripMetadataSystem.SyncActiveStripVisuals(allowFlash: false);

                if (_mapDirty && (Main.mapStyle > 0 || Main.mapFullscreen))
                {
                    _mapDirty = false;
                    MapPersistenceSystem.BeginProgressiveMapRebuild(Main.LocalPlayer);
                }
                else
                {
                    MapPersistenceSystem.TickProgressiveMapRebuild();
                }
                return;
            }

            // Never touch Main.tile, WorldGen.genRand, or slice buffers while vanilla's WorldGen.StartHardmode()
            // background ThreadPool worker (smCallBack) is pending or running.
            if (IsHardmodeGenerationActive)
            {
                if (_hardmodeGenPendingOrRunning && !_hardmodeCallbackRunning && !WorldGen.IsGeneratingHardMode)
                {
                    if (++_hardmodePendingWaitTicks >= 180)
                    {
                        _hardmodeGenPendingOrRunning = false;
                        _hardmodePendingWaitTicks = 0;
                    }
                }
                else
                {
                    _hardmodePendingWaitTicks = 0;
                }
                return;
            }

            if (_hardmodeGenPostDelayTicks > 0)
            {
                _hardmodeGenPostDelayTicks--;
                return;
            }

            if (_needsInitialFrame)
            {
                _needsInitialFrame = false;
                // Restore Cluster 0's authoritative slices from disk WITHOUT flushing the unframed .wld buffer over them
                ReloadClusterToOrigin(Clusters[0], Clusters[0].GlobalOriginSlice, forceReload: true, broadcast: false, flushCurrent: false);
                FrameTileColumns(2, WindowWidth - 3);
                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                TownNpcRegistrySystem.SpawnRegisteredTownNpcsInAllClusters();
                GlobalPylonSystem.RestoreMissingPylonsInActiveClusters();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();
                SyncWindowRegistriesAndCompat();
                if (!Main.dedServ)
                    MapPersistenceSystem.LoadActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                PrefetchSurroundingSlices();
            }

            if (!Main.dedServ)
            {
                StripMetadataSystem.SyncActiveStripVisuals(allowFlash: false);

                if (_mapDirty && (Main.mapStyle > 0 || Main.mapFullscreen))
                {
                    _mapDirty = false;
                    MapPersistenceSystem.BeginProgressiveMapRebuild(Main.LocalPlayer);
                }
                else
                {
                    MapPersistenceSystem.TickProgressiveMapRebuild();
                }
            }

            // Periodically sync Town NPC housing and Pylon placement/removal changes
            if (++_registryScanCooldown >= 60)
            {
                _registryScanCooldown = 0;
                if (TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry() && Main.netMode == NetmodeID.Server)
                    TownNpcRegistrySystem.BroadcastRegistry();

                if (GlobalPylonSystem.CaptureActivePylonsIntoRegistry() && Main.netMode == NetmodeID.Server)
                    GlobalPylonSystem.BroadcastRegistry();
            }

            // Detect first Wall of Flesh defeat (Hardmode transition) once vanilla's StartHardmode finishes
            if (Main.hardMode && !WorldGen.gen && !_hardmodeVProcessed)
            {
                QueueHardmodeVForExistingStrips();
            }

            // Apply Hardmode V incrementally (1 already-generated world per tick) without freezing
            if (PendingHardmodeVStrips.Count > 0 && !WorldGen.gen)
            {
                ProcessNextPendingHardmodeVStrip();
                return;
            }

            // Detect newly smashed altars or Thorium ore unlocks (Coznix / all Mechs) and propagate to discovered worlds
            if (Main.hardMode && !WorldGen.gen)
            {
                CheckAndQueueProgressionOreMilestones();
            }

            // Apply pending vanilla/modded ore waves incrementally (1 already-generated world per tick)
            if (PendingProgressionOreStrips.Count > 0 && !WorldGen.gen)
            {
                ProcessNextPendingProgressionOreStrip();
                return;
            }

            // Run deferred on-the-go strip generation after the pre-freeze chat message has rendered
            if (ProcessPendingLiveStripGeneration())
                return;

            // Process queued /gen strips incrementally
            if (PreGenStripQueue.Count > 0)
            {
                if (_preGenCooldownTicks > 0)
                {
                    _preGenCooldownTicks--;
                }
                else
                {
                    ProcessNextPreGenStrip();
                    _preGenCooldownTicks = 4;
                }
                return;
            }

            if (Main.netMode == NetmodeID.SinglePlayer)
            {
                Player player = Main.LocalPlayer;
                if (player == null || !player.active || player.dead)
                    return;

                WorldCluster c = Clusters[0];
                int step = GetShiftStepSlices(c);
                int triggerOffset = step * SliceWidth;
                int playerLocalTileX = (int)(player.Center.X / 16f);
                bool canShiftEast = IsWorldLoopActive || c.GlobalEndSlice < TotalSlices;
                bool canShiftWest = IsWorldLoopActive || c.GlobalOriginSlice > 0;

                // Boss-Arena Shift Lock: pause routine center-offset shifts during active arena/ritual boss fights
                // (e.g., Fargo's Souls, The Stars Above, stationary bosses) unless near the hard edge (120 tiles).
                bool arenaLocked = HasArenaLockBossInCluster(c);
                bool wantRight = canShiftEast && (arenaLocked
                    ? playerLocalTileX > c.LocalEndX - BossArenaEmergencyEdgeMargin
                    : playerLocalTileX > c.LocalCenterX + triggerOffset);
                bool wantLeft = !wantRight && canShiftWest && (arenaLocked
                    ? playerLocalTileX < c.LocalStartX + BossArenaEmergencyEdgeMargin
                    : playerLocalTileX < c.LocalCenterX - triggerOffset);

                if (wantRight)
                    ShiftCluster(c, +step);
                else if (wantLeft)
                    ShiftCluster(c, -step);
            }
            else if (Main.netMode == NetmodeID.Server)
            {
                UpdateMultiplayerClusters();
                TickIdleAutoPreGen();
            }
        }

        public override void ModifyScreenPosition()
        {
            if (!IsInfinityWorld || !IsSplitMode || Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            WorldCluster c = GetClusterForPlayer(Main.LocalPlayer);
            if (c == null || !c.Active)
                return;

            // Clamp camera strictly inside the player's active cluster so the void divider slice is never visible
            float minCamX = (c.LocalStartX + 4) * 16f;
            float maxCamX = Math.Max(minCamX, (c.LocalEndX - 4) * 16f - Main.screenWidth);
            Main.screenPosition.X = Math.Clamp(Main.screenPosition.X, minCamX, maxCamX);
        }

        public override void PostDrawFullscreenMap(ref string mouseText)
        {
            if (!IsInfinityWorld || !Main.mapFullscreen || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            if (IsSplitMode)
            {
                WorldCluster c = GetClusterForPlayer(Main.LocalPlayer);
                if (c != null && c.Active)
                {
                    Main.mapFullscreenPos.X = Math.Clamp(Main.mapFullscreenPos.X, c.LocalStartX + 40f, c.LocalEndX - 40f);
                }
            }

            InfinityPylonsMapLayer.DrawDistantTeammatesOnFullscreenMap(ref mouseText);
            ContinentAtlasOverlay.Draw(ref mouseText);
        }

        public override void PostDrawInterface(SpriteBatch spriteBatch)
        {
            if (!IsInfinityWorld || Main.gameMenu || Main.LocalPlayer == null)
                return;

            bool showCoords = !(InfinityClientConfig.Instance?.ShowCoordsOnlyInInventory ?? false) || Main.playerInventory;
            int preGenTotal = PreGenStripQueue.Count > 0 ? _preGenTotalQueued : 0;
            if (!showCoords && preGenTotal == 0)
                return;

            int localX = (int)(Main.LocalPlayer.Center.X / 16f);
            WorldCluster c = GetClusterForLocalX(localX);
            int globalX = Math.Clamp(LocalToGlobalX(localX), 0, TotalWorldWidth);
            int displayX = ToDisplayX(globalX);
            int regionId = IsSplitMode && c != null ? c.Id : -1;
            int preGenDone = preGenTotal > 0 ? _preGenCompleted : 0;

            GameCulture culture = LanguageManager.Instance.ActiveCulture;
            if (showCoords != _hudLastShowCoords
                || displayX != _hudLastDisplayX
                || regionId != _hudLastRegionId
                || preGenDone != _hudLastPreGenDone
                || preGenTotal != _hudLastPreGenTotal
                || culture != _hudLastCulture)
            {
                _hudLastShowCoords = showCoords;
                _hudLastDisplayX = displayX;
                _hudLastRegionId = regionId;
                _hudLastPreGenDone = preGenDone;
                _hudLastPreGenTotal = preGenTotal;
                _hudLastCulture = culture;

                string hud = showCoords ? $"X: {displayX:N0}" : string.Empty;
                if (showCoords && regionId >= 0)
                    hud += $"  |  {ModLocalization.Format("HUD.Region", regionId + 1, MaxClusters)}";
                if (preGenTotal > 0)
                {
                    string preGenText = ModLocalization.Format("HUD.PreGen", preGenDone, preGenTotal);
                    hud = string.IsNullOrEmpty(hud) ? preGenText : $"{hud}  |  {preGenText}";
                }
                _hudCachedText = hud;
            }

            if (!string.IsNullOrEmpty(_hudCachedText))
                Utils.DrawBorderString(spriteBatch, _hudCachedText, new Vector2(20f, Main.screenHeight - 36f), Color.White);
        }

        internal static WorldCluster GetPrimaryActiveCluster()
        {
            for (int i = 0; i < Clusters.Length; i++)
            {
                if (Clusters[i].Active)
                    return Clusters[i];
            }
            return Clusters.Length > 0 ? Clusters[0] : null;
        }

        internal static void BroadcastMessage(string text, Color color)
        {
            if (Main.netMode == NetmodeID.Server)
                ChatHelper.BroadcastChatMessage(NetworkText.FromLiteral(text), color);
            else if (!Main.gameMenu)
                Main.NewText(text, color);
        }

        internal static void BroadcastLocalized(string key, Color color, params object[] args)
        {
            if (Main.netMode == NetmodeID.Server)
                ChatHelper.BroadcastChatMessage(ModLocalization.Network(key, args), color);
            else if (!Main.gameMenu)
                Main.NewText(ModLocalization.Format(key, args), color);
        }

        internal static void SendMessageToPlayer(int playerIndex, string text, Color color)
        {
            if (Main.netMode == NetmodeID.Server)
                ChatHelper.SendChatMessageToClient(NetworkText.FromLiteral(text), color, playerIndex);
            else if (!Main.gameMenu)
                Main.NewText(text, color);
        }

        internal static void SendLocalizedToPlayer(int playerIndex, string key, Color color, params object[] args)
        {
            if (Main.netMode == NetmodeID.Server)
                ChatHelper.SendChatMessageToClient(ModLocalization.Network(key, args), color, playerIndex);
            else if (!Main.gameMenu)
                Main.NewText(ModLocalization.Format(key, args), color);
        }
    }
}
