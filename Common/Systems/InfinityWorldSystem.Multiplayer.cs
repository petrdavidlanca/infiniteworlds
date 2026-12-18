using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        internal enum PacketType : byte
        {
            ShiftCluster = 1,
            SyncClusters = 2,
            SyncTownNpcs = 3,
            SyncPylons = 4,
            RequestGlobalPylonTeleport = 5,
            SyncPlayerBed = 6,
            RequestBedSpawn = 7,
            RequestCrossClusterWormhole = 8,
            SyncReturnPortal = 9,
            SyncStripMetadata = 10,
            ConsumeWormholePotion = 11
        }

        private static List<Player>[] _clusterPlayerBuckets = Array.Empty<List<Player>>();

        private static void LoadMultiplayerHooks()
        {
            On_Player.UnityTeleport += HookUnityTeleport;
            On_MessageBuffer.GetData += HookMessageBufferGetData;
        }

        private static void UnloadMultiplayerHooks()
        {
            On_Player.UnityTeleport -= HookUnityTeleport;
            On_MessageBuffer.GetData -= HookMessageBufferGetData;
        }

        private static void HookUnityTeleport(On_Player.orig_UnityTeleport orig, Player self, Vector2 telePos)
        {
            orig(self, telePos);

            if (!IsInfinityWorld || self == null)
                return;

            self.velocity = Vector2.Zero;
            self.fallStart = (int)(telePos.Y / 16f);
            ResetTetherWarnCooldown(self.whoAmI);
        }

        private static void HookMessageBufferGetData(
            On_MessageBuffer.orig_GetData orig,
            MessageBuffer self,
            int start,
            int length,
            out int messageType)
        {
            if (IsInfinityWorld
                && Main.netMode == NetmodeID.Server
                && self != null
                && self.readBuffer != null
                && start >= 0
                && start + 3 < self.readBuffer.Length
                && self.readBuffer[start] == MessageID.TeleportEntity)
            {
                byte flags = self.readBuffer[start + 1];
                int teleportType = flags & 3;
                if (teleportType == 2) // PlayerToPlayer (Wormhole Potion)
                {
                    int targetWhoAmI = BitConverter.ToInt16(self.readBuffer, start + 2);
                    if (targetWhoAmI >= 0 && targetWhoAmI < Main.maxPlayers)
                    {
                        Player target = Main.player[targetWhoAmI];
                        if (target != null && target.active && !target.dead)
                        {
                            RemoteClient.CheckSection(self.whoAmI, target.position);
                            ResetTetherWarnCooldown(self.whoAmI);
                        }
                    }
                }
            }

            orig(self, start, length, out messageType);
        }

        private static void UpdateMultiplayerClusters()
        {
            // Keep void divider slices strictly free of wandering enemies, projectiles, and straying players
            if (IsSplitMode)
            {
                CleanVoidDividerEntities();
            }

            if (_clusterPlayerBuckets.Length != Clusters.Length)
            {
                _clusterPlayerBuckets = new List<Player>[Clusters.Length];
                for (int i = 0; i < Clusters.Length; i++)
                    _clusterPlayerBuckets[i] = new List<Player>(8);
            }
            else
            {
                for (int i = 0; i < _clusterPlayerBuckets.Length; i++)
                    _clusterPlayerBuckets[i].Clear();
            }
            var playersPerCluster = _clusterPlayerBuckets;

            int totalActivePlayers = 0;
            int allMinGlobalX = int.MaxValue;
            int allMaxGlobalX = int.MinValue;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (TetherWarnCooldown[i] > 0)
                    TetherWarnCooldown[i]--;

                Player p = Main.player[i];
                if (p == null || !p.active)
                    continue;

                WorldCluster c = GetClusterForPlayer(p);
                if (c != null && c.Active)
                {
                    playersPerCluster[c.Id].Add(p);
                    int gx = c.LocalToGlobalX((int)(p.Center.X / 16f));
                    if (gx < allMinGlobalX) allMinGlobalX = gx;
                    if (gx > allMaxGlobalX) allMaxGlobalX = gx;
                    totalActivePlayers++;
                }
            }

            if (totalActivePlayers == 0)
                return;

            // 1. Deactivate empty split clusters after brief grace period
            int occupiedClusters = 0;
            WorldCluster singleOccupied = null;

            for (int i = 0; i < Clusters.Length; i++)
            {
                WorldCluster c = Clusters[i];
                if (!c.Active)
                    continue;

                if (playersPerCluster[i].Count > 0)
                {
                    c.EmptyTicks = 0;
                    occupiedClusters++;
                    singleOccupied = c;
                }
                else if (IsSplitMode)
                {
                    c.EmptyTicks++;
                    if (c.EmptyTicks >= 60)
                    {
                        DeactivateEmptyCluster(c);
                        return;
                    }
                }
            }

            // 2. Collapse back into full-width Unified Mode when everyone is back in 1 cluster for 3s (never during a boss fight!)
            bool bossActive = NPC.AnyDanger(quickBossNPCCheck: true);
            if (IsSplitMode)
            {
                if (occupiedClusters == 1 && singleOccupied != null && !bossActive)
                {
                    if (++_singleClusterCollapseTicks >= 180)
                    {
                        int centerGlobalX = (allMinGlobalX + allMaxGlobalX) / 2;
                        CollapseToUnifiedCenteredAt(centerGlobalX);
                        return;
                    }
                }
                else
                {
                    _singleClusterCollapseTicks = 0;
                }
            }

            // 3. Process each occupied cluster independently
            for (int cIdx = 0; cIdx < Clusters.Length; cIdx++)
            {
                WorldCluster cluster = Clusters[cIdx];
                if (!cluster.Active || playersPerCluster[cIdx].Count == 0)
                    continue;

                int minX = int.MaxValue;
                int maxX = int.MinValue;
                int aliveCount = 0;

                foreach (Player p in playersPerCluster[cIdx])
                {
                    if (p.dead)
                        continue;

                    int tileX = (int)(p.Center.X / 16f);

                    // 3a. Seamless Portal Handoff into an immediately adjacent global cluster
                    if (IsSplitMode)
                    {
                        if (tileX > cluster.LocalEndX - 40)
                        {
                            WorldCluster eastAdj = GetClusterContainingGlobalSlice(WrapGlobalSlice(cluster.GlobalOriginSlice + cluster.SliceCount), exclude: cluster);
                            if (eastAdj != null && eastAdj.Active)
                            {
                                int handoffLocalX = eastAdj.LocalStartX + 52;
                                float safeY = GetSafeHandoffPosY(handoffLocalX, p);
                                Vector2 handoffPos = new Vector2(handoffLocalX * 16f - p.width * 0.5f, safeY);
                                HandoffPlayerSilently(p, handoffPos);
                                continue;
                            }
                        }
                        else if (tileX < cluster.LocalStartX + 40)
                        {
                            WorldCluster westAdj = GetClusterContainingGlobalSlice(WrapGlobalSlice(cluster.GlobalOriginSlice - 1), exclude: cluster);
                            if (westAdj != null && westAdj.Active)
                            {
                                int handoffLocalX = westAdj.LocalEndX - 52;
                                float safeY = GetSafeHandoffPosY(handoffLocalX, p);
                                Vector2 handoffPos = new Vector2(handoffLocalX * 16f - p.width * 0.5f, safeY);
                                HandoffPlayerSilently(p, handoffPos);
                                continue;
                            }
                        }
                    }

                    if (tileX < minX) minX = tileX;
                    if (tileX > maxX) maxX = tileX;
                    aliveCount++;
                }

                if (aliveCount == 0)
                    continue;

                int midX = (minX + maxX) / 2;
                int edgeMargin = IsSplitMode ? SplitEdgeMargin : TetherEdgeMargin;
                int targetStep = GetShiftStepSlices(cluster);
                int triggerOffset = targetStep * SliceWidth;

                // 3b. Independent per-cluster adaptive batch treadmill shift
                bool bossDeferredRight = false;
                bool bossDeferredLeft = false;

                bool allowNewGen = AllowNewContinentGeneration;
                bool canShiftEast = IsWorldLoopActive || cluster.GlobalEndSlice < TotalSlices;
                bool canShiftWest = IsWorldLoopActive || cluster.GlobalOriginSlice > 0;

                bool arenaLocked = HasArenaLockBossInCluster(cluster);
                bool wantShiftRight = canShiftEast && (arenaLocked
                    ? maxX > cluster.LocalEndX - BossArenaEmergencyEdgeMargin
                    : (midX > cluster.LocalCenterX + triggerOffset || maxX > cluster.LocalEndX - edgeMargin));
                bool wantShiftLeft = !wantShiftRight && canShiftWest && (arenaLocked
                    ? minX < cluster.LocalStartX + BossArenaEmergencyEdgeMargin
                    : (midX < cluster.LocalCenterX - triggerOffset || minX < cluster.LocalStartX + edgeMargin));

                if (wantShiftRight)
                {
                    int safeStep = Math.Min(targetStep, (minX - (cluster.LocalStartX + edgeMargin)) / SliceWidth);
                    if (safeStep >= 1)
                    {
                        int incomingSlice = WrapGlobalSlice(cluster.GlobalOriginSlice + cluster.SliceCount);
                        WorldCluster blocker = GetClusterContainingGlobalSlice(incomingSlice, exclude: cluster);
                        if (blocker != null)
                        {
                            if (IsSplitMode && !bossActive && CountActiveClusters() == 2 && (allMaxGlobalX - allMinGlobalX) < WindowWidth - 600)
                            {
                                CollapseToUnifiedCenteredAt((allMinGlobalX + allMaxGlobalX) / 2);
                                return;
                            }
                        }
                        else if (ShiftCluster(cluster, +safeStep))
                        {
                            return;
                        }
                        else if (allowNewGen && bossActive && (InfinityServerConfig.Instance?.DeferStripGenDuringBoss ?? true) && !IsStripAlreadyOnDisk(GetStripId(incomingSlice)))
                        {
                            bossDeferredRight = true;
                        }
                    }
                }
                else if (wantShiftLeft)
                {
                    int safeStep = Math.Min(targetStep, ((cluster.LocalEndX - edgeMargin) - maxX) / SliceWidth);
                    if (safeStep >= 1)
                    {
                        int incomingSlice = WrapGlobalSlice(cluster.GlobalOriginSlice - 1);
                        WorldCluster blocker = GetClusterContainingGlobalSlice(incomingSlice, exclude: cluster);
                        if (blocker != null)
                        {
                            if (IsSplitMode && !bossActive && CountActiveClusters() == 2 && (allMaxGlobalX - allMinGlobalX) < WindowWidth - 600)
                            {
                                CollapseToUnifiedCenteredAt((allMinGlobalX + allMaxGlobalX) / 2);
                                return;
                            }
                        }
                        else if (ShiftCluster(cluster, -safeStep))
                        {
                            return;
                        }
                        else if (allowNewGen && bossActive && (InfinityServerConfig.Instance?.DeferStripGenDuringBoss ?? true) && !IsStripAlreadyOnDisk(GetStripId(incomingSlice)))
                        {
                            bossDeferredLeft = true;
                        }
                    }
                }

                // 3c. Edge separation check: Boss-deferral hold OR Auto-Split OR full-slot fallback tether
                int softMinTileX = cluster.LocalStartX + 220;
                int softMaxTileX = cluster.LocalEndX - 220;

                foreach (Player p in playersPerCluster[cIdx])
                {
                    if (p.dead)
                        continue;

                    int tileX = (int)(p.Center.X / 16f);

                    if ((bossDeferredRight && tileX > softMaxTileX) || (bossDeferredLeft && tileX < softMinTileX))
                    {
                        float clampedX = (bossDeferredRight ? softMaxTileX - 10 : softMinTileX + 10) * 16f;
                        Vector2 holdDest = new Vector2(clampedX, p.position.Y);
                        p.Teleport(holdDest, TeleportationStyleID.RodOfDiscord);
                        NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, p.whoAmI, holdDest.X, holdDest.Y, TeleportationStyleID.RodOfDiscord);

                        if (TetherWarnCooldown[p.whoAmI] == 0)
                        {
                            TetherWarnCooldown[p.whoAmI] = 180;
                            ChatHelper.SendChatMessageToClient(
                                ModLocalization.Network("Messages.BossGenDeferred"),
                                Color.Yellow,
                                p.whoAmI);
                        }
                        continue;
                    }

                    int nextRightSlice = WrapGlobalSlice(cluster.GlobalOriginSlice + cluster.SliceCount);
                    int nextLeftSlice = WrapGlobalSlice(cluster.GlobalOriginSlice - 1);

                    bool hitRightEdge = tileX > softMaxTileX
                        && canShiftEast
                        && (allowNewGen || IsStripAlreadyOnDisk(GetStripId(nextRightSlice)))
                        && minX < cluster.LocalStartX + edgeMargin + SliceWidth
                        && GetClusterContainingGlobalSlice(nextRightSlice, exclude: cluster) == null;

                    bool hitLeftEdge = tileX < softMinTileX
                        && canShiftWest
                        && (allowNewGen || IsStripAlreadyOnDisk(GetStripId(nextLeftSlice)))
                        && maxX > cluster.LocalEndX - edgeMargin - SliceWidth
                        && GetClusterContainingGlobalSlice(nextLeftSlice, exclude: cluster) == null;

                    if (!hitRightEdge && !hitLeftEdge)
                        continue;

                    int playerGlobalX = cluster.LocalToGlobalX(tileX);
                    float savedY = p.position.Y;
                    Vector2 savedVel = p.velocity;

                    if (EnsureClusterForPlayer(p, playerGlobalX, out WorldCluster newCluster, out bool allocated)
                        && allocated
                        && newCluster != null
                        && newCluster != cluster)
                    {
                        int newLocalX = Math.Clamp(newCluster.GlobalToLocalX(playerGlobalX), newCluster.LocalStartX + 40, newCluster.LocalEndX - 40);
                        Vector2 dest = new Vector2(newLocalX * 16f - p.width * 0.5f, savedY);
                        HandoffPlayerSilently(p, dest, savedVel);
                        SendLocalizedToPlayer(p.whoAmI, "Messages.RegionEntered", Color.LightSkyBlue, newCluster.Id + 1, MaxClusters);
                        return;
                    }

                    float fallbackX = (hitRightEdge ? softMaxTileX - 10 : softMinTileX + 10) * 16f;
                    Vector2 clampDest = new Vector2(fallbackX, p.position.Y);
                    p.Teleport(clampDest, TeleportationStyleID.RodOfDiscord);
                    NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, p.whoAmI, clampDest.X, clampDest.Y, TeleportationStyleID.RodOfDiscord);

                        if (TetherWarnCooldown[p.whoAmI] == 0)
                        {
                            TetherWarnCooldown[p.whoAmI] = 180;
                            ChatHelper.SendChatMessageToClient(
                                ModLocalization.Network("Messages.AllRegionsOccupied", MaxClusters),
                                Color.Orange,
                                p.whoAmI);
                        }
                }
            }
        }

        private static void CleanVoidDividerEntities()
        {
            int[] dividers = WorldCluster.GetDividerSlices(WindowSlices, WindowSlices == 42 && IsDenseLargeLayout);
            if (dividers.Length == 0)
                return;

            for (int d = 0; d < dividers.Length; d++)
            {
                float minPix = dividers[d] * SliceWidth * 16f;
                float maxPix = (dividers[d] + 1) * SliceWidth * 16f;

                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    NPC npc = Main.npc[i];
                    if (npc.active && !npc.townNPC && npc.Center.X >= minPix && npc.Center.X < maxPix)
                    {
                        npc.active = false;
                        NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, i);
                    }
                }

                for (int i = 0; i < Main.maxProjectiles; i++)
                {
                    Projectile proj = Main.projectile[i];
                    if (proj.active && proj.Center.X >= minPix && proj.Center.X < maxPix)
                    {
                        proj.active = false;
                        NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, i);
                    }
                }

                for (int i = 0; i < Main.maxPlayers; i++)
                {
                    Player p = Main.player[i];
                    if (p == null || !p.active || p.dead)
                        continue;

                    if (p.Center.X >= minPix && p.Center.X < maxPix)
                    {
                        WorldCluster nearest = GetClusterForLocalX((int)(p.Center.X / 16f));
                        if (nearest != null && nearest.Active)
                        {
                            int safeX = Math.Clamp((int)(p.Center.X / 16f), nearest.LocalStartX + 40, nearest.LocalEndX - 40);
                            float safeY = GetSafeHandoffPosY(safeX, p);
                            TeleportPlayerCleanly(p, new Vector2(safeX * 16f - p.width * 0.5f, safeY), TeleportationStyleID.RodOfDiscord);
                        }
                    }
                }
            }
        }

        private static float GetSafeHandoffPosY(int destTileX, Player player)
        {
            int x = Math.Clamp(destTileX, 10, WindowWidth - 12);
            int topTileY = Math.Clamp((int)(player.position.Y / 16f), 10, WindowHeight - 10);

            bool blocked = false;
            for (int dx = 0; dx <= 1 && !blocked; dx++)
            {
                for (int dy = 0; dy <= 2; dy++)
                {
                    Tile t = Main.tile[x + dx, topTileY + dy];
                    if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])
                    {
                        blocked = true;
                        break;
                    }
                }
            }

            if (!blocked)
                return player.position.Y;

            int safeFloorY = FindSafeTeleportY(x);
            return (safeFloorY - 3) * 16f;
        }

        private static void HandoffPlayerSilently(Player player, Vector2 destination, Vector2? preserveVelocity = null)
        {
            if (player == null || !player.active)
                return;

            Vector2 vel = preserveVelocity ?? player.velocity;
            if (Main.netMode == NetmodeID.Server)
                RemoteClient.CheckSection(player.whoAmI, destination);

            player.Teleport(destination, -1);
            player.velocity = vel;
            player.fallStart = (int)(destination.Y / 16f);
            ResetTetherWarnCooldown(player.whoAmI);

            if (Main.netMode == NetmodeID.Server)
            {
                NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, player.whoAmI, destination.X, destination.Y, -1);
            }
        }

        public static void TeleportPlayerCleanly(Player player, Vector2 destination, int style = TeleportationStyleID.RecallPotion)
        {
            if (player == null || !player.active)
                return;

            if (Main.netMode == NetmodeID.Server)
                RemoteClient.CheckSection(player.whoAmI, destination);

            player.Teleport(destination, style);
            player.velocity = Vector2.Zero;
            player.fallStart = (int)(destination.Y / 16f);
            ResetTetherWarnCooldown(player.whoAmI);

            if (Main.netMode == NetmodeID.Server)
            {
                NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, player.whoAmI, destination.X, destination.Y, style);
            }
        }

        private static void HandleServerCrossClusterWormhole(int callerWhoAmI, int targetWhoAmI)
        {
            if (!IsInfinityWorld || Main.netMode != NetmodeID.Server)
                return;

            if (callerWhoAmI < 0 || callerWhoAmI >= Main.maxPlayers || targetWhoAmI < 0 || targetWhoAmI >= Main.maxPlayers || callerWhoAmI == targetWhoAmI)
                return;

            Player caller = Main.player[callerWhoAmI];
            Player target = Main.player[targetWhoAmI];
            if (caller == null || !caller.active || caller.dead || target == null || !target.active || target.dead)
                return;

            if (caller.team <= 0 || caller.team != target.team)
            {
                SendLocalizedToPlayer(callerWhoAmI, "Messages.WormholeSameTeam", Color.Orange);
                return;
            }

            TeleportPlayerCleanly(caller, target.position, TeleportationStyleID.RecallPotion);
            BroadcastLocalized("Messages.WormholedTo", Color.LightSkyBlue, caller.name, target.name);
        }

        #region Packet Routing & Senders

        public static void HandlePacket(BinaryReader reader, int whoAmI)
        {
            PacketType packetType = (PacketType)reader.ReadByte();

            switch (packetType)
            {
                case PacketType.ShiftCluster:
                    if (Main.netMode == NetmodeID.MultiplayerClient)
                    {
                        int clusterId = reader.ReadByte();
                        int sliceDelta = reader.ReadSByte();
                        int newOrigin = reader.ReadInt32();
                        int globalSpawnX = reader.ReadInt32();
                        ApplyClientClusterShift(clusterId, sliceDelta, newOrigin, globalSpawnX);
                    }
                    break;

                case PacketType.SyncClusters:
                    if (Main.netMode == NetmodeID.MultiplayerClient)
                    {
                        // Save current cluster fog-of-war before overwriting cluster table
                        MapPersistenceSystem.SaveActiveClusterMap(GetClusterForPlayer(Main.LocalPlayer));
                        int globalSpawnX = reader.ReadInt32();
                        ReadClustersState(reader);
                        TownNpcRegistrySystem.ReadRegistry(reader);
                        GlobalPylonSystem.ReadRegistry(reader);
                        ApplyClientClustersSync(globalSpawnX);
                    }
                    break;

                case PacketType.SyncTownNpcs:
                    if (Main.netMode == NetmodeID.MultiplayerClient)
                    {
                        TownNpcRegistrySystem.ReadRegistry(reader);
                    }
                    break;

                case PacketType.SyncPylons:
                    if (Main.netMode == NetmodeID.MultiplayerClient)
                    {
                        GlobalPylonSystem.ReadRegistry(reader);
                        GlobalPylonSystem.RefreshVanillaPylons();
                    }
                    break;

                case PacketType.RequestGlobalPylonTeleport:
                    {
                        int globalTileX = reader.ReadInt32();
                        int tileY = reader.ReadInt32();

                        if (Main.netMode == NetmodeID.Server)
                        {
                            GlobalPylonSystem.ExecuteGlobalPylonTeleport(whoAmI, globalTileX, tileY);
                        }
                    }
                    break;

                case PacketType.SyncPlayerBed:
                    {
                        byte playerIndex = reader.ReadByte();
                        bool hasGlobalBed = reader.ReadBoolean();
                        int globalBedX = reader.ReadInt32();
                        int globalBedY = reader.ReadInt32();

                        if (Main.netMode == NetmodeID.Server)
                        {
                            InfinitySpawnPlayer.ApplyNetworkBedData(whoAmI, hasGlobalBed, globalBedX, globalBedY);
                            SendPlayerBedSync(whoAmI, hasGlobalBed, globalBedX, globalBedY, toWho: -1, fromWho: whoAmI);
                        }
                        else if (Main.netMode == NetmodeID.MultiplayerClient)
                        {
                            InfinitySpawnPlayer.ApplyNetworkBedData(playerIndex, hasGlobalBed, globalBedX, globalBedY);
                        }
                    }
                    break;

                case PacketType.RequestBedSpawn:
                    {
                        PlayerSpawnContext context = (PlayerSpawnContext)reader.ReadByte();
                        bool hasGlobalBed = reader.ReadBoolean();
                        int globalBedX = reader.ReadInt32();
                        int globalBedY = reader.ReadInt32();
                        if (Main.netMode == NetmodeID.Server)
                        {
                            InfinitySpawnPlayer.ApplyNetworkBedData(whoAmI, hasGlobalBed, globalBedX, globalBedY);
                            SendPlayerBedSync(whoAmI, hasGlobalBed, globalBedX, globalBedY, toWho: -1, fromWho: whoAmI);
                            InfinitySpawnPlayer.HandleServerBedSpawnRequest(whoAmI, context);
                        }
                    }
                    break;

                case PacketType.RequestCrossClusterWormhole:
                    {
                        byte targetWhoAmI = reader.ReadByte();
                        if (Main.netMode == NetmodeID.Server)
                        {
                            HandleServerCrossClusterWormhole(whoAmI, targetWhoAmI);
                        }
                    }
                    break;

                case PacketType.SyncReturnPortal:
                    {
                        byte playerIndex = reader.ReadByte();
                        bool hasPortal = reader.ReadBoolean();
                        int originGlobalX = reader.ReadInt32();
                        float originPosY = reader.ReadSingle();
                        bool triggerReturn = reader.ReadBoolean();

                        if (Main.netMode == NetmodeID.Server)
                        {
                            InfinitySpawnPlayer.ApplyNetworkReturnPortalData(whoAmI, hasPortal, originGlobalX, originPosY);
                            if (triggerReturn)
                                TravelItemsSystem.ExecuteServerReturnToOrigin(whoAmI);
                        }
                        else if (Main.netMode == NetmodeID.MultiplayerClient)
                        {
                            InfinitySpawnPlayer.ApplyNetworkReturnPortalData(playerIndex, hasPortal, originGlobalX, originPosY);
                        }
                    }
                    break;
                case PacketType.SyncStripMetadata:
                    if (Main.netMode == NetmodeID.MultiplayerClient)
                    {
                        StripMetadataSystem.ReadRegistry(reader);
                        StripMetadataSystem.SyncActiveDungeonCoordinates();
                        StripMetadataSystem.SyncActiveStripVisuals(allowFlash: true);
                    }
                    break;

                case PacketType.ConsumeWormholePotion:
                    if (Main.netMode == NetmodeID.MultiplayerClient && Main.LocalPlayer != null && Main.LocalPlayer.active)
                    {
                        Main.LocalPlayer.TakeUnityPotion();
                    }
                    break;
            }
        }

        private static void BroadcastShiftClusterPacket(int clusterId, int sliceDelta, int newOrigin, int globalSpawnX)
        {
            // Lean ~11-byte shift packet (NPC and Pylon registries sync independently only on change)
            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.ShiftCluster);
            packet.Write((byte)clusterId);
            packet.Write((sbyte)sliceDelta);
            packet.Write(newOrigin);
            packet.Write(globalSpawnX);
            packet.Send();
        }

        private static void BroadcastSyncClustersPacket()
        {
            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncClusters);
            packet.Write(GlobalSpawnX);
            WriteClustersState(packet);
            TownNpcRegistrySystem.WriteRegistry(packet);
            GlobalPylonSystem.WriteRegistry(packet);
            packet.Send();
        }

        internal static void SendConsumeWormholePotion(int toWho)
        {
            if (Main.netMode != NetmodeID.Server || toWho < 0 || toWho >= Main.maxPlayers)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.ConsumeWormholePotion);
            packet.Send(toWho);
        }

        internal static void BroadcastTownNpcRegistry()
        {
            if (Main.netMode != NetmodeID.Server)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncTownNpcs);
            TownNpcRegistrySystem.WriteRegistry(packet);
            packet.Send();
        }

        internal static void BroadcastPylonRegistry()
        {
            if (Main.netMode != NetmodeID.Server)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncPylons);
            GlobalPylonSystem.WriteRegistry(packet);
            packet.Send();
        }

        internal static void BroadcastStripMetadata()
        {
            if (Main.netMode != NetmodeID.Server)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncStripMetadata);
            StripMetadataSystem.WriteRegistry(packet);
            packet.Send();
        }

        internal static void SendGlobalPylonTeleportRequest(int globalTileX, int tileY)
        {
            if (Main.netMode != NetmodeID.MultiplayerClient)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.RequestGlobalPylonTeleport);
            packet.Write(globalTileX);
            packet.Write(tileY);
            packet.Send();
        }

        internal static void SendPlayerBedSync(int playerIndex, bool hasGlobalBed, int globalBedX, int globalBedY, int toWho, int fromWho)
        {
            if (Main.netMode == NetmodeID.SinglePlayer)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncPlayerBed);
            packet.Write((byte)playerIndex);
            packet.Write(hasGlobalBed);
            packet.Write(globalBedX);
            packet.Write(globalBedY);
            packet.Send(toWho, fromWho);
        }

        internal static void SendBedSpawnRequest(PlayerSpawnContext context, bool hasGlobalBed, int globalBedX, int globalBedY)
        {
            if (Main.netMode != NetmodeID.MultiplayerClient)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.RequestBedSpawn);
            packet.Write((byte)context);
            packet.Write(hasGlobalBed);
            packet.Write(globalBedX);
            packet.Write(globalBedY);
            packet.Send();
        }

        internal static void SendCrossClusterWormholeRequest(int targetWhoAmI)
        {
            if (Main.netMode != NetmodeID.MultiplayerClient)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.RequestCrossClusterWormhole);
            packet.Write((byte)targetWhoAmI);
            packet.Send();
        }

        internal static void SendReturnPortalSync(int playerIndex, bool hasPortal, int originGlobalX, float originPosY, bool triggerReturn, int toWho = -1, int fromWho = -1)
        {
            if (Main.netMode == NetmodeID.SinglePlayer)
                return;

            ModPacket packet = ModContent.GetInstance<infiniteworlds>().GetPacket();
            packet.Write((byte)PacketType.SyncReturnPortal);
            packet.Write((byte)playerIndex);
            packet.Write(hasPortal);
            packet.Write(originGlobalX);
            packet.Write(originPosY);
            packet.Write(triggerReturn);
            packet.Send(toWho, fromWho);
        }

        #endregion
    }
}
