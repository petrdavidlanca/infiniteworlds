using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace infiniteworlds
{
    public static class TravelItemsSystem
    {
        public static void Load()
        {
            On_Player.MagicConch += HookMagicConch;
            On_Player.DemonConch += HookDemonConch;
            On_Player.Shellphone_Spawn += HookShellphoneSpawn;
            On_Player.DoPotionOfReturnTeleportationAndSetTheComebackPoint += HookPotionOfReturnUse;
            On_Player.DoPotionOfReturnReturnToOriginalUsePosition += HookPotionOfReturnBack;
        }

        public static void Unload()
        {
            On_Player.MagicConch -= HookMagicConch;
            On_Player.DemonConch -= HookDemonConch;
            On_Player.Shellphone_Spawn -= HookShellphoneSpawn;
            On_Player.DoPotionOfReturnTeleportationAndSetTheComebackPoint -= HookPotionOfReturnUse;
            On_Player.DoPotionOfReturnReturnToOriginalUsePosition -= HookPotionOfReturnBack;
        }

        private static bool TryWarpPlayerToGlobalX(Player self, int targetGlobalX, int innerMargin, int style, string failLabelKey, int? explicitFloorY = null)
        {
            if (!InfinityWorldSystem.EnsureClusterForPlayer(self, targetGlobalX, out WorldCluster destCluster, out _, innerMargin: innerMargin))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(
                    self.whoAmI,
                    "Messages.AllRegionsOccupiedWarp",
                    Color.Orange,
                    InfinityWorldSystem.MaxClusters,
                    ModLocalization.Get(failLabelKey));
                return false;
            }

            int localX = Math.Clamp(destCluster.GlobalToLocalX(targetGlobalX), destCluster.LocalStartX + 40, destCluster.LocalEndX - 42);
            Vector2 dest = InfinityWorldSystem.GetSafeTeleportPosition(localX, self, explicitFloorY);
            InfinityWorldSystem.TeleportPlayerCleanly(self, dest, style);
            return true;
        }

        private static void HookMagicConch(On_Player.orig_MagicConch orig, Player self)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || self == null || !self.active || self.dead || Main.netMode == NetmodeID.MultiplayerClient)
            {
                orig(self);
                return;
            }

            int currentGlobalX = InfinityWorldSystem.LocalToGlobalX((int)(self.Center.X / 16f));
            int stripId = InfinityWorldSystem.GetStripId(currentGlobalX / InfinityWorldSystem.SliceWidth);
            int stripStartGlobalX = stripId * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth;
            int stripEndGlobalX = Math.Min(InfinityWorldSystem.TotalWorldWidth, (stripId + 1) * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth);
            int stripMidGlobalX = (stripStartGlobalX + stripEndGlobalX) / 2;

            bool goEastOcean = currentGlobalX < stripMidGlobalX;
            int targetGlobalX = goEastOcean
                ? stripEndGlobalX - 240
                : stripStartGlobalX + 240;

            if (TryWarpPlayerToGlobalX(self, targetGlobalX, innerMargin: 80, TeleportationStyleID.MagicConch, "Messages.TargetOcean"))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(
                    self.whoAmI,
                    "Messages.MagicConchWarp",
                    Color.Aquamarine,
                    stripId,
                    ModLocalization.Get(goEastOcean ? "Map.East" : "Map.West"),
                    $"{InfinityWorldSystem.ToDisplayX(targetGlobalX):N0}");
            }
        }

        private static void HookDemonConch(On_Player.orig_DemonConch orig, Player self)
        {
            // In Unified Mode vanilla's Main.maxTilesX/2 is safe; in Split Mode it can land inside a void divider or inactive cluster!
            if (!InfinityWorldSystem.IsInfinityWorld || !InfinityWorldSystem.IsSplitMode || self == null || !self.active || self.dead || Main.netMode == NetmodeID.MultiplayerClient)
            {
                orig(self);
                return;
            }

            WorldCluster cluster = InfinityWorldSystem.GetClusterForPlayer(self);
            if (cluster == null || !cluster.Active)
            {
                orig(self);
                return;
            }

            // Find a safe Underworld landing spot near the center of the player's current active cluster
            int centerX = cluster.LocalCenterX;
            int minY = Math.Clamp(Main.UnderworldLayer + 20, 100, InfinityWorldSystem.WindowHeight - 60);
            int maxY = InfinityWorldSystem.WindowHeight - 35;

            for (int dx = 0; dx <= 240; dx++)
            {
                int sign = (dx & 1) == 0 ? 1 : -1;
                int x = Math.Clamp(centerX + sign * (dx / 2), cluster.LocalStartX + 40, cluster.LocalEndX - 42);

                for (int y = minY; y < maxY; y++)
                {
                    Tile floorL = Main.tile[x, y];
                    Tile floorR = Main.tile[x + 1, y];
                    bool solidFloor = (floorL.HasTile && Main.tileSolid[floorL.TileType])
                        || (floorR.HasTile && Main.tileSolid[floorR.TileType]);
                    if (!solidFloor)
                        continue;

                    bool clear = true;
                    for (int dy = 1; dy <= 3; dy++)
                    {
                        Tile tL = Main.tile[x, y - dy];
                        Tile tR = Main.tile[x + 1, y - dy];
                        if ((tL.HasTile && Main.tileSolid[tL.TileType])
                            || (tR.HasTile && Main.tileSolid[tR.TileType])
                            || tL.LiquidAmount > 0
                            || tR.LiquidAmount > 0)
                        {
                            clear = false;
                            break;
                        }
                    }

                    if (clear)
                    {
                        Vector2 dest = InfinityWorldSystem.GetSafeTeleportPosition(x, self, explicitFloorY: y);
                        InfinityWorldSystem.TeleportPlayerCleanly(self, dest, TeleportationStyleID.DemonConch);
                        return;
                    }
                }
            }

            Vector2 fallback = InfinityWorldSystem.GetSafeTeleportPosition(centerX, self, explicitFloorY: Math.Clamp(Main.UnderworldLayer + 80, 100, InfinityWorldSystem.WindowHeight - 50));
            InfinityWorldSystem.TeleportPlayerCleanly(self, fallback, TeleportationStyleID.DemonConch);
        }

        private static void HookShellphoneSpawn(On_Player.orig_Shellphone_Spawn orig, Player self)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || self == null || !self.active || self.dead || Main.netMode == NetmodeID.MultiplayerClient)
            {
                orig(self);
                return;
            }

            int targetGlobalX = InfinityWorldSystem.GlobalSpawnX;
            int? spawnFloorY = Main.spawnTileY >= 50 && Main.spawnTileY <= InfinityWorldSystem.WindowHeight - 50
                ? Main.spawnTileY
                : null;

            if (!InfinityWorldSystem.EnsureClusterForPlayer(self, targetGlobalX, out WorldCluster destCluster, out _, innerMargin: 120))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(
                    self.whoAmI,
                    "Messages.AllRegionsOccupiedWarp",
                    Color.Orange,
                    InfinityWorldSystem.MaxClusters,
                    ModLocalization.Get("Messages.TargetWorldSpawn"));
                return;
            }

            int localX = Math.Clamp(destCluster.GlobalToLocalX(targetGlobalX), destCluster.LocalStartX + 40, destCluster.LocalEndX - 42);
            // Verify Main.spawnTileY isn't buried inside solid blocks; otherwise fall back to surface scan
            int? verifiedY = spawnFloorY;
            if (verifiedY.HasValue)
            {
                int sy = verifiedY.Value;
                if ((Main.tile[localX, sy - 1].HasTile && Main.tileSolid[Main.tile[localX, sy - 1].TileType])
                    || (Main.tile[localX, sy - 2].HasTile && Main.tileSolid[Main.tile[localX, sy - 2].TileType]))
                {
                    verifiedY = null;
                }
            }

            Vector2 dest = InfinityWorldSystem.GetSafeTeleportPosition(localX, self, verifiedY);
            InfinityWorldSystem.TeleportPlayerCleanly(self, dest, TeleportationStyleID.ShellphoneSpawn);
        }

        private static void HookPotionOfReturnUse(On_Player.orig_DoPotionOfReturnTeleportationAndSetTheComebackPoint orig, Player self)
        {
            if (InfinityWorldSystem.IsInfinityWorld && self != null && self.active && !self.dead && self.whoAmI == Main.myPlayer)
            {
                var sp = self.GetModPlayer<InfinitySpawnPlayer>();
                sp.HasReturnPortal = true;
                sp.ReturnOriginGlobalX = Math.Clamp(
                    InfinityWorldSystem.LocalToGlobalX((int)(self.Center.X / 16f)),
                    50,
                    InfinityWorldSystem.TotalWorldWidth - 50);
                sp.ReturnOriginPosY = self.position.Y;

                if (Main.netMode == NetmodeID.MultiplayerClient)
                {
                    InfinityWorldSystem.SendReturnPortalSync(
                        self.whoAmI,
                        hasPortal: true,
                        sp.ReturnOriginGlobalX,
                        sp.ReturnOriginPosY,
                        triggerReturn: false);
                }
            }

            orig(self);
        }

        private static void HookPotionOfReturnBack(On_Player.orig_DoPotionOfReturnReturnToOriginalUsePosition orig, Player self)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || self == null || !self.active || self.dead || self.whoAmI != Main.myPlayer)
            {
                orig(self);
                return;
            }

            var sp = self.GetModPlayer<InfinitySpawnPlayer>();
            if (!sp.HasReturnPortal)
            {
                orig(self);
                return;
            }

            // If the return origin is already inside our current cluster, let vanilla handle it seamlessly
            WorldCluster current = InfinityWorldSystem.GetClusterForPlayer(self);
            if (current != null && current.ContainsGlobalX(sp.ReturnOriginGlobalX, margin: 60))
            {
                int localX = current.GlobalToLocalX(sp.ReturnOriginGlobalX);
                // Vanilla expects PotionOfReturnOriginalUsePosition to be player.Bottom (it subtracts width/2 and height)
                self.PotionOfReturnOriginalUsePosition = new Vector2(localX * 16f + self.width * 0.5f, sp.ReturnOriginPosY + self.height);
                sp.HasReturnPortal = false;
                if (Main.netMode == NetmodeID.MultiplayerClient)
                    InfinityWorldSystem.SendReturnPortalSync(self.whoAmI, hasPortal: false, -1, 0f, triggerReturn: false);
                orig(self);
                return;
            }

            // Distant return strip: allocate/reload cluster and warp straight back!
            if (Main.netMode == NetmodeID.SinglePlayer)
            {
                InfinityWorldSystem.EnsureGlobalXCentered(sp.ReturnOriginGlobalX);
                int localX = Math.Clamp(InfinityWorldSystem.GlobalToLocalX(sp.ReturnOriginGlobalX), 50, InfinityWorldSystem.WindowWidth - 52);
                float safeY = Math.Clamp(sp.ReturnOriginPosY, 160f, (InfinityWorldSystem.WindowHeight - 40) * 16f);
                Vector2 dest = new Vector2(localX * 16f - self.width * 0.5f, safeY);
                self.PotionOfReturnOriginalUsePosition = null;
                self.PotionOfReturnHomePosition = null;
                sp.HasReturnPortal = false;
                InfinityWorldSystem.TeleportPlayerCleanly(self, dest, TeleportationStyleID.PotionOfReturn);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient)
            {
                // Keep portal active until server confirms; server clears & syncs back on success
                InfinityWorldSystem.SendReturnPortalSync(
                    self.whoAmI,
                    hasPortal: true,
                    sp.ReturnOriginGlobalX,
                    sp.ReturnOriginPosY,
                    triggerReturn: true);
            }
        }

        public static void ExecuteServerReturnToOrigin(int whoAmI)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Main.netMode != NetmodeID.Server)
                return;

            if (whoAmI < 0 || whoAmI >= Main.maxPlayers)
                return;

            Player player = Main.player[whoAmI];
            if (player == null || !player.active || player.dead)
                return;

            var sp = player.GetModPlayer<InfinitySpawnPlayer>();
            if (!sp.HasReturnPortal)
                return;

            int targetGlobalX = sp.ReturnOriginGlobalX;
            float targetY = sp.ReturnOriginPosY;

            if (!InfinityWorldSystem.EnsureClusterForPlayer(player, targetGlobalX, out WorldCluster destCluster, out _, innerMargin: 100))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(
                    whoAmI,
                    "Messages.AllRegionsOccupiedReturn",
                    Color.Orange,
                    InfinityWorldSystem.MaxClusters);
                return;
            }

            sp.HasReturnPortal = false;
            InfinityWorldSystem.SendReturnPortalSync(whoAmI, hasPortal: false, -1, 0f, triggerReturn: false, toWho: whoAmI);

            int localX = Math.Clamp(destCluster.GlobalToLocalX(targetGlobalX), destCluster.LocalStartX + 40, destCluster.LocalEndX - 42);
            Vector2 dest = new Vector2(localX * 16f - player.width * 0.5f, Math.Clamp(targetY, 160f, (InfinityWorldSystem.WindowHeight - 40) * 16f));

            player.PotionOfReturnOriginalUsePosition = null;
            player.PotionOfReturnHomePosition = null;
            InfinityWorldSystem.TeleportPlayerCleanly(player, dest, TeleportationStyleID.PotionOfReturn);
        }
    }
}
