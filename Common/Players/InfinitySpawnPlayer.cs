using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    public class InfinitySpawnPlayer : ModPlayer
    {
        public bool HasGlobalBed;
        public int GlobalBedX = -1;
        public int GlobalBedY = -1;

        public bool HasReturnPortal;
        public int ReturnOriginGlobalX = -1;
        public float ReturnOriginPosY;

        private readonly Dictionary<string, (int X, int Y)> _bedsByWorld = new();
        private (int X, int Y)? _legacyMigratedBed;
        private string _loadedWorldBedKey;

        public static void LoadHooks()
        {
            On_Player.Spawn += HookPlayerSpawn;
            On_Player.ChangeSpawn += HookChangeSpawn;
            On_Player.RemoveSpawn += HookRemoveSpawn;
        }

        public static void UnloadHooks()
        {
            On_Player.Spawn -= HookPlayerSpawn;
            On_Player.ChangeSpawn -= HookChangeSpawn;
            On_Player.RemoveSpawn -= HookRemoveSpawn;
        }

        private static string GetCurrentWorldBedKey()
        {
            Guid uid = Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
            if (uid != Guid.Empty)
                return uid.ToString("N");

            return $"w_{Main.worldID}_{unchecked((uint)InfinityWorldSystem.MasterSeed):X8}";
        }

        private void PersistCurrentWorldBed()
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return;

            string key = GetCurrentWorldBedKey();
            if (HasGlobalBed)
                _bedsByWorld[key] = (GlobalBedX, GlobalBedY);
            else
                _bedsByWorld.Remove(key);
        }

        private void EnsureCurrentWorldBedLoaded()
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
            {
                _loadedWorldBedKey = null;
                HasGlobalBed = false;
                GlobalBedX = -1;
                GlobalBedY = -1;
                return;
            }

            string key = GetCurrentWorldBedKey();
            if (_loadedWorldBedKey == key)
                return;

            _loadedWorldBedKey = key;
            if (_bedsByWorld.TryGetValue(key, out var saved))
            {
                HasGlobalBed = true;
                GlobalBedX = Math.Clamp(saved.X, 50, InfinityWorldSystem.TotalWorldWidth - 50);
                GlobalBedY = Math.Clamp(saved.Y, 50, InfinityWorldSystem.WindowHeight - 50);
            }
            else if (_legacyMigratedBed.HasValue)
            {
                HasGlobalBed = true;
                GlobalBedX = Math.Clamp(_legacyMigratedBed.Value.X, 50, InfinityWorldSystem.TotalWorldWidth - 50);
                GlobalBedY = Math.Clamp(_legacyMigratedBed.Value.Y, 50, InfinityWorldSystem.WindowHeight - 50);
                _bedsByWorld[key] = (GlobalBedX, GlobalBedY);
                _legacyMigratedBed = null;
            }
            else
            {
                // Adopt an existing vanilla bed when converting a pre-mod world into an Infinite World
                if (Player.SpawnX <= 0 || Player.SpawnY <= 0)
                    Player.FindSpawn();

                if (Player.SpawnX > 0 && Player.SpawnY > 0 && Player.SpawnX < InfinityWorldSystem.WindowWidth && Player.SpawnY < InfinityWorldSystem.WindowHeight)
                {
                    HasGlobalBed = true;
                    GlobalBedX = Math.Clamp(InfinityWorldSystem.LocalToGlobalX(Player.SpawnX), 50, InfinityWorldSystem.TotalWorldWidth - 50);
                    GlobalBedY = Math.Clamp(Player.SpawnY, 50, InfinityWorldSystem.WindowHeight - 50);
                    _bedsByWorld[key] = (GlobalBedX, GlobalBedY);
                }
                else
                {
                    HasGlobalBed = false;
                    GlobalBedX = -1;
                    GlobalBedY = -1;
                }
            }
        }

        public override void OnEnterWorld()
        {
            HasReturnPortal = false;
            ReturnOriginGlobalX = -1;
            ReturnOriginPosY = 0f;
            _loadedWorldBedKey = null;

            EnsureCurrentWorldBedLoaded();
            if (!InfinityWorldSystem.IsInfinityWorld)
                return;

            SyncLocalBedForWindow(Player);
            MagicStorageCompat.SyncPlayerLocatorsForCurrentWindow(Player);
        }

        public override void SaveData(TagCompound tag)
        {
            PersistCurrentWorldBed();

            var list = new List<TagCompound>(_bedsByWorld.Count);
            foreach (var kvp in _bedsByWorld)
            {
                list.Add(new TagCompound
                {
                    ["WorldKey"] = kvp.Key,
                    ["X"] = kvp.Value.X,
                    ["Y"] = kvp.Value.Y
                });
            }

            tag["BedsByWorld"] = list;
        }

        public override void LoadData(TagCompound tag)
        {
            _bedsByWorld.Clear();
            _legacyMigratedBed = null;
            _loadedWorldBedKey = null;
            HasGlobalBed = false;
            GlobalBedX = -1;
            GlobalBedY = -1;

            if (tag.ContainsKey("BedsByWorld"))
            {
                foreach (TagCompound entry in tag.GetList<TagCompound>("BedsByWorld"))
                {
                    string key = entry.GetString("WorldKey");
                    if (!string.IsNullOrEmpty(key))
                        _bedsByWorld[key] = (entry.GetInt("X"), entry.GetInt("Y"));
                }
            }
            else if (tag.GetBool("HasGlobalBed"))
            {
                int legacyX = tag.GetInt("GlobalBedX");
                int legacyY = tag.ContainsKey("GlobalBedY") ? tag.GetInt("GlobalBedY") : -1;
                if (legacyX > 0 && legacyY > 0)
                    _legacyMigratedBed = (legacyX, legacyY);
            }
        }

        public override void CopyClientState(ModPlayer targetCopy)
        {
            var clone = (InfinitySpawnPlayer)targetCopy;
            clone.HasGlobalBed = HasGlobalBed;
            clone.GlobalBedX = GlobalBedX;
            clone.GlobalBedY = GlobalBedY;
        }

        public override void SyncPlayer(int toWho, int fromWho, bool newPlayer)
        {
            InfinityWorldSystem.SendPlayerBedSync(Player.whoAmI, HasGlobalBed, GlobalBedX, GlobalBedY, toWho, fromWho);
        }

        public override void SendClientChanges(ModPlayer clientPlayer)
        {
            var clone = (InfinitySpawnPlayer)clientPlayer;
            if (clone.HasGlobalBed != HasGlobalBed || clone.GlobalBedX != GlobalBedX || clone.GlobalBedY != GlobalBedY)
            {
                SyncPlayer(toWho: -1, fromWho: Main.myPlayer, newPlayer: false);
            }
        }

        public static void ApplyNetworkBedData(int whoAmI, bool hasGlobalBed, int globalBedX, int globalBedY)
        {
            if (whoAmI < 0 || whoAmI >= Main.maxPlayers)
                return;

            Player player = Main.player[whoAmI];
            if (player == null || !player.active)
                return;

            var sp = player.GetModPlayer<InfinitySpawnPlayer>();
            sp.HasGlobalBed = hasGlobalBed;
            sp.GlobalBedX = hasGlobalBed ? Math.Clamp(globalBedX, 50, InfinityWorldSystem.TotalWorldWidth - 50) : -1;
            sp.GlobalBedY = hasGlobalBed ? Math.Clamp(globalBedY, 50, InfinityWorldSystem.WindowHeight - 50) : -1;

            if (whoAmI == Main.myPlayer)
                sp.PersistCurrentWorldBed();

            SyncLocalBedForWindow(player);
        }

        public static void ApplyNetworkReturnPortalData(int whoAmI, bool hasPortal, int originGlobalX, float originPosY)
        {
            if (whoAmI < 0 || whoAmI >= Main.maxPlayers)
                return;

            Player player = Main.player[whoAmI];
            if (player == null || !player.active)
                return;

            var sp = player.GetModPlayer<InfinitySpawnPlayer>();
            sp.HasReturnPortal = hasPortal;
            sp.ReturnOriginGlobalX = hasPortal ? Math.Clamp(originGlobalX, 50, InfinityWorldSystem.TotalWorldWidth - 50) : -1;
            sp.ReturnOriginPosY = hasPortal ? originPosY : 0f;

            if (!hasPortal && whoAmI == Main.myPlayer)
            {
                player.PotionOfReturnOriginalUsePosition = null;
                player.PotionOfReturnHomePosition = null;
            }
        }

        public static void SyncAllLocalBedsForCurrentWindow()
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active)
                {
                    if (!Main.dedServ && p.whoAmI == Main.myPlayer)
                        p.GetModPlayer<InfinitySpawnPlayer>().EnsureCurrentWorldBedLoaded();
                    SyncLocalBedForWindow(p);
                }
            }
        }

        public static void SyncLocalBedForWindow(Player player)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || player == null || !player.active)
                return;

            var sp = player.GetModPlayer<InfinitySpawnPlayer>();
            if (!sp.HasGlobalBed)
            {
                player.SpawnX = -1;
                player.SpawnY = -1;
                return;
            }

            WorldCluster bedCluster = InfinityWorldSystem.GetClusterForGlobalX(sp.GlobalBedX, margin: 50);
            if (bedCluster != null)
            {
                player.SpawnX = bedCluster.GlobalToLocalX(sp.GlobalBedX);
                if (sp.GlobalBedY >= 50 && sp.GlobalBedY <= InfinityWorldSystem.WindowHeight - 50)
                    player.SpawnY = sp.GlobalBedY;
            }
            else
            {
                // Bed is currently in an unloaded strip: clear local SpawnX/Y without erasing HasGlobalBed
                // so vanilla's Player.CheckSpawn never wipes the player's personal bed.
                player.SpawnX = -1;
                player.SpawnY = -1;
            }
        }

        public static void HandleServerBedSpawnRequest(int whoAmI, PlayerSpawnContext context)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Main.netMode != NetmodeID.Server)
                return;

            if (whoAmI < 0 || whoAmI >= Main.maxPlayers)
                return;

            Player player = Main.player[whoAmI];
            if (player == null || !player.active)
                return;

            var sp = player.GetModPlayer<InfinitySpawnPlayer>();
            int style = context == PlayerSpawnContext.RecallFromItem ? TeleportationStyleID.RecallPotion : -1;

            if (sp.HasGlobalBed)
            {
                if (InfinityWorldSystem.EnsureClusterForPlayer(player, sp.GlobalBedX, out WorldCluster bedCluster, out _, innerMargin: 120))
                {
                    int bedLocalX = Math.Clamp(bedCluster.GlobalToLocalX(sp.GlobalBedX), bedCluster.LocalStartX + 40, bedCluster.LocalEndX - 42);
                    int bedY = Math.Clamp(sp.GlobalBedY, 50, InfinityWorldSystem.WindowHeight - 50);

                    if (Player.CheckSpawn(bedLocalX, bedY))
                    {
                        SyncLocalBedForWindow(player);
                        Vector2 bedDest = InfinityWorldSystem.GetSafeTeleportPosition(bedLocalX, player, explicitFloorY: bedY);
                        InfinityWorldSystem.TeleportPlayerCleanly(player, bedDest, style);
                        return;
                    }

                    // Bed was broken or obstructed while unloaded: clear it and fall back to World Spawn
                    sp.HasGlobalBed = false;
                    sp.GlobalBedX = -1;
                    sp.GlobalBedY = -1;
                    SyncLocalBedForWindow(player);
                    InfinityWorldSystem.SendPlayerBedSync(whoAmI, false, -1, -1, toWho: -1, fromWho: -1);
                    InfinityWorldSystem.SendLocalizedToPlayer(whoAmI, "Messages.BedBrokenFallback", Color.Orange);
                }
            }

            // Spawn at World Spawn
            if (InfinityWorldSystem.EnsureClusterForPlayer(player, InfinityWorldSystem.GlobalSpawnX, out WorldCluster spawnCluster, out _, innerMargin: 120))
            {
                SyncLocalBedForWindow(player);
                int spawnLocalX = Math.Clamp(spawnCluster.GlobalToLocalX(InfinityWorldSystem.GlobalSpawnX), spawnCluster.LocalStartX + 40, spawnCluster.LocalEndX - 42);
                int? spawnY = Main.spawnTileY >= 50 && Main.spawnTileY <= InfinityWorldSystem.WindowHeight - 50 ? Main.spawnTileY : null;
                Vector2 spawnDest = InfinityWorldSystem.GetSafeTeleportPosition(spawnLocalX, player, spawnY);
                InfinityWorldSystem.TeleportPlayerCleanly(player, spawnDest, style);
                return;
            }

            // Fallback when all MaxClusters slots are occupied by other players in different strips
            Player fallbackTeammate = null;
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (i == whoAmI)
                    continue;

                Player other = Main.player[i];
                if (other != null && other.active && !other.dead)
                {
                    fallbackTeammate = other;
                    break;
                }
            }

            if (fallbackTeammate != null)
            {
                InfinityWorldSystem.TeleportPlayerCleanly(player, fallbackTeammate.position, style);

                if (sp.HasGlobalBed)
                {
                    int bedStrip = InfinityWorldSystem.GetStripId(sp.GlobalBedX / InfinityWorldSystem.SliceWidth);
                    InfinityWorldSystem.SendLocalizedToPlayer(
                        whoAmI,
                        "Messages.SpawnedNearTeammateBed",
                        Color.LightGoldenrodYellow,
                        InfinityWorldSystem.MaxClusters,
                        fallbackTeammate.name,
                        bedStrip,
                        $"{InfinityWorldSystem.ToDisplayX(sp.GlobalBedX):N0}");
                }
                else
                {
                    InfinityWorldSystem.SendLocalizedToPlayer(
                        whoAmI,
                        "Messages.SpawnedNearTeammate",
                        Color.LightGoldenrodYellow,
                        InfinityWorldSystem.MaxClusters,
                        fallbackTeammate.name);
                }
            }
            else
            {
                WorldCluster primary = InfinityWorldSystem.GetPrimaryActiveCluster();
                if (primary != null)
                {
                    Vector2 safeDest = InfinityWorldSystem.GetSafeTeleportPosition(primary.LocalCenterX, player);
                    InfinityWorldSystem.TeleportPlayerCleanly(player, safeDest, style);
                }
            }
        }

        private static void HookPlayerSpawn(On_Player.orig_Spawn orig, Player self, PlayerSpawnContext context)
        {
            if (InfinityWorldSystem.IsInfinityWorld && self.whoAmI == Main.myPlayer)
            {
                var spawnPlayer = self.GetModPlayer<InfinitySpawnPlayer>();
                spawnPlayer.EnsureCurrentWorldBedLoaded();

                if (Main.netMode == NetmodeID.SinglePlayer)
                {
                    if (spawnPlayer.HasGlobalBed)
                    {
                        InfinityWorldSystem.EnsureGlobalXCentered(spawnPlayer.GlobalBedX);
                        SyncLocalBedForWindow(self);

                        // If bed was broken while unloaded, clear it and center on World Spawn instead of stranding at edge
                        if (!Player.CheckSpawn(self.SpawnX, self.SpawnY))
                        {
                            spawnPlayer.HasGlobalBed = false;
                            spawnPlayer.GlobalBedX = -1;
                            spawnPlayer.GlobalBedY = -1;
                            spawnPlayer.PersistCurrentWorldBed();
                            self.SpawnX = -1;
                            self.SpawnY = -1;
                            InfinityWorldSystem.EnsureGlobalXCentered(InfinityWorldSystem.GlobalSpawnX);
                        }
                    }
                    else
                    {
                        InfinityWorldSystem.EnsureGlobalXCentered(InfinityWorldSystem.GlobalSpawnX);
                    }

                    if (InfinityWorldSystem.TryGlobalToLocalX(InfinityWorldSystem.GlobalSpawnX, out int spawnLocalX, out _))
                        Main.spawnTileX = Math.Clamp(spawnLocalX, 100, InfinityWorldSystem.WindowWidth - 100);

                    orig(self, context);
                    return;
                }

                if (Main.netMode == NetmodeID.MultiplayerClient)
                {
                    WorldCluster localCluster = InfinityWorldSystem.GetClusterForPlayer(self);
                    int targetGlobalX = spawnPlayer.HasGlobalBed ? spawnPlayer.GlobalBedX : InfinityWorldSystem.GlobalSpawnX;
                    bool targetInOwnCluster = localCluster != null && localCluster.ContainsGlobalX(targetGlobalX, margin: 50);

                    if (targetInOwnCluster)
                    {
                        SyncLocalBedForWindow(self);
                        orig(self, context);
                    }
                    else
                    {
                        // Temporarily hide local SpawnX so vanilla's CheckSpawn on an unloaded section doesn't wipe HasGlobalBed
                        self.SpawnX = -1;
                        self.SpawnY = -1;
                        orig(self, context);
                        InfinityWorldSystem.SendBedSpawnRequest(context, spawnPlayer.HasGlobalBed, spawnPlayer.GlobalBedX, spawnPlayer.GlobalBedY);
                    }
                    return;
                }
            }

            orig(self, context);
        }

        private static void HookChangeSpawn(On_Player.orig_ChangeSpawn orig, Player self, int x, int y)
        {
            orig(self, x, y);
            if (InfinityWorldSystem.IsInfinityWorld && self.whoAmI == Main.myPlayer && self.SpawnX != -1)
            {
                var spawnPlayer = self.GetModPlayer<InfinitySpawnPlayer>();
                spawnPlayer.HasGlobalBed = true;
                spawnPlayer.GlobalBedX = Math.Clamp(InfinityWorldSystem.LocalToGlobalX(self.SpawnX), 50, InfinityWorldSystem.TotalWorldWidth - 50);
                spawnPlayer.GlobalBedY = Math.Clamp(self.SpawnY, 50, InfinityWorldSystem.WindowHeight - 50);
                spawnPlayer.PersistCurrentWorldBed();
            }
        }

        private static void HookRemoveSpawn(On_Player.orig_RemoveSpawn orig, Player self)
        {
            orig(self);
            if (InfinityWorldSystem.IsInfinityWorld && self.whoAmI == Main.myPlayer)
            {
                var spawnPlayer = self.GetModPlayer<InfinitySpawnPlayer>();
                spawnPlayer.EnsureCurrentWorldBedLoaded();
                if (!spawnPlayer.HasGlobalBed)
                    return;

                // Only clear the global bed if it is inside the local player's own loaded cluster
                WorldCluster localCluster = InfinityWorldSystem.GetClusterForPlayer(self);
                if (localCluster != null && localCluster.ContainsGlobalX(spawnPlayer.GlobalBedX, margin: 5))
                {
                    spawnPlayer.HasGlobalBed = false;
                    spawnPlayer.GlobalBedX = -1;
                    spawnPlayer.GlobalBedY = -1;
                    spawnPlayer.PersistCurrentWorldBed();
                }
            }
        }
    }
}
