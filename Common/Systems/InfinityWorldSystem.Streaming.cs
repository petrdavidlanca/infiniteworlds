using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Map;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        internal const int BossArenaEmergencyEdgeMargin = 120;

        /// <summary>
        /// Returns true if an active non-Wall-of-Flesh boss or a Fargo's Souls / Stars Above ritual/arena
        /// projectile is currently inside the cluster. Suppresses routine treadmill shifts so boss arenas
        /// never snap away from players mid-fight while still allowing Wall of Flesh Underworld chases.
        /// </summary>
        internal static bool HasArenaLockBossInCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active)
                return false;

            float minPixX = cluster.LocalStartX * 16f;
            float maxPixX = cluster.LocalEndX * 16f;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active || !npc.boss)
                    continue;

                if (npc.type == NPCID.WallofFlesh || npc.type == NPCID.WallofFleshEye)
                    continue;

                if (npc.Center.X >= minPixX && npc.Center.X < maxPixX)
                    return true;
            }

            if (FargosCompat.HasActiveRitualOrBossInCluster(cluster))
                return true;

            if (StarsAboveCompat.HasActiveBossOrDomainInCluster(cluster))
                return true;

            if (ThoriumCompat.HasActiveBossInCluster(cluster))
                return true;

            return false;
        }

        internal static int GetShiftStepSlices(WorldCluster cluster)
        {
            if (cluster == null)
                return 1;

            if (!IsSplitMode)
            {
                if (cluster.SliceCount >= 40) return 8; // Large (42 slices -> 1,600 tiles per shift)
                if (cluster.SliceCount >= 30) return 6; // Medium (32 slices -> 1,200 tiles per shift)
                return 4;                               // Small (21 slices -> 800 tiles per shift)
            }

            // Split Mode slots are 7..10 slices wide (1,400..2,000 tiles)
            if (cluster.SliceCount >= 10) return 3;     // 10-slice slots -> 600 tiles per shift
            if (cluster.SliceCount >= 7) return 2;      // 7..9-slice slots -> 400 tiles per shift
            return 1;
        }

        internal static bool ShiftCluster(WorldCluster cluster, int requestedSliceDelta)
        {
            if (cluster == null || !cluster.Active || requestedSliceDelta == 0 || IsHardmodeGenerationActive)
                return false;

            int dir = Math.Sign(requestedSliceDelta);
            int maxStep = Math.Min(Math.Abs(requestedSliceDelta), Math.Max(1, cluster.SliceCount - 2));

            if (!IsWorldLoopActive)
            {
                if (dir > 0)
                    maxStep = Math.Min(maxStep, TotalSlices - cluster.GlobalEndSlice);
                else
                    maxStep = Math.Min(maxStep, cluster.GlobalOriginSlice);
            }

            if (maxStep <= 0)
                return false;

            bool allowNewGen = AllowNewContinentGeneration;
            bool deferBossGen = Main.netMode == NetmodeID.Server
                && (InfinityServerConfig.Instance?.DeferStripGenDuringBoss ?? true)
                && NPC.AnyDanger(quickBossNPCCheck: true);

            // Clamp batch size so we never overlap another active cluster, generate when disabled, or trigger boss-deferred gen
            int allowedStep = 0;
            for (int k = 0; k < maxStep; k++)
            {
                int incomingSlice = WrapGlobalSlice(dir > 0
                    ? cluster.GlobalOriginSlice + cluster.SliceCount + k
                    : cluster.GlobalOriginSlice - 1 - k);

                // Golden Rule: never load a global slice that is already active in another cluster
                if (GetClusterContainingGlobalSlice(incomingSlice, exclude: cluster) != null)
                    break;

                if (!allowNewGen && !IsStripAlreadyOnDisk(GetStripId(incomingSlice)))
                    break;

                // Optional Boss-Fight Frontier Deferral: avoid freezing a boss team in another cluster
                if (deferBossGen && !IsStripAlreadyOnDisk(GetStripId(incomingSlice)))
                    break;

                allowedStep = k + 1;
            }

            if (allowedStep <= 0)
                return false;

            int step = allowedStep;
            int sliceDelta = dir * step;
            int newOrigin = WrapGlobalSlice(cluster.GlobalOriginSlice + sliceDelta);

            // If any incoming slice belongs to an ungenerated strip, announce first and defer generation
            // by 2-3 ticks so the chat message actually renders on screen before WorldGen freezes the frame.
            for (int k = 0; k < step; k++)
            {
                int incomingSlice = WrapGlobalSlice(dir > 0
                    ? cluster.GlobalOriginSlice + cluster.SliceCount + k
                    : cluster.GlobalOriginSlice - 1 - k);
                int stripId = GetStripId(incomingSlice);
                if (!IsStripAlreadyOnDisk(stripId))
                {
                    ScheduleLiveStripGeneration(stripId);
                    return false;
                }
            }

            _isShifting = true;
            try
            {
                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();

                for (int k = 0; k < step; k++)
                {
                    int incomingSlice = WrapGlobalSlice(dir > 0
                        ? cluster.GlobalOriginSlice + cluster.SliceCount + k
                        : cluster.GlobalOriginSlice - 1 - k);
                    int stripId = GetStripId(incomingSlice);
                    if (!IsStripAlreadyOnDisk(stripId))
                        EnsureStripExists(stripId, notifyPlayer: true, cacheSlices: true);
                }

                int tileShift = -sliceDelta * SliceWidth;
                float pixelShift = tileShift * 16f;

                // 1. Snapshot ALL outgoing slices into RAM cache + async disk write queue (plus explored fog-of-war map slices)
                int outgoingLocalStart = dir > 0
                    ? cluster.LocalStartSlice
                    : cluster.LocalStartSlice + cluster.SliceCount - step;

                for (int k = 0; k < step; k++)
                {
                    int outgoingLocalSlice = outgoingLocalStart + k;
                    int outgoingGlobalSlice = cluster.GetGlobalSliceAtOffset(outgoingLocalSlice - cluster.LocalStartSlice);
                    if (!Main.dedServ)
                        MapPersistenceSystem.SaveMapSlice(outgoingGlobalSlice, outgoingLocalSlice);
                    EnqueueSliceSave(outgoingGlobalSlice, CaptureSliceFromBuffer(outgoingLocalSlice * SliceWidth, isFramed: true, hasBeenBlended: IsSliceMarkedBlended(outgoingGlobalSlice)));
                }
                RemoveObjectsInTileRange(outgoingLocalStart * SliceWidth, (outgoingLocalStart + step) * SliceWidth);

                // 2. Shift ONLY this cluster's region in Main.tile and Main.Map
                ShiftClusterTilesFast(cluster, tileShift);
                ShiftClusterMapFast(cluster, tileShift);

                // Despawn Town NPCs leaving this cluster BEFORE shifting them across dividers or off-window
                TownNpcRegistrySystem.DespawnTownNpcsLeavingClusterAfterShift(cluster, tileShift);

                // 3. Shift live world objects, entities, camera (if local player is in this cluster), and players in this cluster
                ShiftClusterObjects(cluster, tileShift, pixelShift);

                // 4. Advance cluster origin, load ALL incoming slices + cached fog-of-war, and frame seams
                cluster.GlobalOriginSlice = newOrigin;
                int incomingLocalStart = dir > 0
                    ? cluster.LocalStartSlice + cluster.SliceCount - step
                    : cluster.LocalStartSlice;

                bool[] preFramed = new bool[step];
                for (int k = 0; k < step; k++)
                {
                    int incomingLocalSlice = incomingLocalStart + k;
                    int incomingGlobalSlice = cluster.GetGlobalSliceAtOffset(incomingLocalSlice - cluster.LocalStartSlice);
                    LoadSliceIntoBuffer(incomingGlobalSlice, incomingLocalSlice, out preFramed[k]);
                    if (!Main.dedServ)
                        MapPersistenceSystem.LoadMapSlice(incomingGlobalSlice, incomingLocalSlice);
                }

                for (int k = 0; k < step; k++)
                {
                    int incomingLocalSlice = incomingLocalStart + k;
                    if (!preFramed[k])
                    {
                        FrameClusterLocalSliceFull(cluster, incomingLocalSlice);
                        int incomingGlobalSlice = cluster.GetGlobalSliceAtOffset(incomingLocalSlice - cluster.LocalStartSlice);
                        SliceCache[incomingGlobalSlice] = CaptureSliceFromBuffer(
                            incomingLocalSlice * SliceWidth,
                            isFramed: true,
                            hasBeenBlended: IsSliceMarkedBlended(incomingGlobalSlice));
                    }
                    else
                    {
                        int seamX = dir > 0
                            ? incomingLocalSlice * SliceWidth
                            : (incomingLocalSlice + 1) * SliceWidth;
                        int minX = Math.Max(cluster.LocalStartX + 2, seamX - 2);
                        int maxX = Math.Min(cluster.LocalEndX - 3, seamX + 1);
                        FrameTileColumns(minX, maxX);
                    }
                }

                // 5. Blend any unblended strip seams (including wrap-around loop seams) that are now safely inside this cluster
                for (int offset = 1; offset < cluster.SliceCount; offset++)
                {
                    int leftGlobalSlice = cluster.GetGlobalSliceAtOffset(offset - 1);
                    int rightGlobalSlice = cluster.GetGlobalSliceAtOffset(offset);
                    if (rightGlobalSlice % StripSlices == 0 || leftGlobalSlice != rightGlobalSlice - 1)
                    {
                        TryBlendSeam(localSeamX: (cluster.LocalStartSlice + offset) * SliceWidth, leftGlobalSlice: leftGlobalSlice, rightGlobalSlice: rightGlobalSlice);
                    }
                }

                // 6. Unload out-of-cluster Town NPCs, respawn entering Town NPCs, refresh Pylons, Dungeon & local beds
                TownNpcRegistrySystem.DespawnOutOfWindowTownNpcs(cluster);
                TownNpcRegistrySystem.SpawnRegisteredTownNpcsInCluster(cluster);
                SyncWindowRegistriesAndCompat();

                // 7. Sync multiplayer clients (only shifts TileSections for this cluster's section range)
                if (Main.netMode == NetmodeID.Server)
                {
                    ShiftServerClientSectionsForCluster(cluster, sliceDelta);
                    BroadcastShiftClusterPacket(cluster.Id, sliceDelta, cluster.GlobalOriginSlice, GlobalSpawnX);
                }

                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;
                if (!Main.dedServ)
                {
                    if (Main.mapStyle > 0 || Main.mapFullscreen)
                    {
                        MapPersistenceSystem.BeginProgressiveMapRebuild(Main.LocalPlayer);
                        _mapDirty = false;
                    }
                    else
                    {
                        _mapDirty = true;
                    }
                }

                int prefetchAhead = GetShiftStepSlices(cluster) + 2;
                if (dir > 0)
                {
                    for (int k = 0; k < prefetchAhead; k++)
                    {
                        int nextSlice = WrapGlobalSlice(newOrigin + cluster.SliceCount + k);
                        PrefetchSliceAsync(nextSlice);
                        if (!Main.dedServ)
                            MapPersistenceSystem.PrefetchMapSliceAsync(nextSlice);
                    }
                }
                else
                {
                    for (int k = 1; k <= prefetchAhead; k++)
                    {
                        int prevSlice = WrapGlobalSlice(newOrigin - k);
                        PrefetchSliceAsync(prevSlice);
                        if (!Main.dedServ)
                            MapPersistenceSystem.PrefetchMapSliceAsync(prevSlice);
                    }
                }

                TrimSliceCache();
                return true;
            }
            finally
            {
                _isShifting = false;
            }
        }

        private static void ApplyClientClusterShift(int clusterId, int sliceDelta, int newOrigin, int globalSpawnX)
        {
            if (clusterId < 0 || clusterId >= Clusters.Length || sliceDelta == 0)
                return;

            WorldCluster cluster = Clusters[clusterId];
            int step = Math.Abs(sliceDelta);
            if (!cluster.Active || step >= cluster.SliceCount)
                return;

            _isShifting = true;
            try
            {
                int tileShift = -sliceDelta * SliceWidth;
                float pixelShift = tileShift * 16f;

                bool localPlayerInCluster = Main.LocalPlayer != null
                    && Main.LocalPlayer.active
                    && GetClusterForPlayer(Main.LocalPlayer) == cluster;

                if (localPlayerInCluster)
                {
                    int outgoingLocalStart = sliceDelta > 0
                        ? cluster.LocalStartSlice
                        : cluster.LocalStartSlice + cluster.SliceCount - step;

                    for (int k = 0; k < step; k++)
                    {
                        int outgoingLocalSlice = outgoingLocalStart + k;
                        int outgoingGlobalSlice = cluster.GetGlobalSliceAtOffset(outgoingLocalSlice - cluster.LocalStartSlice);
                        MapPersistenceSystem.SaveMapSlice(outgoingGlobalSlice, outgoingLocalSlice);
                    }
                    RemoveObjectsInTileRange(outgoingLocalStart * SliceWidth, (outgoingLocalStart + step) * SliceWidth);

                    ShiftClusterTilesFast(cluster, tileShift);
                    ShiftClusterMapFast(cluster, tileShift);
                }

                ShiftClusterObjects(cluster, tileShift, pixelShift);

                cluster.GlobalOriginSlice = newOrigin;
                GlobalSpawnX = globalSpawnX;

                if (localPlayerInCluster)
                {
                    int incomingLocalStart = sliceDelta > 0
                        ? cluster.LocalStartSlice + cluster.SliceCount - step
                        : cluster.LocalStartSlice;

                    for (int k = 0; k < step; k++)
                    {
                        int incomingLocalSlice = incomingLocalStart + k;
                        int incomingGlobalSlice = cluster.GetGlobalSliceAtOffset(incomingLocalSlice - cluster.LocalStartSlice);
                        MapPersistenceSystem.LoadMapSlice(incomingGlobalSlice, incomingLocalSlice);
                    }

                    SyncWindowRegistriesAndCompat();

                    Liquid.numLiquid = 0;
                    LiquidBuffer.numLiquidBuffer = 0;

                    if (Main.mapStyle > 0 || Main.mapFullscreen)
                    {
                        MapPersistenceSystem.BeginProgressiveMapRebuild(Main.LocalPlayer);
                        _mapDirty = false;
                    }
                    else
                    {
                        _mapDirty = true;
                    }

                    int mpPrefetch = GetShiftStepSlices(cluster) + 2;
                    for (int k = 0; k < mpPrefetch; k++)
                    {
                        int aheadSlice = sliceDelta > 0
                            ? WrapGlobalSlice(newOrigin + cluster.SliceCount + k)
                            : WrapGlobalSlice(newOrigin - 1 - k);
                        MapPersistenceSystem.PrefetchMapSliceAsync(aheadSlice);
                    }
                }
            }
            finally
            {
                _isShifting = false;
            }
        }

        private static void ApplyClientClustersSync(int globalSpawnX)
        {
            _isShifting = true;
            try
            {
                if (!Main.dedServ && Main.LocalPlayer != null && Main.LocalPlayer.active)
                    MagicStorageCompat.CloseOpenStorage(Main.LocalPlayer);

                GlobalSpawnX = globalSpawnX;
                if (TryGlobalToLocalX(GlobalSpawnX, out int spawnLocalX, out _))
                    Main.spawnTileX = Math.Clamp(spawnLocalX, 100, WindowWidth - 100);

                SyncWindowRegistriesAndCompat();

                // Restore explored fog-of-war for the local player's active cluster
                ResetBackgroundParallaxOffset();
                MapPersistenceSystem.LoadActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                _mapDirty = false;
            }
            finally
            {
                _isShifting = false;
            }
        }

        private static void ShiftServerClientSectionsForCluster(WorldCluster cluster, int sliceDelta)
        {
            int step = Math.Abs(sliceDelta);
            if (step == 0)
                return;

            int startSec = Math.Clamp(cluster.LocalStartSlice, 0, Main.maxSectionsX - 1);
            int endSec = Math.Clamp(cluster.LocalStartSlice + cluster.SliceCount - 1, startSec, Main.maxSectionsX - 1);
            int secCount = endSec - startSec + 1;
            int maxSecY = Main.maxSectionsY;

            if (step >= secCount)
            {
                InvalidateServerClientSectionsForRange(startSec, secCount);
                return;
            }

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                RemoteClient client = Netplay.Clients[i];
                if (client == null || !client.IsActive || client.TileSections == null)
                    continue;

                if (sliceDelta > 0)
                {
                    for (int sx = startSec; sx <= endSec - step; sx++)
                    {
                        for (int sy = 0; sy < maxSecY; sy++)
                            client.TileSections[sx, sy] = client.TileSections[sx + step, sy];
                    }
                    for (int sx = endSec - step + 1; sx <= endSec; sx++)
                    {
                        for (int sy = 0; sy < maxSecY; sy++)
                            client.TileSections[sx, sy] = false;
                    }
                }
                else
                {
                    for (int sx = endSec; sx >= startSec + step; sx--)
                    {
                        for (int sy = 0; sy < maxSecY; sy++)
                            client.TileSections[sx, sy] = client.TileSections[sx - step, sy];
                    }
                    for (int sx = startSec; sx < startSec + step; sx++)
                    {
                        for (int sy = 0; sy < maxSecY; sy++)
                            client.TileSections[sx, sy] = false;
                    }
                }
            }
        }

        private static void InvalidateServerClientSectionsForRange(int startSlice, int sliceCount)
        {
            int startSec = Math.Clamp(startSlice, 0, Main.maxSectionsX);
            int endSec = Math.Clamp(startSlice + sliceCount, startSec, Main.maxSectionsX);
            int maxSecY = Main.maxSectionsY;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                RemoteClient client = Netplay.Clients[i];
                if (client == null || !client.IsActive || client.TileSections == null)
                    continue;

                for (int sx = startSec; sx < endSec; sx++)
                {
                    for (int sy = 0; sy < maxSecY; sy++)
                        client.TileSections[sx, sy] = false;
                }
            }
        }

        private static void InvalidateAllServerClientSections()
        {
            InvalidateServerClientSectionsForRange(0, Main.maxSectionsX);
        }

        /// <summary>
        /// Ensures targetGlobalX is centered inside Cluster 0 (Unified Mode / Singleplayer / Party Teleport).
        /// Returns true if the cluster had to reload to a new GlobalOriginSlice.
        /// </summary>
        public static bool EnsureGlobalXCentered(int targetGlobalX, bool forceOriginReload = false)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            if (IsSplitMode)
            {
                return CollapseToUnifiedCenteredAt(targetGlobalX);
            }

            WorldCluster c = Clusters[0];
            if (!forceOriginReload && c.ContainsGlobalX(targetGlobalX, margin: 600))
                return false;

            int targetSlice = Math.Clamp(targetGlobalX / SliceWidth, 0, TotalSlices - 1);
            int newOrigin = Math.Clamp(targetSlice - c.SliceCount / 2, 0, TotalSlices - c.SliceCount);
            return ReloadClusterToOrigin(c, newOrigin, forceReload: forceOriginReload);
        }

        internal static bool ReloadWindowToOrigin(int newOrigin)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            if (IsSplitMode)
            {
                int centerGlobalX = Math.Clamp((newOrigin + WindowSlices / 2) * SliceWidth, 0, TotalWorldWidth - 1);
                return CollapseToUnifiedCenteredAt(centerGlobalX);
            }

            return ReloadClusterToOrigin(Clusters[0], newOrigin);
        }

        internal static bool ReloadClusterToOrigin(WorldCluster cluster, int newOrigin, bool forceReload = false, bool broadcast = true, bool flushCurrent = true)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient || cluster == null || IsHardmodeGenerationActive)
                return false;

            bool allowNewGen = AllowNewContinentGeneration;
            if (IsWorldLoopActive)
            {
                newOrigin = WrapGlobalSlice(newOrigin);
            }
            else
            {
                newOrigin = Math.Clamp(newOrigin, 0, TotalSlices - cluster.SliceCount);
                if (!allowNewGen)
                {
                    var (genStart, genEnd) = GetContiguousGeneratedSliceRange(newOrigin + cluster.SliceCount / 2);
                    if (genEnd - genStart >= cluster.SliceCount)
                        newOrigin = Math.Clamp(newOrigin, genStart, genEnd - cluster.SliceCount);
                }
            }

            if (!forceReload && cluster.Active && newOrigin == cluster.GlobalOriginSlice)
                return false;

            // Enforce Golden Rule: reject any origin that overlaps another active cluster
            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                int slice = WrapGlobalSlice(newOrigin + offset);
                if (GetClusterContainingGlobalSlice(slice, exclude: cluster) != null)
                    return false;
                if (!allowNewGen && !IsStripAlreadyOnDisk(GetStripId(slice)))
                    return false;
            }

            _isShifting = true;
            try
            {
                CloseOpenChestsInCluster(cluster);
                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();

                // Never flush the unframed vanilla .wld buffer over disk slices before initial disk slices are loaded!
                bool shouldFlushCurrent = cluster.Active && flushCurrent && !_needsInitialFrame;
                if (shouldFlushCurrent)
                {
                    if (!Main.dedServ)
                        MapPersistenceSystem.SaveActiveClusterMap(cluster);
                    TownNpcRegistrySystem.DespawnAllTownNpcsInCluster(cluster);
                    FlushClusterToDisk(cluster, sync: false);
                }
                else if (cluster.Active)
                {
                    TownNpcRegistrySystem.DespawnAllTownNpcsInCluster(cluster);
                }

                for (int offset = 0; offset < cluster.SliceCount; offset++)
                {
                    int stripId = GetStripId(WrapGlobalSlice(newOrigin + offset));
                    if (!IsStripAlreadyOnDisk(stripId))
                        EnsureStripExists(stripId, notifyPlayer: true, cacheSlices: false);
                }

                ClearClusterRangeTilesAndObjects(cluster.LocalStartX, cluster.LocalEndX);
                cluster.Active = true;
                cluster.EmptyTicks = 0;
                cluster.GlobalOriginSlice = newOrigin;

                LoadClusterSlicesAndBlend(cluster);

                if (cluster == Clusters[0])
                    _needsInitialFrame = false;

                if (TryGlobalToLocalX(GlobalSpawnX, out int spawnLocalX, out _))
                    Main.spawnTileX = Math.Clamp(spawnLocalX, 100, WindowWidth - 100);

                TownNpcRegistrySystem.SpawnRegisteredTownNpcsInCluster(cluster);
                GlobalPylonSystem.RestoreMissingPylonsInCluster(cluster);
                SyncWindowRegistriesAndCompat();

                if (Main.netMode == NetmodeID.Server)
                {
                    InvalidateServerClientSectionsForRange(cluster.LocalStartSlice, cluster.SliceCount);
                    if (broadcast)
                        BroadcastSyncClustersPacket();
                }

                if (!Main.dedServ)
                {
                    ResetBackgroundParallaxOffset();
                    MapPersistenceSystem.LoadActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                    _mapDirty = false;
                }

                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;

                PrefetchSurroundingSlices();
                TrimSliceCache();
                return true;
            }
            finally
            {
                _isShifting = false;
            }
        }

        internal static bool TryComputeNonOverlappingOrigin(int targetGlobalX, int sliceCount, WorldCluster excludeCluster, out int resolvedOrigin)
        {
            int targetSlice = IsWorldLoopActive
                ? WrapGlobalSlice(targetGlobalX / SliceWidth)
                : Math.Clamp(targetGlobalX / SliceWidth, 0, TotalSlices - 1);

            if (IsWorldLoopActive)
            {
                int idealWrapped = WrapGlobalSlice(targetSlice - sliceCount / 2);
                // Try ideal origin first, then nudge slightly left/right to dodge any other active cluster
                for (int shift = 0; shift <= sliceCount / 2; shift++)
                {
                    for (int dir = 0; dir < (shift == 0 ? 1 : 2); dir++)
                    {
                        int candidate = WrapGlobalSlice(idealWrapped + (dir == 0 ? shift : -shift));
                        bool overlaps = false;
                        for (int offset = 0; offset < sliceCount; offset++)
                        {
                            if (GetClusterContainingGlobalSlice(WrapGlobalSlice(candidate + offset), exclude: excludeCluster) != null)
                            {
                                overlaps = true;
                                break;
                            }
                        }

                        if (!overlaps)
                        {
                            resolvedOrigin = candidate;
                            return true;
                        }
                    }
                }

                resolvedOrigin = idealWrapped;
                return false;
            }

            int idealOrigin = Math.Clamp(targetSlice - sliceCount / 2, 0, TotalSlices - sliceCount);

            int minAllowed = 0;
            int maxAllowedEnd = TotalSlices;

            if (!AllowNewContinentGeneration)
            {
                var (genStart, genEnd) = GetContiguousGeneratedSliceRange(targetSlice);
                minAllowed = genStart;
                maxAllowedEnd = genEnd;
            }

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster other = Clusters[i];
                if (!other.Active || other == excludeCluster)
                    continue;

                if (other.ContainsGlobalSlice(targetSlice))
                {
                    resolvedOrigin = other.GlobalOriginSlice;
                    return false;
                }

                if (other.GlobalEndSlice <= targetSlice)
                    minAllowed = Math.Max(minAllowed, other.GlobalEndSlice);
                else if (other.GlobalStartSlice > targetSlice)
                    maxAllowedEnd = Math.Min(maxAllowedEnd, other.GlobalStartSlice);
            }

            if (maxAllowedEnd - minAllowed < sliceCount)
            {
                resolvedOrigin = idealOrigin;
                return false;
            }

            resolvedOrigin = Math.Clamp(idealOrigin, minAllowed, maxAllowedEnd - sliceCount);
            return true;
        }

        /// <summary>
        /// Ensures an active cluster contains targetGlobalX for the given player without disturbing players in other clusters.
        /// Automatically enters Split Mode or allocates a free cluster slot when needed.
        /// </summary>
        public static bool EnsureClusterForPlayer(
            Player player,
            int targetGlobalX,
            out WorldCluster targetCluster,
            out bool allocatedOrReloaded,
            int innerMargin = 260)
        {
            targetCluster = null;
            allocatedOrReloaded = false;

            if (Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            targetGlobalX = Math.Clamp(targetGlobalX, 50, TotalWorldWidth - 50);

            if (Main.netMode == NetmodeID.SinglePlayer)
            {
                allocatedOrReloaded = EnsureGlobalXCentered(targetGlobalX);
                targetCluster = Clusters[0];
                return true;
            }

            // 1. Already loaded in some active cluster with comfortable margin?
            WorldCluster existing = GetClusterForGlobalX(targetGlobalX, innerMargin);
            if (existing != null)
            {
                targetCluster = existing;
                return true;
            }

            WorldCluster current = GetClusterForPlayer(player);
            int otherPlayersInCurrent = CountOtherActivePlayersInCluster(current, player?.whoAmI ?? -1);

            // 2. Player is alone in their current cluster -> simply reload their own cluster!
            if (current != null && otherPlayersInCurrent == 0)
            {
                if (TryComputeNonOverlappingOrigin(targetGlobalX, current.SliceCount, excludeCluster: current, out int newOrigin))
                {
                    allocatedOrReloaded = ReloadClusterToOrigin(current, newOrigin);
                    targetCluster = current;
                    return true;
                }

                // Target slice is already near/inside another active cluster
                WorldCluster near = GetClusterForGlobalX(targetGlobalX, margin: 40);
                if (near != null)
                {
                    targetCluster = near;
                    return true;
                }
            }

            // 3. Currently in Unified Mode with teammates in Cluster 0 -> transition cleanly into Split Mode!
            if (!IsSplitMode)
            {
                if (MaxClusters < 2)
                    return false;

                if (EnterSplitMode(player, targetGlobalX, out targetCluster))
                {
                    allocatedOrReloaded = true;
                    return true;
                }

                WorldCluster near = GetClusterForGlobalX(targetGlobalX, margin: 40);
                if (near != null)
                {
                    targetCluster = near;
                    return true;
                }
                return false;
            }

            // 4. Already in Split Mode -> allocate an inactive cluster slot
            WorldCluster freeSlot = null;
            for (int i = 0; i < Clusters.Length; i++)
            {
                if (!Clusters[i].Active)
                {
                    freeSlot = Clusters[i];
                    break;
                }
            }

            if (freeSlot == null)
            {
                // All slots are occupied; allow joining if target is within an existing cluster's wider edges
                WorldCluster edgeMatch = GetClusterForGlobalX(targetGlobalX, margin: 40);
                if (edgeMatch != null)
                {
                    targetCluster = edgeMatch;
                    return true;
                }
                return false;
            }

            if (!TryComputeNonOverlappingOrigin(targetGlobalX, freeSlot.SliceCount, excludeCluster: freeSlot, out int slotOrigin))
            {
                WorldCluster edgeMatch = GetClusterForGlobalX(targetGlobalX, margin: 40);
                if (edgeMatch != null)
                {
                    targetCluster = edgeMatch;
                    return true;
                }
                return false;
            }

            allocatedOrReloaded = ReloadClusterToOrigin(freeSlot, slotOrigin, forceReload: true);
            targetCluster = freeSlot;
            return true;
        }

        internal static bool EnterSplitMode(Player movingPlayer, int targetGlobalX, out WorldCluster movingCluster)
        {
            movingCluster = null;
            if (IsSplitMode || Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            if (WindowSlices == 42)
            {
                IsDenseLargeLayout = InfinityServerConfig.UseDenseLargeClusters;
                MaxClusters = IsDenseLargeLayout ? 5 : 4;
            }

            if (MaxClusters < 2)
                return false;

            var layout = WorldCluster.GetSplitSlotLayout(WindowSlices, WindowSlices == 42 && IsDenseLargeLayout);
            if (layout.Length < 2)
                return false;

            // Snapshot every active player's current Global X and velocity before re-partitioning
            var stayPlayers = new List<(Player Player, int GlobalX, float PosY, Vector2 Velocity)>();
            long sumStayX = 0;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active || (movingPlayer != null && i == movingPlayer.whoAmI))
                    continue;

                int gx = LocalToGlobalX((int)(p.Center.X / 16f));
                stayPlayers.Add((p, gx, p.position.Y, p.velocity));
                sumStayX += gx;
            }

            int stayCenterGlobalX = stayPlayers.Count > 0
                ? (int)(sumStayX / stayPlayers.Count)
                : LocalToGlobalX(Clusters[0].LocalCenterX);

            int slot0Slices = layout[0].SliceCount;
            int slot1Slices = layout[1].SliceCount;
            bool allowNewGen = AllowNewContinentGeneration;

            int staySlice = IsWorldLoopActive
                ? WrapGlobalSlice(stayCenterGlobalX / SliceWidth)
                : Math.Clamp(stayCenterGlobalX / SliceWidth, 0, TotalSlices - 1);
            int slot0Origin = IsWorldLoopActive
                ? WrapGlobalSlice(staySlice - slot0Slices / 2)
                : Math.Clamp(staySlice - slot0Slices / 2, 0, TotalSlices - slot0Slices);

            if (!IsWorldLoopActive && !allowNewGen)
            {
                var (genStart, genEnd) = GetContiguousGeneratedSliceRange(staySlice);
                if (genEnd - genStart >= slot0Slices)
                    slot0Origin = Math.Clamp(slot0Origin, genStart, genEnd - slot0Slices);
            }

            var tempSlot0 = new WorldCluster { Active = true, LocalStartSlice = 0, SliceCount = slot0Slices, GlobalOriginSlice = slot0Origin };
            if (tempSlot0.ContainsGlobalX(targetGlobalX, margin: 160))
                return false;

            // Compute non-overlapping Slot 1 origin
            int targetSlice = IsWorldLoopActive
                ? WrapGlobalSlice(targetGlobalX / SliceWidth)
                : Math.Clamp(targetGlobalX / SliceWidth, 0, TotalSlices - 1);

            if (!allowNewGen && !IsStripAlreadyOnDisk(GetStripId(targetSlice)))
                return false;

            int slot1Origin;
            if (IsWorldLoopActive)
            {
                slot1Origin = WrapGlobalSlice(targetSlice - slot1Slices / 2);
                for (int offset = 0; offset < slot1Slices; offset++)
                {
                    if (tempSlot0.ContainsGlobalSlice(WrapGlobalSlice(slot1Origin + offset)))
                        return false;
                }
            }
            else
            {
                int idealSlot1Origin = Math.Clamp(targetSlice - slot1Slices / 2, 0, TotalSlices - slot1Slices);
                int minBound = 0;
                int maxBound = TotalSlices;
                if (!allowNewGen)
                {
                    var (genStart, genEnd) = GetContiguousGeneratedSliceRange(targetSlice);
                    minBound = genStart;
                    maxBound = genEnd;
                }

                if (targetSlice < slot0Origin)
                {
                    int rightCap = Math.Min(slot0Origin, maxBound);
                    if (rightCap - minBound < slot1Slices)
                        return false;
                    slot1Origin = Math.Clamp(idealSlot1Origin, minBound, rightCap - slot1Slices);
                }
                else
                {
                    int leftCap = Math.Max(slot0Origin + slot0Slices, minBound);
                    if (maxBound - leftCap < slot1Slices)
                        return false;
                    slot1Origin = Math.Clamp(idealSlot1Origin, leftCap, maxBound - slot1Slices);
                }
            }

            if (!allowNewGen)
            {
                for (int offset = 0; offset < slot0Slices; offset++)
                {
                    if (!IsStripAlreadyOnDisk(GetStripId(WrapGlobalSlice(slot0Origin + offset))))
                        return false;
                }
                for (int offset = 0; offset < slot1Slices; offset++)
                {
                    if (!IsStripAlreadyOnDisk(GetStripId(WrapGlobalSlice(slot1Origin + offset))))
                        return false;
                }
            }

            _isShifting = true;
            try
            {
                CloseOpenChestsInCluster(null);
                var dynamicEntities = SnapshotDynamicEntities();

                if (!Main.dedServ && Main.LocalPlayer != null)
                    MapPersistenceSystem.SaveActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));

                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();
                TownNpcRegistrySystem.DespawnOutOfWindowTownNpcs(cluster: null, despawnAll: true);
                FlushActiveWindowToDisk(sync: false);

                for (int offset = 0; offset < slot0Slices; offset++)
                {
                    int s = GetStripId(WrapGlobalSlice(slot0Origin + offset));
                    if (!IsStripAlreadyOnDisk(s))
                        EnsureStripExists(s, notifyPlayer: true, cacheSlices: false);
                }
                for (int offset = 0; offset < slot1Slices; offset++)
                {
                    int s = GetStripId(WrapGlobalSlice(slot1Origin + offset));
                    if (!IsStripAlreadyOnDisk(s))
                        EnsureStripExists(s, notifyPlayer: true, cacheSlices: false);
                }

                ClearActiveWindowObjects();

                IsSplitMode = true;
                var newClusters = new WorldCluster[layout.Length];
                for (int i = 0; i < layout.Length; i++)
                {
                    newClusters[i] = new WorldCluster
                    {
                        Id = i,
                        Active = i <= 1,
                        LocalStartSlice = layout[i].StartSlice,
                        SliceCount = layout[i].SliceCount,
                        GlobalOriginSlice = i == 0 ? slot0Origin : (i == 1 ? slot1Origin : 0),
                        EmptyTicks = 0
                    };
                }
                Clusters = newClusters;

                LoadClusterSlicesAndBlend(Clusters[0]);
                LoadClusterSlicesAndBlend(Clusters[1]);
                ClearVoidDividers(preserveEntities: true);

                if (TryGlobalToLocalX(GlobalSpawnX, out int spawnLocalX, out _))
                    Main.spawnTileX = Math.Clamp(spawnLocalX, 100, WindowWidth - 100);

                TownNpcRegistrySystem.SpawnRegisteredTownNpcsInAllClusters();
                GlobalPylonSystem.RestoreMissingPylonsInActiveClusters();
                SyncWindowRegistriesAndCompat();

                // Preserve active bosses, enemies, dropped loot, and projectiles across the layout transition
                RelocateDynamicEntities(dynamicEntities);

                InvalidateAllServerClientSections();
                BroadcastSyncClustersPacket();

                foreach (var sp in stayPlayers)
                {
                    int localX = Math.Clamp(Clusters[0].GlobalToLocalX(sp.GlobalX), Clusters[0].LocalStartX + 20, Clusters[0].LocalEndX - 20);
                    Vector2 newPos = new Vector2(localX * 16f - sp.Player.width * 0.5f, sp.PosY);
                    RemoteClient.CheckSection(sp.Player.whoAmI, newPos);
                    sp.Player.Teleport(newPos, -1);
                    sp.Player.velocity = sp.Velocity;
                    NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, sp.Player.whoAmI, newPos.X, newPos.Y, -1);
                }

                if (!Main.dedServ)
                {
                    ResetBackgroundParallaxOffset();
                    MapPersistenceSystem.LoadActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                    _mapDirty = false;
                }

                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;
                PrefetchSurroundingSlices();
                TrimSliceCache();

                movingCluster = Clusters[1];
                return true;
            }
            finally
            {
                _isShifting = false;
            }
        }

        internal static bool CollapseToUnifiedCenteredAt(int centerGlobalX)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            var playerSnapshots = new List<(Player Player, int GlobalX, float PosY, Vector2 Velocity)>();
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active)
                    continue;

                playerSnapshots.Add((p, LocalToGlobalX((int)(p.Center.X / 16f)), p.position.Y, p.velocity));
            }

            int targetSlice = IsWorldLoopActive
                ? WrapGlobalSlice(centerGlobalX / SliceWidth)
                : Math.Clamp(centerGlobalX / SliceWidth, 0, TotalSlices - 1);
            int unifiedOrigin = IsWorldLoopActive
                ? WrapGlobalSlice(targetSlice - WindowSlices / 2)
                : Math.Clamp(targetSlice - WindowSlices / 2, 0, TotalSlices - WindowSlices);

            if (!IsWorldLoopActive && !AllowNewContinentGeneration)
            {
                var (genStart, genEnd) = GetContiguousGeneratedSliceRange(targetSlice);
                if (genEnd - genStart >= WindowSlices)
                    unifiedOrigin = Math.Clamp(unifiedOrigin, genStart, genEnd - WindowSlices);
            }

            _isShifting = true;
            try
            {
                CloseOpenChestsInCluster(null);
                var dynamicEntities = SnapshotDynamicEntities();

                if (!Main.dedServ && Main.LocalPlayer != null)
                    MapPersistenceSystem.SaveActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));

                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();
                TownNpcRegistrySystem.DespawnOutOfWindowTownNpcs(cluster: null, despawnAll: true);
                FlushActiveWindowToDisk(sync: false);

                for (int offset = 0; offset < WindowSlices; offset++)
                {
                    int s = GetStripId(WrapGlobalSlice(unifiedOrigin + offset));
                    if (!IsStripAlreadyOnDisk(s))
                        EnsureStripExists(s, notifyPlayer: true, cacheSlices: false);
                }

                ClearActiveWindowObjects();
                IsSplitMode = false;
                _singleClusterCollapseTicks = 0;
                Clusters = CreateUnifiedClusters(WindowSlices, unifiedOrigin);

                LoadClusterSlicesAndBlend(Clusters[0]);

                Main.spawnTileX = Math.Clamp(Clusters[0].GlobalToLocalX(GlobalSpawnX), 100, WindowWidth - 100);

                TownNpcRegistrySystem.SpawnRegisteredTownNpcsInAllClusters();
                GlobalPylonSystem.RestoreMissingPylonsInActiveClusters();
                SyncWindowRegistriesAndCompat();

                // Preserve active bosses, enemies, dropped loot, and projectiles across collapse
                RelocateDynamicEntities(dynamicEntities);

                if (Main.netMode == NetmodeID.Server)
                {
                    InvalidateAllServerClientSections();
                    BroadcastSyncClustersPacket();

                    foreach (var ps in playerSnapshots)
                    {
                        if (!Clusters[0].ContainsGlobalX(ps.GlobalX, margin: 40))
                            continue;

                        int localX = Clusters[0].GlobalToLocalX(ps.GlobalX);
                        Vector2 newPos = new Vector2(localX * 16f - ps.Player.width * 0.5f, ps.PosY);
                        RemoteClient.CheckSection(ps.Player.whoAmI, newPos);
                        ps.Player.Teleport(newPos, -1);
                        ps.Player.velocity = ps.Velocity;
                        NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, ps.Player.whoAmI, newPos.X, newPos.Y, -1);
                    }
                }

                if (!Main.dedServ)
                {
                    ResetBackgroundParallaxOffset();
                    MapPersistenceSystem.LoadActiveClusterMap(Clusters[0]);
                    _mapDirty = false;
                }

                Liquid.numLiquid = 0;
                LiquidBuffer.numLiquidBuffer = 0;
                PrefetchSurroundingSlices();
                TrimSliceCache();
                return true;
            }
            finally
            {
                _isShifting = false;
            }
        }

        private static void CloseOpenChestsInCluster(WorldCluster cluster)
        {
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active)
                    continue;

                if (cluster != null && GetClusterForPlayer(p) != cluster)
                    continue;

                MagicStorageCompat.CloseOpenStorage(p);

                if (p.chest < 0)
                    continue;

                p.chest = -1;
                if (Main.netMode == NetmodeID.Server)
                    NetMessage.SendData(MessageID.SyncPlayerChest, i, -1, null, -1, -1, -1, 0, i);
            }
        }

        private sealed class DynamicEntitySnapshot
        {
            public readonly List<(int Index, float GlobalPixelX)> Npcs = new();
            public readonly List<(int Index, float GlobalPixelX)> Items = new();
            public readonly List<(int Index, float GlobalPixelX)> Projectiles = new();
        }

        private static DynamicEntitySnapshot SnapshotDynamicEntities()
        {
            var snap = new DynamicEntitySnapshot();

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active || npc.townNPC)
                    continue;

                WorldCluster c = GetClusterForLocalX((int)(npc.Center.X / 16f));
                if (c != null && c.Active)
                    snap.Npcs.Add((i, c.LocalToGlobalPixelX(npc.position.X)));
            }

            for (int i = 0; i < Main.maxItems; i++)
            {
                Item item = Main.item[i];
                if (!item.active)
                    continue;

                WorldCluster c = GetClusterForLocalX((int)(item.Center.X / 16f));
                if (c != null && c.Active)
                    snap.Items.Add((i, c.LocalToGlobalPixelX(item.position.X)));
            }

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile proj = Main.projectile[i];
                if (!proj.active)
                    continue;

                WorldCluster c = GetClusterForLocalX((int)(proj.Center.X / 16f));
                if (c != null && c.Active)
                    snap.Projectiles.Add((i, c.LocalToGlobalPixelX(proj.position.X)));
            }

            return snap;
        }

        private static void RelocateDynamicEntities(DynamicEntitySnapshot snap)
        {
            if (snap == null)
                return;

            foreach (var entry in snap.Npcs)
            {
                NPC npc = Main.npc[entry.Index];
                if (!npc.active || npc.townNPC)
                    continue;

                int globalTileX = (int)(entry.GlobalPixelX / 16f);
                WorldCluster dest = GetClusterForGlobalX(globalTileX, margin: 20);
                if (dest != null)
                {
                    float newPosX = dest.GlobalToLocalPixelX(entry.GlobalPixelX);
                    float dx = newPosX - npc.position.X;
                    npc.position.X = newPosX;
                    npc.oldPosition.X += dx;
                    if (Main.netMode == NetmodeID.Server)
                        NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, entry.Index);
                }
                else
                {
                    npc.active = false;
                    if (Main.netMode == NetmodeID.Server)
                        NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, entry.Index);
                }
            }

            foreach (var entry in snap.Items)
            {
                Item item = Main.item[entry.Index];
                if (!item.active)
                    continue;

                int globalTileX = (int)(entry.GlobalPixelX / 16f);
                WorldCluster dest = GetClusterForGlobalX(globalTileX, margin: 16);
                if (dest != null)
                {
                    float newPosX = dest.GlobalToLocalPixelX(entry.GlobalPixelX);
                    float dx = newPosX - item.position.X;
                    item.position.X = newPosX;
                    item.oldPosition.X += dx;
                    if (Main.netMode == NetmodeID.Server)
                        NetMessage.SendData(MessageID.SyncItem, -1, -1, null, entry.Index);
                }
                else
                {
                    item.active = false;
                    if (Main.netMode == NetmodeID.Server)
                        NetMessage.SendData(MessageID.SyncItem, -1, -1, null, entry.Index);
                }
            }

            foreach (var entry in snap.Projectiles)
            {
                Projectile proj = Main.projectile[entry.Index];
                if (!proj.active)
                    continue;

                int globalTileX = (int)(entry.GlobalPixelX / 16f);
                WorldCluster dest = GetClusterForGlobalX(globalTileX, margin: 16);
                if (dest != null)
                {
                    float newPosX = dest.GlobalToLocalPixelX(entry.GlobalPixelX);
                    float dx = newPosX - proj.position.X;
                    proj.position.X = newPosX;
                    proj.oldPosition.X += dx;
                    if (proj.oldPos != null)
                    {
                        for (int k = 0; k < proj.oldPos.Length; k++)
                        {
                            if (proj.oldPos[k] != Vector2.Zero)
                                proj.oldPos[k].X += dx;
                        }
                    }
                    if (Main.netMode == NetmodeID.Server)
                        NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, entry.Index);
                }
                else
                {
                    proj.active = false;
                }
            }
        }

        internal static void DeactivateEmptyCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active || !IsSplitMode)
                return;

            _isShifting = true;
            try
            {
                CloseOpenChestsInCluster(cluster);
                TownNpcRegistrySystem.CaptureActiveTownNpcsIntoRegistry();
                GlobalPylonSystem.CaptureActivePylonsIntoRegistry();
                TownNpcRegistrySystem.DespawnAllTownNpcsInCluster(cluster);
                FlushClusterToDisk(cluster, sync: false);
                ClearClusterRangeTilesAndObjects(cluster.LocalStartX, cluster.LocalEndX);

                cluster.Active = false;
                cluster.EmptyTicks = 0;

                SyncWindowRegistriesAndCompat();
                InvalidateServerClientSectionsForRange(cluster.LocalStartSlice, cluster.SliceCount);
                BroadcastSyncClustersPacket();
            }
            finally
            {
                _isShifting = false;
            }
        }

        private static void LoadClusterSlicesAndBlend(WorldCluster cluster)
        {
            bool anyUnframed = false;
            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                int localSlice = cluster.LocalStartSlice + offset;
                LoadSliceIntoBuffer(cluster.GetGlobalSliceAtOffset(offset), localSlice, out bool wasPreFramed);
                if (!wasPreFramed)
                    anyUnframed = true;
            }

            for (int offset = 1; offset < cluster.SliceCount; offset++)
            {
                int leftGlobalSlice = cluster.GetGlobalSliceAtOffset(offset - 1);
                int rightGlobalSlice = cluster.GetGlobalSliceAtOffset(offset);
                if (rightGlobalSlice % StripSlices == 0 || leftGlobalSlice != rightGlobalSlice - 1)
                    TryBlendSeam(localSeamX: (cluster.LocalStartSlice + offset) * SliceWidth, leftGlobalSlice: leftGlobalSlice, rightGlobalSlice: rightGlobalSlice);
            }

            if (anyUnframed)
            {
                FrameTileColumns(Math.Max(2, cluster.LocalStartX), Math.Min(WindowWidth - 3, cluster.LocalEndX - 1));
                for (int offset = 0; offset < cluster.SliceCount; offset++)
                {
                    int localSlice = cluster.LocalStartSlice + offset;
                    int globalSlice = cluster.GetGlobalSliceAtOffset(offset);
                    SliceCache[globalSlice] = CaptureSliceFromBuffer(
                        localSlice * SliceWidth,
                        isFramed: true,
                        hasBeenBlended: IsSliceMarkedBlended(globalSlice));
                }
            }
            else
            {
                for (int offset = 1; offset < cluster.SliceCount; offset++)
                    FrameClusterSliceSeamOnly(cluster, cluster.LocalStartSlice + offset);
            }
        }

        private static void ClearVoidDividers(bool preserveEntities = false)
        {
            foreach (int dividerSlice in WorldCluster.GetDividerSlices(WindowSlices, WindowSlices == 42 && IsDenseLargeLayout))
            {
                int startX = dividerSlice * SliceWidth;
                ClearClusterRangeTilesAndObjects(startX, startX + SliceWidth, preserveEntities);
            }
        }

        internal static int CountOtherActivePlayersInCluster(WorldCluster cluster, int excludeWhoAmI)
        {
            if (cluster == null || !cluster.Active)
                return 0;

            int count = 0;
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (i == excludeWhoAmI)
                    continue;

                Player p = Main.player[i];
                if (p != null && p.active && GetClusterForPlayer(p) == cluster)
                    count++;
            }
            return count;
        }

        public static int FindSafeTeleportY(int localX)
        {
            int x = Math.Clamp(localX, 50, WindowWidth - 52);
            int startY = Math.Clamp((int)(Main.worldSurface * 0.50), 110, Math.Max(120, WindowHeight - 100));

            for (int y = startY; y < WindowHeight - 40; y++)
            {
                Tile floorL = Main.tile[x, y];
                Tile floorR = Main.tile[x + 1, y];

                bool isFloor = (floorL.HasTile && Main.tileSolid[floorL.TileType])
                    || (floorR.HasTile && Main.tileSolid[floorR.TileType])
                    || floorL.LiquidAmount > 128
                    || floorR.LiquidAmount > 128;

                if (!isFloor)
                    continue;

                bool clearAbove = true;
                for (int dy = 1; dy <= 3; dy++)
                {
                    Tile tL = Main.tile[x, y - dy];
                    Tile tR = Main.tile[x + 1, y - dy];
                    if ((tL.HasTile && Main.tileSolid[tL.TileType]) || (tR.HasTile && Main.tileSolid[tR.TileType]))
                    {
                        clearAbove = false;
                        break;
                    }
                }

                if (clearAbove)
                    return y;
            }

            return Math.Clamp((int)Main.worldSurface - 20, 100, WindowHeight - 100);
        }

        private static bool IsColumnMajorTilemap()
        {
            if (Main.tile.Width < WindowWidth || Main.tile.Height < WindowHeight)
                return false;

            nint rowStep = Unsafe.ByteOffset(
                ref Main.tile[0, 0].Get<TileTypeData>(),
                ref Main.tile[0, 1].Get<TileTypeData>());
            return rowStep == Unsafe.SizeOf<TileTypeData>();
        }

        private static void ShiftClusterTilesFast(WorldCluster cluster, int tileShift)
        {
            int startX = cluster.LocalStartX;
            int endX = cluster.LocalEndX;

            if (IsColumnMajorTilemap())
            {
                ShiftClusterTileDataLayer<TileTypeData>(startX, endX, tileShift);
                ShiftClusterTileDataLayer<WallTypeData>(startX, endX, tileShift);
                ShiftClusterTileDataLayer<LiquidData>(startX, endX, tileShift);
                ShiftClusterTileDataLayer<TileWallWireStateData>(startX, endX, tileShift);
                ShiftClusterTileDataLayer<TileWallBrightnessInvisibilityData>(startX, endX, tileShift);
                return;
            }

            if (tileShift < 0)
            {
                int shift = -tileShift;
                for (int x = startX; x < endX - shift; x++)
                {
                    int srcX = x + shift;
                    for (int y = 0; y < WindowHeight; y++)
                        Main.tile[x, y].CopyFrom(Main.tile[srcX, y]);
                }
                for (int x = endX - shift; x < endX; x++)
                {
                    for (int y = 0; y < WindowHeight; y++)
                        Main.tile[x, y].ClearEverything();
                }
            }
            else
            {
                int shift = tileShift;
                for (int x = endX - 1; x >= startX + shift; x--)
                {
                    int srcX = x - shift;
                    for (int y = 0; y < WindowHeight; y++)
                        Main.tile[x, y].CopyFrom(Main.tile[srcX, y]);
                }
                for (int x = startX; x < startX + shift; x++)
                {
                    for (int y = 0; y < WindowHeight; y++)
                        Main.tile[x, y].ClearEverything();
                }
            }
        }

        private static void ShiftClusterTileDataLayer<T>(int startX, int endX, int tileShift) where T : unmanaged, ITileData
        {
            int shift = Math.Abs(tileShift);
            int width = endX - startX;
            int colStrideElems = (int)(Unsafe.ByteOffset(ref Main.tile[0, 0].Get<T>(), ref Main.tile[1, 0].Get<T>()) / Unsafe.SizeOf<T>());

            // Fast path: single bulk memmove + clear across the entire contiguous tilemap layer
            if (colStrideElems >= WindowHeight && colStrideElems <= Main.tile.Height + 1)
            {
                int copyElems = (width - shift) * colStrideElems;
                int clearElems = shift * colStrideElems;

                if (tileShift < 0)
                {
                    var src = MemoryMarshal.CreateSpan(ref Main.tile[startX + shift, 0].Get<T>(), copyElems);
                    var dst = MemoryMarshal.CreateSpan(ref Main.tile[startX, 0].Get<T>(), copyElems);
                    src.CopyTo(dst);
                    MemoryMarshal.CreateSpan(ref Main.tile[endX - shift, 0].Get<T>(), clearElems).Clear();
                }
                else
                {
                    var src = MemoryMarshal.CreateSpan(ref Main.tile[startX, 0].Get<T>(), copyElems);
                    var dst = MemoryMarshal.CreateSpan(ref Main.tile[startX + shift, 0].Get<T>(), copyElems);
                    src.CopyTo(dst);
                    MemoryMarshal.CreateSpan(ref Main.tile[startX, 0].Get<T>(), clearElems).Clear();
                }
                return;
            }

            if (tileShift < 0)
            {
                for (int x = startX; x < endX - shift; x++)
                {
                    var src = MemoryMarshal.CreateSpan(ref Main.tile[x + shift, 0].Get<T>(), WindowHeight);
                    var dst = MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), WindowHeight);
                    src.CopyTo(dst);
                }

                for (int x = endX - shift; x < endX; x++)
                {
                    MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), WindowHeight).Clear();
                }
            }
            else
            {
                for (int x = endX - 1; x >= startX + shift; x--)
                {
                    var src = MemoryMarshal.CreateSpan(ref Main.tile[x - shift, 0].Get<T>(), WindowHeight);
                    var dst = MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), WindowHeight);
                    src.CopyTo(dst);
                }

                for (int x = startX; x < startX + shift; x++)
                {
                    MemoryMarshal.CreateSpan(ref Main.tile[x, 0].Get<T>(), WindowHeight).Clear();
                }
            }
        }

        private static void ShiftClusterMapFast(WorldCluster cluster, int tileShift)
        {
            if (Main.dedServ || Main.Map == null)
                return;

            int startX = cluster.LocalStartX;
            int endX = cluster.LocalEndX;
            int width = endX - startX;

            if (MapTilesField?.GetValue(Main.Map) is MapTile[,] mapTiles)
            {
                int dim0 = mapTiles.GetLength(0);
                int dim1 = mapTiles.GetLength(1);
                if (dim0 >= WindowWidth && dim1 >= WindowHeight)
                {
                    int shift = Math.Abs(tileShift);
                    if (tileShift < 0)
                    {
                        Array.Copy(mapTiles, (startX + shift) * dim1, mapTiles, startX * dim1, (width - shift) * dim1);
                        Array.Clear(mapTiles, (endX - shift) * dim1, shift * dim1);
                    }
                    else
                    {
                        Array.Copy(mapTiles, startX * dim1, mapTiles, (startX + shift) * dim1, (width - shift) * dim1);
                        Array.Clear(mapTiles, startX * dim1, shift * dim1);
                    }
                    return;
                }
            }

            MapTile emptyMap = default;
            if (tileShift < 0)
            {
                int shift = -tileShift;
                for (int x = startX; x < endX - shift; x++)
                {
                    int srcX = x + shift;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        MapTile mt = Main.Map[srcX, y];
                        Main.Map.SetTile(x, y, ref mt);
                    }
                }
                for (int x = endX - shift; x < endX; x++)
                {
                    for (int y = 0; y < WindowHeight; y++)
                        Main.Map.SetTile(x, y, ref emptyMap);
                }
            }
            else
            {
                int shift = tileShift;
                for (int x = endX - 1; x >= startX + shift; x--)
                {
                    int srcX = x - shift;
                    for (int y = 0; y < WindowHeight; y++)
                    {
                        MapTile mt = Main.Map[srcX, y];
                        Main.Map.SetTile(x, y, ref mt);
                    }
                }
                for (int x = startX; x < startX + shift; x++)
                {
                    for (int y = 0; y < WindowHeight; y++)
                        Main.Map.SetTile(x, y, ref emptyMap);
                }
            }
        }

        private static void FrameClusterSliceSeamOnly(WorldCluster cluster, int localSlice)
        {
            int seamX = localSlice == cluster.LocalStartSlice
                ? (cluster.LocalStartSlice + 1) * SliceWidth
                : localSlice * SliceWidth;

            int minX = Math.Max(cluster.LocalStartX + 2, seamX - 2);
            int maxX = Math.Min(cluster.LocalEndX - 3, seamX + 1);
            FrameTileColumns(minX, maxX);
        }

        private static void FrameClusterLocalSliceFull(WorldCluster cluster, int localSlice)
        {
            int minX = Math.Max(cluster.LocalStartX + 2, localSlice * SliceWidth - 2);
            int maxX = Math.Min(cluster.LocalEndX - 3, (localSlice + 1) * SliceWidth + 1);
            FrameTileColumns(minX, maxX);
        }

        internal static void FrameTileColumns(int startX, int endX)
        {
            int minX = Math.Clamp(startX, 2, WindowWidth - 3);
            int maxX = Math.Clamp(endX, 2, WindowWidth - 3);

            bool prevGen = WorldGen.gen;
            bool prevNoTileActions = WorldGen.noTileActions;

            WorldGen.gen = false;
            WorldGen.noTileActions = false;

            try
            {
                for (int x = minX; x <= maxX; x++)
                {
                    for (int y = 5; y < WindowHeight - 5; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (tile.HasTile && !Main.tileFrameImportant[tile.TileType])
                            WorldGen.TileFrame(x, y, resetFrame: true, noBreak: true);

                        if (tile.WallType > WallID.None)
                            Framing.WallFrame(x, y, resetFrame: true);
                    }
                }
            }
            finally
            {
                WorldGen.gen = prevGen;
                WorldGen.noTileActions = prevNoTileActions;
            }
        }

        private static void ShiftClusterObjects(WorldCluster cluster, int dxTiles, float dxPixels)
        {
            int minTileX = cluster.LocalStartX;
            int maxTileX = cluster.LocalEndX;
            float minPixX = minTileX * 16f;
            float maxPixX = maxTileX * 16f;

            if (!Main.dedServ && Main.LocalPlayer != null && Main.LocalPlayer.active)
            {
                float localPlayerX = Main.LocalPlayer.Center.X;
                if (localPlayerX >= minPixX && localPlayerX < maxPixX)
                {
                    Main.screenPosition.X += dxPixels;
                    Main.screenLastPosition.X += dxPixels;
                    ShiftClientVisualState(dxTiles, dxPixels, minPixX, maxPixX);
                }
            }

            if (Main.dungeonX >= minTileX && Main.dungeonX < maxTileX)
                Main.dungeonX += dxTiles;

            FargosCompat.ShiftWorldCoordinates(dxTiles, minTileX, maxTileX);
            ThoriumCompat.ShiftWorldCoordinates(dxTiles, minTileX, maxTileX);

            if (cluster.ContainsGlobalX(GlobalSpawnX))
                Main.spawnTileX = Math.Clamp(cluster.GlobalToLocalX(GlobalSpawnX) + dxTiles, 100, WindowWidth - 100);

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (!p.active)
                    continue;

                if (p.Center.X >= minPixX && p.Center.X < maxPixX)
                {
                    p.position.X += dxPixels;
                    p.oldPosition.X += dxPixels;
                    if (p.shadowPos != null)
                    {
                        for (int k = 0; k < p.shadowPos.Length; k++)
                        {
                            if (p.shadowPos[k] != Vector2.Zero)
                                p.shadowPos[k].X += dxPixels;
                        }
                    }
                    if (p.SpawnX >= minTileX && p.SpawnX < maxTileX)
                        p.SpawnX += dxTiles;

                    MagicStorageCompat.ShiftPlayerStorageState(p, dxTiles, minTileX, maxTileX);
                }
            }

            for (int i = 0; i < Main.maxChests; i++)
            {
                Chest c = Main.chest[i];
                if (c != null && c.x >= minTileX && c.x < maxTileX)
                    c.x += dxTiles;
            }

            for (int i = 0; i < Sign.maxSigns; i++)
            {
                Sign s = Main.sign[i];
                if (s != null && s.x >= minTileX && s.x < maxTileX)
                    s.x += dxTiles;
            }

            lock (TileEntity.EntityCreationLock)
            {
                var entities = new List<TileEntity>(TileEntity.ByID.Values);
                TileEntity.ByPosition.Clear();
                foreach (TileEntity te in entities)
                {
                    if (te.Position.X >= minTileX && te.Position.X < maxTileX)
                    {
                        int newX = te.Position.X + dxTiles;
                        if (newX < minTileX || newX >= maxTileX)
                        {
                            TileEntity.ByID.Remove(te.ID);
                            continue;
                        }
                        te.Position = new Point16((short)newX, te.Position.Y);
                        MagicStorageCompat.ShiftTileEntityInternalPoints(te, dxTiles);
                    }

                    TileEntity.ByPosition[te.Position] = te;
                }
            }

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active)
                    continue;

                bool npcInCluster = npc.Center.X >= minPixX && npc.Center.X < maxPixX;
                bool homeInCluster = npc.homeTileX >= minTileX && npc.homeTileX < maxTileX;

                if (!npcInCluster && !homeInCluster)
                    continue;

                if (npcInCluster)
                {
                    npc.position.X += dxPixels;
                    npc.oldPosition.X += dxPixels;
                    if (npc.ModNPC != null)
                    {
                        FargosCompat.ShiftModEntityWorldVectors(npc.ModNPC, dxPixels, minPixX, maxPixX);
                        StarsAboveCompat.ShiftModEntityWorldVectors(npc.ModNPC, dxPixels, minPixX, maxPixX);
                        ThoriumCompat.ShiftModEntityWorldVectors(npc.ModNPC, dxPixels, minPixX, maxPixX);
                    }
                }

                if (homeInCluster)
                    npc.homeTileX += dxTiles;

                if (npc.townNPC)
                {
                    bool posOutOfBounds = npc.position.X < (minTileX + 10) * 16f || npc.position.X > (maxTileX - 10) * 16f;
                    bool homeOutOfBounds = !npc.homeless && (npc.homeTileX < minTileX + 10 || npc.homeTileX >= maxTileX - 10);
                    if (homeOutOfBounds)
                    {
                        npc.active = false;
                    }
                    else if (posOutOfBounds)
                    {
                        if (!npc.homeless && npc.homeTileX >= minTileX + 10 && npc.homeTileX < maxTileX - 10)
                        {
                            int safeY = Math.Clamp(npc.homeTileY - 3, 20, WindowHeight - 20);
                            npc.position = new Vector2(npc.homeTileX * 16f, safeY * 16f);
                            npc.oldPosition = npc.position;
                        }
                        else
                        {
                            npc.active = false;
                        }
                    }
                }
                else if (npc.position.X < (minTileX + 20) * 16f || npc.position.X > (maxTileX - 20) * 16f)
                {
                    npc.active = false;
                }
            }

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile proj = Main.projectile[i];
                if (!proj.active || proj.Center.X < minPixX || proj.Center.X >= maxPixX)
                    continue;

                proj.position.X += dxPixels;
                proj.oldPosition.X += dxPixels;
                if (proj.ModProjectile != null)
                {
                    FargosCompat.ShiftModEntityWorldVectors(proj.ModProjectile, dxPixels, minPixX, maxPixX);
                    StarsAboveCompat.ShiftModEntityWorldVectors(proj.ModProjectile, dxPixels, minPixX, maxPixX);
                    ThoriumCompat.ShiftModEntityWorldVectors(proj.ModProjectile, dxPixels, minPixX, maxPixX);
                }
                if (proj.Center.X < minPixX || proj.Center.X >= maxPixX)
                {
                    proj.active = false;
                    continue;
                }

                if (proj.oldPos != null)
                {
                    for (int k = 0; k < proj.oldPos.Length; k++)
                    {
                        if (proj.oldPos[k] != Vector2.Zero)
                            proj.oldPos[k].X += dxPixels;
                    }
                }
            }

            for (int i = 0; i < Main.maxItems; i++)
            {
                Item item = Main.item[i];
                if (!item.active || item.Center.X < minPixX || item.Center.X >= maxPixX)
                    continue;

                item.position.X += dxPixels;
                item.oldPosition.X += dxPixels;
                if (item.Center.X < minPixX || item.Center.X >= maxPixX)
                    item.active = false;
            }

            if (!Main.dedServ)
            {
                for (int i = 0; i < Main.maxDust; i++)
                {
                    if (Main.dust[i].active && Main.dust[i].position.X >= minPixX && Main.dust[i].position.X < maxPixX)
                    {
                        Main.dust[i].position.X += dxPixels;
                        if (Main.dust[i].position.X < minPixX || Main.dust[i].position.X >= maxPixX)
                            Main.dust[i].active = false;
                    }
                }

                for (int i = 0; i < Main.maxGore; i++)
                {
                    if (Main.gore[i].active && Main.gore[i].position.X >= minPixX && Main.gore[i].position.X < maxPixX)
                    {
                        Main.gore[i].position.X += dxPixels;
                        if (Main.gore[i].position.X < minPixX || Main.gore[i].position.X >= maxPixX)
                            Main.gore[i].active = false;
                    }
                }
            }
        }
    }
}
