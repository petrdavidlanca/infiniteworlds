using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    public static class GlobalPylonSystem
    {
        public sealed class GlobalPylonRecord
        {
            public TeleportPylonType PylonType;
            public string ModPylonFullName = string.Empty;
            public string CustomLabel = string.Empty;
            public string SignLabel = string.Empty;
            public int GlobalTileX;
            public int TileY;
        }

        private sealed class GlobalPylonTeleportContext
        {
            public int PlayerIndex;
            public TeleportPylonInfo OriginPylon;
            public bool Succeeded;
            public string ErrorMessage = string.Empty;
        }

        private static readonly Dictionary<(int GlobalX, int TileY), GlobalPylonRecord> PylonRegistry = new();
        private static readonly HashSet<(int GlobalX, int TileY)> ActiveInWindowKeysScratch = new();
        private static readonly List<(int GlobalX, int TileY)> StaleKeysScratch = new();

        private static readonly MethodInfo DoesPylonAcceptTeleportationMethod = typeof(TeleportPylonsSystem).GetMethod(
            "DoesPylonAcceptTeleportation",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo DoesPylonHaveEnoughNPCsMethod = typeof(TeleportPylonsSystem).GetMethod(
            "DoesPylonHaveEnoughNPCsAroundIt",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo HowManyNPCsDoesPylonNeedMethod = typeof(TeleportPylonsSystem).GetMethod(
            "HowManyNPCsDoesPylonNeed",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool _isRestoringPylonTe;
        private static int _bypassOriginPylonCheckForPlayer = -1;
        private static GlobalPylonTeleportContext _activeGlobalPylonContext;
        private static bool _loggedMissingValidationMethod;

        public static IReadOnlyCollection<GlobalPylonRecord> RegisteredPylons => PylonRegistry.Values;

        private static (int GlobalX, int TileY) NormalizeKey(int globalX, int tileY)
        {
            return (
                Math.Clamp(globalX, 10, InfinityWorldSystem.TotalWorldWidth - 10),
                Math.Clamp(tileY, 10, InfinityWorldSystem.WindowHeight - 10));
        }

        public static void Load()
        {
            On_TETeleportationPylon.Place += HookVanillaPylonPlace;
            On_TETeleportationPylon.Kill += HookVanillaPylonKill;
            On_TeleportPylonsSystem.IsPlayerNearAPylon += HookIsPlayerNearAPylon;
            On_TeleportPylonsSystem.HandleTeleportRequest += HookHandleTeleportRequest;
        }

        public static void Unload()
        {
            On_TETeleportationPylon.Place -= HookVanillaPylonPlace;
            On_TETeleportationPylon.Kill -= HookVanillaPylonKill;
            On_TeleportPylonsSystem.IsPlayerNearAPylon -= HookIsPlayerNearAPylon;
            On_TeleportPylonsSystem.HandleTeleportRequest -= HookHandleTeleportRequest;
            Clear();
        }

        public static void Clear()
        {
            PylonRegistry.Clear();
            ActiveInWindowKeysScratch.Clear();
            StaleKeysScratch.Clear();
            _isRestoringPylonTe = false;
            _bypassOriginPylonCheckForPlayer = -1;
            _activeGlobalPylonContext = null;
            _loggedMissingValidationMethod = false;
        }

        public static void RefreshVanillaPylons()
        {
            Main.PylonSystem?.RequestImmediateUpdate();
        }

        #region Placement, Breaking & Slice Serialization Tracking

        private static int HookVanillaPylonPlace(On_TETeleportationPylon.orig_Place orig, int x, int y)
        {
            int id = orig(x, y);

            if (id >= 0
                && InfinityWorldSystem.IsInfinityWorld
                && !InfinityWorldSystem.IsGeneratingStrip
                && !_isRestoringPylonTe
                && Main.netMode != NetmodeID.MultiplayerClient)
            {
                if (TileEntity.ByID.TryGetValue(id, out TileEntity te)
                    && TryExtractPylonInfoFromEntity(te, out TeleportPylonType pylonType, out string modFullName))
                {
                    int globalX = InfinityWorldSystem.LocalToGlobalX(x);
                    if (RegisterOrUpdatePylon(pylonType, modFullName, globalX, y) && Main.netMode == NetmodeID.Server)
                    {
                        BroadcastRegistry();
                    }
                }
            }

            return id;
        }

        private static void HookVanillaPylonKill(On_TETeleportationPylon.orig_Kill orig, int x, int y)
        {
            if (InfinityWorldSystem.IsInfinityWorld
                && !InfinityWorldSystem.IsGeneratingStrip
                && !_isRestoringPylonTe
                && Main.netMode != NetmodeID.MultiplayerClient)
            {
                var key = NormalizeKey(InfinityWorldSystem.LocalToGlobalX(x), y);
                if (PylonRegistry.Remove(key) && Main.netMode == NetmodeID.Server)
                {
                    BroadcastRegistry();
                }
            }

            orig(x, y);
        }

        private static bool RegisterOrUpdatePylon(TeleportPylonType pylonType, string modPylonFullName, int globalX, int tileY)
        {
            var key = NormalizeKey(globalX, tileY);
            string modName = modPylonFullName ?? string.Empty;

            if (PylonRegistry.TryGetValue(key, out GlobalPylonRecord existing))
            {
                if (existing.PylonType == pylonType && existing.ModPylonFullName == modName)
                    return false;

                existing.PylonType = pylonType;
                existing.ModPylonFullName = modName;
                return true;
            }

            PylonRegistry[key] = new GlobalPylonRecord
            {
                PylonType = pylonType,
                ModPylonFullName = modName,
                GlobalTileX = key.GlobalX,
                TileY = key.TileY
            };
            return true;
        }

        public static bool CaptureActivePylonsIntoRegistry()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            bool changed = false;
            ActiveInWindowKeysScratch.Clear();

            lock (TileEntity.EntityCreationLock)
            {
                foreach (TileEntity te in TileEntity.ByID.Values)
                {
                    if (!TryExtractPylonInfoFromEntity(te, out TeleportPylonType pylonType, out string modFullName))
                        continue;

                    WorldCluster owner = InfinityWorldSystem.GetClusterForLocalX(te.Position.X);
                    if (owner == null || !owner.ContainsLocalX(te.Position.X))
                        continue;

                    var key = NormalizeKey(owner.LocalToGlobalX(te.Position.X), te.Position.Y);
                    ActiveInWindowKeysScratch.Add(key);

                    if (RegisterOrUpdatePylon(pylonType, modFullName, key.GlobalX, key.TileY))
                        changed = true;

                    if (PylonRegistry.TryGetValue(key, out GlobalPylonRecord rec))
                    {
                        string signText = FindAdjacentSignLabel(te.Position.X, te.Position.Y);
                        if (rec.SignLabel != signText)
                        {
                            rec.SignLabel = signText;
                            changed = true;
                        }
                    }
                }
            }

            // Prune any pylon currently inside an active cluster whose tile was destroyed
            StaleKeysScratch.Clear();
            foreach (var kvp in PylonRegistry)
            {
                WorldCluster cluster = InfinityWorldSystem.GetClusterForGlobalX(kvp.Key.GlobalX, margin: 10);
                if (cluster == null)
                    continue;

                if (ActiveInWindowKeysScratch.Contains(kvp.Key))
                    continue;

                int localX = cluster.GlobalToLocalX(kvp.Key.GlobalX);
                if (!IsValidPylonTileAt(localX, kvp.Key.TileY, kvp.Value))
                {
                    StaleKeysScratch.Add(kvp.Key);
                }
            }

            for (int i = 0; i < StaleKeysScratch.Count; i++)
            {
                PylonRegistry.Remove(StaleKeysScratch[i]);
                changed = true;
            }
            StaleKeysScratch.Clear();
            ActiveInWindowKeysScratch.Clear();

            return changed;
        }

        internal static void CapturePylonsInSlice(int startX, int sliceWidth, List<InfinityWorldSystem.SerializedPylon> dest)
        {
            dest.Clear();
            lock (TileEntity.EntityCreationLock)
            {
                foreach (TileEntity te in TileEntity.ByID.Values)
                {
                    if (te.Position.X < startX || te.Position.X >= startX + sliceWidth)
                        continue;

                    if (!TryExtractPylonInfoFromEntity(te, out TeleportPylonType pylonType, out string modFullName))
                        continue;

                    dest.Add(new InfinityWorldSystem.SerializedPylon(
                        te.Position.X - startX,
                        te.Position.Y,
                        (byte)pylonType,
                        modFullName));

                    if (InfinityWorldSystem.IsInfinityWorld && Main.netMode != NetmodeID.MultiplayerClient)
                    {
                        RegisterOrUpdatePylon(pylonType, modFullName, InfinityWorldSystem.LocalToGlobalX(te.Position.X), te.Position.Y);
                    }
                }
            }
        }

        internal static void RestorePylonsForLoadedSlice(int globalSlice, int startX, List<InfinityWorldSystem.SerializedPylon> savedPylons)
        {
            _isRestoringPylonTe = true;
            try
            {
                foreach (var sp in savedPylons)
                {
                    int localX = startX + sp.RelX;
                    int tileY = sp.Y;
                    TeleportPylonType resolvedType = ResolvePylonType((TeleportPylonType)sp.PylonType, sp.ModPylonFullName, out ModPylon modPylon);

                    if (TryRestorePylonTileEntity(localX, tileY, modPylon))
                    {
                        if (InfinityWorldSystem.IsInfinityWorld && Main.netMode != NetmodeID.MultiplayerClient)
                        {
                            RegisterOrUpdatePylon(resolvedType, sp.ModPylonFullName, globalSlice * InfinityWorldSystem.SliceWidth + sp.RelX, tileY);
                        }
                    }
                }

                int sliceMinGlobalX = globalSlice * InfinityWorldSystem.SliceWidth;
                int sliceMaxGlobalX = sliceMinGlobalX + InfinityWorldSystem.SliceWidth;
                RestoreOrPrunePylonsInRange(sliceMinGlobalX, sliceMaxGlobalX, startX - sliceMinGlobalX);
            }
            finally
            {
                _isRestoringPylonTe = false;
            }
        }

        public static void RestoreMissingPylonsInActiveClusters()
        {
            for (int i = 0; i < InfinityWorldSystem.Clusters.Length; i++)
            {
                WorldCluster c = InfinityWorldSystem.Clusters[i];
                if (c.Active)
                    RestoreMissingPylonsInCluster(c);
            }
        }

        public static void RestoreMissingPylonsInCluster(WorldCluster cluster)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Main.netMode == NetmodeID.MultiplayerClient || cluster == null || !cluster.Active)
                return;

            _isRestoringPylonTe = true;
            try
            {
                RestoreOrPrunePylonsInCluster(cluster);
            }
            finally
            {
                _isRestoringPylonTe = false;
            }
        }

        private static void RestoreOrPrunePylonsInRange(int minGlobalX, int maxGlobalX, int globalToLocalOffset)
        {
            if (PylonRegistry.Count == 0)
                return;

            StaleKeysScratch.Clear();
            foreach (var kvp in PylonRegistry)
            {
                int gx = kvp.Key.GlobalX;
                if (gx < minGlobalX || gx >= maxGlobalX)
                    continue;

                RestoreOrMarkStalePylon(kvp.Key, kvp.Value, gx + globalToLocalOffset);
            }

            FlushStalePylonKeys();
        }

        private static void RestoreOrPrunePylonsInCluster(WorldCluster cluster)
        {
            if (PylonRegistry.Count == 0)
                return;

            StaleKeysScratch.Clear();
            foreach (var kvp in PylonRegistry)
            {
                int gx = kvp.Key.GlobalX;
                if (!cluster.ContainsGlobalX(gx, margin: 10))
                    continue;

                RestoreOrMarkStalePylon(kvp.Key, kvp.Value, cluster.GlobalToLocalX(gx));
            }

            FlushStalePylonKeys();
        }

        private static void RestoreOrMarkStalePylon((int GlobalX, int TileY) key, GlobalPylonRecord record, int localX)
        {
            int tileY = key.TileY;
            ResolvePylonType(record.PylonType, record.ModPylonFullName, out ModPylon modPylon);
            if (IsValidPylonTileAt(localX, tileY, record))
                TryRestorePylonTileEntity(localX, tileY, modPylon);
            else
                StaleKeysScratch.Add(key);
        }

        private static void FlushStalePylonKeys()
        {
            for (int i = 0; i < StaleKeysScratch.Count; i++)
                PylonRegistry.Remove(StaleKeysScratch[i]);
            StaleKeysScratch.Clear();
        }

        private static bool TryRestorePylonTileEntity(int localX, int tileY, ModPylon modPylon)
        {
            if (localX < 5 || localX >= InfinityWorldSystem.WindowWidth - 5 || tileY < 5 || tileY >= InfinityWorldSystem.WindowHeight - 5)
                return false;

            Tile tile = Main.tile[localX, tileY];
            if (!tile.HasTile)
                return false;

            var pos = new Point16(localX, tileY);
            lock (TileEntity.EntityCreationLock)
            {
                if (TileEntity.ByPosition.TryGetValue(pos, out TileEntity existing) && existing is IPylonTileEntity)
                    return true;
            }

            if (tile.TileType == TileID.TeleportationPylon)
            {
                return TETeleportationPylon.Place(localX, tileY) >= 0;
            }

            if (modPylon != null && tile.TileType == modPylon.Type)
            {
                if (ModContent.GetInstance<TEModdedPylon>() is TEModdedPylon moddedTe)
                    return moddedTe.Place(localX, tileY) >= 0;
            }

            return false;
        }

        private static bool TryExtractPylonInfoFromEntity(TileEntity te, out TeleportPylonType pylonType, out string modFullName)
        {
            pylonType = TeleportPylonType.SurfacePurity;
            modFullName = string.Empty;

            if (te is TETeleportationPylon vanillaPylon)
            {
                return vanillaPylon.TryGetPylonType(out pylonType);
            }

            if (te is TEModdedPylon moddedPylon && moddedPylon.TryGetModPylon(out ModPylon modPylon) && modPylon != null)
            {
                pylonType = modPylon.PylonType;
                modFullName = modPylon.FullName;
                return true;
            }

            return false;
        }

        private static bool IsValidPylonTileAt(int localX, int tileY, GlobalPylonRecord rec)
        {
            if (localX < 5 || localX >= InfinityWorldSystem.WindowWidth - 5 || tileY < 5 || tileY >= InfinityWorldSystem.WindowHeight - 5)
                return false;

            Tile tile = Main.tile[localX, tileY];
            if (!tile.HasTile)
                return false;

            if (string.IsNullOrEmpty(rec.ModPylonFullName))
                return tile.TileType == TileID.TeleportationPylon;

            return ModContent.TryFind<ModPylon>(rec.ModPylonFullName, out ModPylon modPylon) && tile.TileType == modPylon.Type;
        }

        private static TeleportPylonType ResolvePylonType(TeleportPylonType savedType, string modFullName, out ModPylon modPylon)
        {
            modPylon = null;
            if (!string.IsNullOrEmpty(modFullName) && ModContent.TryFind(modFullName, out modPylon))
                return modPylon.PylonType;

            return savedType;
        }

        #endregion

        #region TeleportPylonsSystem Hooks & Cross-Cluster Teleportation

        private static bool HookIsPlayerNearAPylon(On_TeleportPylonsSystem.orig_IsPlayerNearAPylon orig, Player player)
        {
            if (player != null && _bypassOriginPylonCheckForPlayer == player.whoAmI)
                return true;

            if (orig(player))
                return true;

            if (!InfinityWorldSystem.IsInfinityWorld || player == null || !player.active)
                return false;

            WorldCluster playerCluster = InfinityWorldSystem.GetClusterForPlayer(player);
            if (playerCluster == null || !playerCluster.Active)
                return false;

            foreach (GlobalPylonRecord rec in PylonRegistry.Values)
            {
                if (!playerCluster.ContainsGlobalX(rec.GlobalTileX))
                    continue;

                int localX = playerCluster.GlobalToLocalX(rec.GlobalTileX);
                if (player.InInteractionRange(localX, rec.TileY, TileReachCheckSettings.Pylons))
                    return true;
            }

            return false;
        }

        private static void HookHandleTeleportRequest(
            On_TeleportPylonsSystem.orig_HandleTeleportRequest orig,
            TeleportPylonsSystem self,
            TeleportPylonInfo info,
            int playerIndex)
        {
            if (!InfinityWorldSystem.IsInfinityWorld
                || _activeGlobalPylonContext == null
                || _activeGlobalPylonContext.PlayerIndex != playerIndex)
            {
                orig(self, info, playerIndex);
                return;
            }

            GlobalPylonTeleportContext ctx = _activeGlobalPylonContext;
            Player player = Main.player[playerIndex];
            if (player == null || !player.active || player.dead)
            {
                ctx.ErrorMessage = ModLocalization.Get("Messages.PylonDeadError");
                return;
            }

            bool destValid = ValidateSinglePylon(self, info, player, checkDanger: true, out string failReason);
            bool originValid = true;
            string errorKey = failReason;

            PylonLoader.PostValidTeleportCheck(info, ctx.OriginPylon, ref destValid, ref originValid, ref errorKey);

            if (!destValid || !originValid)
            {
                ctx.ErrorMessage = ResolveErrorText(errorKey, ModLocalization.Get("Messages.PylonUnavailable"));
                return;
            }

            Vector2 destPos = new Vector2(info.PositionInTiles.X + 1.5f, info.PositionInTiles.Y + 4f) * 16f
                - new Vector2(player.width * 0.5f, player.height);

            ModPylon destModPylon = PylonLoader.GetModPylon(info.TypeOfPylon);
            destModPylon?.ModifyTeleportationPosition(info, ref destPos);

            // Teleport ONLY the requesting player into their destination cluster (other clusters remain undisturbed!)
            InfinityWorldSystem.TeleportPlayerCleanly(player, destPos, TeleportationStyleID.TeleportationPylon);
            ctx.Succeeded = true;
        }

        public static void RequestTeleportToGlobalPylon(GlobalPylonRecord record)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || record == null || Main.LocalPlayer == null || !Main.LocalPlayer.active || Main.LocalPlayer.dead)
                return;

            if (!TeleportPylonsSystem.IsPlayerNearAPylon(Main.LocalPlayer))
            {
                Main.NewText(Language.GetTextValue("Net.CannotTeleportToPylonBecausePlayerIsNotNearAPylon"), new Color(255, 240, 20));
                return;
            }

            if (Main.netMode == NetmodeID.MultiplayerClient)
            {
                InfinityWorldSystem.SendGlobalPylonTeleportRequest(record.GlobalTileX, record.TileY);
            }
            else
            {
                ExecuteGlobalPylonTeleport(Main.myPlayer, record.GlobalTileX, record.TileY);
            }
        }

        public static void ExecuteGlobalPylonTeleport(int playerIndex, int globalTileX, int tileY)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Main.netMode == NetmodeID.MultiplayerClient)
                return;

            if (playerIndex < 0 || playerIndex >= Main.maxPlayers)
                return;

            Player player = Main.player[playerIndex];
            if (player == null || !player.active || player.dead)
                return;

            var key = NormalizeKey(globalTileX, tileY);
            if (!PylonRegistry.TryGetValue(key, out GlobalPylonRecord targetRecord))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(playerIndex, "Messages.PylonNotFound", new Color(255, 240, 20));
                return;
            }

            // Step 1: Validate that the player is currently standing near a valid origin Pylon BEFORE allocating/shifting clusters
            Main.PylonSystem.RequestImmediateUpdate();
            if (!TryFindValidOriginPylon(player, out TeleportPylonInfo originPylon, out string originError))
            {
                InfinityWorldSystem.SendMessageToPlayer(playerIndex, originError, new Color(255, 240, 20));
                return;
            }

            bool wasSplitMode = InfinityWorldSystem.IsSplitMode;
            WorldCluster previousCluster = InfinityWorldSystem.GetClusterForPlayer(player);
            int previousOriginSlice = previousCluster?.GlobalOriginSlice ?? 0;
            int playerOrigGlobalX = InfinityWorldSystem.LocalToGlobalX((int)(player.Center.X / 16f));
            float playerOrigPosY = player.position.Y;

            // Step 2: Allocate or reuse a cluster for this player at the destination Pylon without disturbing other players!
            if (!InfinityWorldSystem.EnsureClusterForPlayer(player, targetRecord.GlobalTileX, out WorldCluster destCluster, out bool allocatedOrReloaded, innerMargin: 160))
            {
                InfinityWorldSystem.SendLocalizedToPlayer(
                    playerIndex,
                    "Messages.AllRegionsOccupiedPylon",
                    Color.Orange,
                    InfinityWorldSystem.MaxClusters);
                return;
            }

            int destLocalX = destCluster.GlobalToLocalX(targetRecord.GlobalTileX);
            if (!destCluster.ContainsLocalX(destLocalX, margin: 5) || !IsValidPylonTileAt(destLocalX, targetRecord.TileY, targetRecord))
            {
                PylonRegistry.Remove(key);
                if (Main.netMode == NetmodeID.Server)
                    BroadcastRegistry();

                RevertFailedPylonAllocation(player, wasSplitMode, playerOrigGlobalX, playerOrigPosY, previousCluster, previousOriginSlice, destCluster, allocatedOrReloaded);
                InfinityWorldSystem.SendLocalizedToPlayer(playerIndex, "Messages.PylonRemoved", Color.OrangeRed);
                return;
            }

            // Ensure destination town NPCs & Pylon TileEntity are active before running vanilla validation
            TownNpcRegistrySystem.SpawnRegisteredTownNpcsInCluster(destCluster);
            RestoreMissingPylonsInCluster(destCluster);
            Main.PylonSystem.RequestImmediateUpdate();

            var destInfo = new TeleportPylonInfo
            {
                PositionInTiles = new Point16(destLocalX, targetRecord.TileY),
                TypeOfPylon = targetRecord.PylonType
            };

            var ctx = new GlobalPylonTeleportContext
            {
                PlayerIndex = playerIndex,
                OriginPylon = originPylon
            };

            _activeGlobalPylonContext = ctx;
            _bypassOriginPylonCheckForPlayer = playerIndex;
            try
            {
                Main.PylonSystem.HandleTeleportRequest(destInfo, playerIndex);
            }
            finally
            {
                _bypassOriginPylonCheckForPlayer = -1;
                _activeGlobalPylonContext = null;
            }

            if (ctx.Succeeded)
            {
                string pylonName = GetPylonDisplayName(targetRecord);
                int stripId = InfinityWorldSystem.GetStripId(targetRecord.GlobalTileX / InfinityWorldSystem.SliceWidth);
                string regionSuffix = InfinityWorldSystem.IsSplitMode ? $" [Region #{destCluster.Id + 1}]" : string.Empty;

                InfinityWorldSystem.SendLocalizedToPlayer(
                    playerIndex,
                    "Messages.PylonTeleported",
                    Color.LightSkyBlue,
                    pylonName,
                    $"{InfinityWorldSystem.ToDisplayX(targetRecord.GlobalTileX):N0}",
                    stripId,
                    regionSuffix);
            }
            else
            {
                RevertFailedPylonAllocation(player, wasSplitMode, playerOrigGlobalX, playerOrigPosY, previousCluster, previousOriginSlice, destCluster, allocatedOrReloaded);
                InfinityWorldSystem.SendMessageToPlayer(playerIndex, ctx.ErrorMessage, new Color(255, 240, 20));
            }
        }

        private static void RevertFailedPylonAllocation(
            Player player,
            bool wasSplitMode,
            int playerOrigGlobalX,
            float playerOrigPosY,
            WorldCluster previousCluster,
            int previousOriginSlice,
            WorldCluster destCluster,
            bool allocatedOrReloaded)
        {
            if (!allocatedOrReloaded)
                return;

            // If EnsureClusterForPlayer transitioned Unified -> Split Mode, deactivate Slot 1 AND return movingPlayer safely into Slot 0
            if (!wasSplitMode && InfinityWorldSystem.IsSplitMode)
            {
                if (destCluster != null)
                    InfinityWorldSystem.DeactivateEmptyCluster(destCluster);

                WorldCluster home = InfinityWorldSystem.Clusters.Length > 0 && InfinityWorldSystem.Clusters[0].Active
                    ? InfinityWorldSystem.Clusters[0]
                    : InfinityWorldSystem.GetPrimaryActiveCluster();
                if (home != null && player != null && player.active)
                {
                    int localX = Math.Clamp(home.GlobalToLocalX(playerOrigGlobalX), home.LocalStartX + 40, home.LocalEndX - 42);
                    Vector2 safePos = new Vector2(localX * 16f - player.width * 0.5f, playerOrigPosY);
                    InfinityWorldSystem.TeleportPlayerCleanly(player, safePos, -1);
                }
                return;
            }

            if (destCluster == previousCluster && previousCluster != null)
            {
                InfinityWorldSystem.ReloadClusterToOrigin(previousCluster, previousOriginSlice);
            }
            else if (destCluster != null && destCluster != previousCluster && InfinityWorldSystem.IsSplitMode)
            {
                InfinityWorldSystem.DeactivateEmptyCluster(destCluster);
            }
        }

        private static bool TryFindValidOriginPylon(Player player, out TeleportPylonInfo originPylon, out string errorMessage)
        {
            originPylon = default;
            errorMessage = Language.GetTextValue("Net.CannotTeleportToPylonBecausePlayerIsNotNearAPylon");

            bool foundNearby = false;
            string lastFailReason = errorMessage;

            foreach (TeleportPylonInfo pylon in Main.PylonSystem.Pylons)
            {
                if (!player.InInteractionRange(pylon.PositionInTiles.X, pylon.PositionInTiles.Y, TileReachCheckSettings.Pylons))
                    continue;

                foundNearby = true;
                if (ValidateSinglePylon(Main.PylonSystem, pylon, player, checkDanger: false, out string reason))
                {
                    originPylon = pylon;
                    errorMessage = string.Empty;
                    return true;
                }

                lastFailReason = ResolveErrorText(reason, ModLocalization.Get("Messages.PylonNearbyUnavailable"));
            }

            if (foundNearby)
                errorMessage = lastFailReason;

            return false;
        }

        private static bool ValidateSinglePylon(TeleportPylonsSystem system, TeleportPylonInfo info, Player player, bool checkDanger, out string failKeyOrText)
        {
            failKeyOrText = string.Empty;

            if (checkDanger)
            {
                // ValidTeleportCheck_PreAnyDanger returns true to PASS (no danger), false to FAIL (danger blocks teleport)
                bool? preDanger = PylonLoader.ValidTeleportCheck_PreAnyDanger(info);
                bool noDanger = preDanger ?? !NPC.AnyDanger(quickBossNPCCheck: false, ignorePillarsAndMoonlordCountdown: true);
                if (!noDanger)
                {
                    failKeyOrText = "Net.CannotTeleportToPylonBecauseThereIsDanger";
                    return false;
                }
            }

            if (HowManyNPCsDoesPylonNeedMethod != null && DoesPylonHaveEnoughNPCsMethod != null)
            {
                int needed = (int)HowManyNPCsDoesPylonNeedMethod.Invoke(system, new object[] { info, player });
                bool? preNpc = PylonLoader.ValidTeleportCheck_PreNPCCount(info, ref needed);
                bool hasEnoughNpcs = preNpc ?? (bool)DoesPylonHaveEnoughNPCsMethod.Invoke(system, new object[] { info, needed });
                if (!hasEnoughNpcs)
                {
                    failKeyOrText = "Net.CannotTeleportToPylonBecauseNotEnoughVillagers";
                    return false;
                }
            }
            else
            {
                LogMissingValidationMethodOnce();
            }

            if (DoesPylonAcceptTeleportationMethod != null)
            {
                bool accepted = (bool)DoesPylonAcceptTeleportationMethod.Invoke(system, new object[] { info, player });
                if (!accepted)
                {
                    failKeyOrText = "Net.CannotTeleportToPylonBecauseNotMeetingBiomeRequirements";
                    return false;
                }
            }
            else
            {
                LogMissingValidationMethodOnce();
            }

            return true;
        }

        private static void LogMissingValidationMethodOnce()
        {
            if (_loggedMissingValidationMethod)
                return;

            _loggedMissingValidationMethod = true;
            ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("GlobalPylonSystem: One or more internal TeleportPylonsSystem validation methods were not found.");
        }

        private static string ResolveErrorText(string keyOrText, string fallback)
        {
            if (string.IsNullOrEmpty(keyOrText))
                return fallback;

            if (Language.Exists(keyOrText))
                return Language.GetTextValue(keyOrText);

            return keyOrText;
        }

        #endregion

        #region Display Names, Persistence & Networking

        private static string FindAdjacentSignLabel(int localX, int tileY)
        {
            int bestDistSq = int.MaxValue;
            Sign bestSign = null;

            for (int i = 0; i < Sign.maxSigns; i++)
            {
                Sign s = Main.sign[i];
                if (s == null || string.IsNullOrWhiteSpace(s.text))
                    continue;

                int dx = s.x - localX;
                int dy = s.y - tileY;
                if (Math.Abs(dx) > 6 || Math.Abs(dy) > 6)
                    continue;

                int distSq = dx * dx + dy * dy;
                if (distSq <= 36 && distSq < bestDistSq) // within 6 tiles
                {
                    bestDistSq = distSq;
                    bestSign = s;
                }
            }

            if (bestSign == null)
                return string.Empty;

            // Extract first non-whitespace line without allocating char[]/string[]
            ReadOnlySpan<char> span = bestSign.text.AsSpan();
            while (span.Length > 0)
            {
                int nl = span.IndexOfAny('\r', '\n');
                ReadOnlySpan<char> line = (nl >= 0 ? span.Slice(0, nl) : span).Trim();
                if (line.Length > 0)
                {
                    if (line.Length > 32)
                        line = line.Slice(0, 32).TrimEnd();
                    return line.ToString();
                }

                if (nl < 0)
                    break;
                span = span.Slice(nl + 1);
            }

            return string.Empty;
        }

        public static bool TryRenameNearestPylon(Player player, string newLabel, out string message)
        {
            message = string.Empty;
            if (player == null || !player.active || player.dead)
            {
                message = ModLocalization.Get("Messages.RenameMustBeAlive");
                return false;
            }

            WorldCluster cluster = InfinityWorldSystem.GetClusterForPlayer(player);
            if (cluster == null || !cluster.Active)
            {
                message = ModLocalization.Get("Messages.RenameNoRegion");
                return false;
            }

            int playerGlobalX = cluster.LocalToGlobalX((int)(player.Center.X / 16f));
            int playerTileY = (int)(player.Center.Y / 16f);

            GlobalPylonRecord nearest = null;
            int bestDistSq = int.MaxValue;

            foreach (GlobalPylonRecord rec in PylonRegistry.Values)
            {
                int dx = rec.GlobalTileX - playerGlobalX;
                int dy = rec.TileY - playerTileY;
                if (Math.Abs(dx) > 15 || Math.Abs(dy) > 15)
                    continue;

                int distSq = dx * dx + dy * dy;
                if (distSq <= 225 && distSq < bestDistSq) // within 15 tiles
                {
                    bestDistSq = distSq;
                    nearest = rec;
                }
            }

            if (nearest == null)
            {
                message = ModLocalization.Get("Messages.RenameStandCloser");
                return false;
            }

            string cleaned = (newLabel ?? string.Empty).Trim();
            if (cleaned.Length > 32)
                cleaned = cleaned.Substring(0, 32).TrimEnd();

            nearest.CustomLabel = cleaned;
            if (Main.netMode == NetmodeID.Server)
                BroadcastRegistry();

            message = string.IsNullOrEmpty(cleaned)
                ? ModLocalization.Format("Messages.RenameCleared", GetPylonDisplayName(nearest))
                : ModLocalization.Format("Messages.RenameSuccess", GetPylonDisplayName(nearest));
            return true;
        }

        public static string GetPylonDisplayName(GlobalPylonRecord rec)
        {
            if (rec == null)
                return ModLocalization.Get("Pylons.Default");

            string baseName;
            if (!string.IsNullOrEmpty(rec.ModPylonFullName) && ModContent.TryFind<ModPylon>(rec.ModPylonFullName, out ModPylon modPylon))
            {
                string localized = modPylon.GetLocalization("MapEntry")?.Value;
                baseName = !string.IsNullOrEmpty(localized) ? localized : modPylon.Name;
            }
            else
            {
                baseName = rec.PylonType switch
                {
                    TeleportPylonType.SurfacePurity => ModLocalization.Get("Pylons.Forest"),
                    TeleportPylonType.Jungle => ModLocalization.Get("Pylons.Jungle"),
                    TeleportPylonType.Hallow => ModLocalization.Get("Pylons.Hallow"),
                    TeleportPylonType.Underground => ModLocalization.Get("Pylons.Cavern"),
                    TeleportPylonType.Beach => ModLocalization.Get("Pylons.Ocean"),
                    TeleportPylonType.Desert => ModLocalization.Get("Pylons.Desert"),
                    TeleportPylonType.Snow => ModLocalization.Get("Pylons.Snow"),
                    TeleportPylonType.GlowingMushroom => ModLocalization.Get("Pylons.Mushroom"),
                    TeleportPylonType.Victory => ModLocalization.Get("Pylons.Universal"),
                    _ => $"{ModLocalization.Get("Pylons.Default")} ({rec.PylonType})"
                };
            }

            string label = !string.IsNullOrEmpty(rec.CustomLabel) ? rec.CustomLabel : rec.SignLabel;
            return string.IsNullOrEmpty(label) ? baseName : $"{label} ({baseName})";
        }

        public static void SaveToTag(TagCompound tag)
        {
            var list = new List<TagCompound>(PylonRegistry.Count);
            foreach (GlobalPylonRecord rec in PylonRegistry.Values)
            {
                list.Add(new TagCompound
                {
                    ["PylonType"] = (byte)rec.PylonType,
                    ["ModPylonFullName"] = rec.ModPylonFullName ?? string.Empty,
                    ["CustomLabel"] = rec.CustomLabel ?? string.Empty,
                    ["SignLabel"] = rec.SignLabel ?? string.Empty,
                    ["GlobalTileX"] = rec.GlobalTileX,
                    ["TileY"] = rec.TileY
                });
            }

            tag["GlobalPylonRegistry"] = list;
        }

        public static void LoadFromTag(TagCompound tag)
        {
            PylonRegistry.Clear();
            if (!tag.ContainsKey("GlobalPylonRegistry"))
                return;

            foreach (TagCompound pt in tag.GetList<TagCompound>("GlobalPylonRegistry"))
            {
                string modFullName = pt.GetString("ModPylonFullName") ?? string.Empty;
                TeleportPylonType pylonType = (TeleportPylonType)pt.GetByte("PylonType");

                if (!string.IsNullOrEmpty(modFullName))
                {
                    if (!ModContent.TryFind<ModPylon>(modFullName, out ModPylon modPylon))
                        continue;
                    pylonType = modPylon.PylonType;
                }

                int globalX = Math.Clamp(pt.GetInt("GlobalTileX"), 10, InfinityWorldSystem.TotalWorldWidth - 10);
                int tileY = Math.Clamp(pt.GetInt("TileY"), 10, InfinityWorldSystem.WindowHeight - 10);

                PylonRegistry[(globalX, tileY)] = new GlobalPylonRecord
                {
                    PylonType = pylonType,
                    ModPylonFullName = modFullName,
                    CustomLabel = pt.ContainsKey("CustomLabel") ? (pt.GetString("CustomLabel") ?? string.Empty) : string.Empty,
                    SignLabel = pt.ContainsKey("SignLabel") ? (pt.GetString("SignLabel") ?? string.Empty) : string.Empty,
                    GlobalTileX = globalX,
                    TileY = tileY
                };
            }
        }

        public static void WriteRegistry(BinaryWriter writer)
        {
            writer.Write(PylonRegistry.Count);
            foreach (GlobalPylonRecord rec in PylonRegistry.Values)
            {
                writer.Write((byte)rec.PylonType);
                writer.Write(rec.ModPylonFullName ?? string.Empty);
                writer.Write(rec.CustomLabel ?? string.Empty);
                writer.Write(rec.SignLabel ?? string.Empty);
                writer.Write(rec.GlobalTileX);
                writer.Write(rec.TileY);
            }
        }

        public static void ReadRegistry(BinaryReader reader)
        {
            PylonRegistry.Clear();
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                TeleportPylonType pylonType = (TeleportPylonType)reader.ReadByte();
                string modFullName = reader.ReadString();
                string customLabel = reader.ReadString();
                string signLabel = reader.ReadString();
                int globalX = reader.ReadInt32();
                int tileY = reader.ReadInt32();

                pylonType = ResolvePylonType(pylonType, modFullName, out _);

                PylonRegistry[(globalX, tileY)] = new GlobalPylonRecord
                {
                    PylonType = pylonType,
                    ModPylonFullName = modFullName,
                    CustomLabel = customLabel,
                    SignLabel = signLabel,
                    GlobalTileX = globalX,
                    TileY = tileY
                };
            }
        }

        public static void BroadcastRegistry()
        {
            InfinityWorldSystem.BroadcastPylonRegistry();
        }

        #endregion
    }
}
