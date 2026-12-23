using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader.IO;
using Terraria.Utilities;

namespace infiniteworlds
{
    public enum StripFlavor : byte
    {
        Normal = 0,
        Drunk = 1,
        NotTheBees = 2,
        Celebration = 3,
        ForTheWorthy = 4,
        TheConstant = 5,
        NoTraps = 6,
        DontDigUp = 7,
        GetFixedBoi = 8
    }

    public sealed class StripMetadata
    {
        public int StripId;
        public bool IsCrimson;
        public StripFlavor Flavor;
        public bool HasDungeon;
        public int DungeonGlobalX;
        public int DungeonTileY;
        public string CustomName = string.Empty;
        public StripBiomeVisuals Visuals;
        public int AppliedAltarCount;
        public int AppliedThoriumLodestoneSpawns;
        public int AppliedThoriumValadiumSpawns;
        public bool AppliedThoriumIllumite;
    }

    public static class StripMetadataSystem
    {
        private static readonly Dictionary<int, StripMetadata> Metadata = new();
        private static int _appliedVisualsStripId = -1;
        private static int _appliedVisualsOriginX = int.MinValue;
        private static int _visualsRevision;
        private static int _appliedVisualsRevision = -1;

        public static IReadOnlyCollection<StripMetadata> AllStrips => Metadata.Values;
        public static int Count => Metadata.Count;

        public static void Load()
        {
            On_WorldGen.RandomizeBackgroundBasedOnPlayer += HookRandomizeBackgroundBasedOnPlayer;
            On_TreeTopsInfo.RandomizeTreeStyleBasedOnWorldPosition += HookRandomizeTreeStyleBasedOnWorldPosition;
            On_Projectile.Kill += HookProjectileKillMoonGlobe;
        }

        public static void Unload()
        {
            On_WorldGen.RandomizeBackgroundBasedOnPlayer -= HookRandomizeBackgroundBasedOnPlayer;
            On_TreeTopsInfo.RandomizeTreeStyleBasedOnWorldPosition -= HookRandomizeTreeStyleBasedOnWorldPosition;
            On_Projectile.Kill -= HookProjectileKillMoonGlobe;
        }

        public static void Clear()
        {
            Metadata.Clear();
            _appliedVisualsStripId = -1;
            _appliedVisualsOriginX = int.MinValue;
            _visualsRevision = 0;
            _appliedVisualsRevision = -1;
        }

        public static bool TryGet(int stripId, out StripMetadata meta)
        {
            return Metadata.TryGetValue(stripId, out meta);
        }

        public static void BroadcastRegistry()
        {
            InfinityWorldSystem.BroadcastStripMetadata();
        }

        public static void RecordStrip(int stripId, bool isCrimson, StripFlavor flavor, bool hasDungeon, int dungeonGlobalX, int dungeonTileY, bool broadcast = true, StripBiomeVisuals visuals = null)
        {
            Metadata.TryGetValue(stripId, out StripMetadata existing);
            string existingName = existing?.CustomName ?? string.Empty;
            StripBiomeVisuals resolvedVisuals = visuals ?? existing?.Visuals;

            Metadata[stripId] = new StripMetadata
            {
                StripId = stripId,
                IsCrimson = isCrimson,
                Flavor = SanitizeFlavor(flavor),
                HasDungeon = hasDungeon,
                DungeonGlobalX = Math.Clamp(dungeonGlobalX, 50, InfinityWorldSystem.TotalWorldWidth - 50),
                DungeonTileY = Math.Clamp(dungeonTileY, 50, InfinityWorldSystem.WindowHeight - 50),
                CustomName = existingName,
                Visuals = resolvedVisuals,
                AppliedAltarCount = existing != null ? existing.AppliedAltarCount : WorldGen.altarCount,
                AppliedThoriumLodestoneSpawns = existing != null ? existing.AppliedThoriumLodestoneSpawns : ThoriumCompat.GetLodestoneSpawns(),
                AppliedThoriumValadiumSpawns = existing != null ? existing.AppliedThoriumValadiumSpawns : ThoriumCompat.GetValadiumSpawns(),
                AppliedThoriumIllumite = existing != null ? existing.AppliedThoriumIllumite : ThoriumCompat.IsIllumiteUnlocked()
            };
            _visualsRevision++;

            if (broadcast && Main.netMode == NetmodeID.Server)
            {
                BroadcastRegistry();
            }
        }

        public static void EnsureSpawnStripHasVisuals()
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return;

            int spawnStripId = InfinityWorldSystem.StartStripId;
            if (Metadata.TryGetValue(spawnStripId, out StripMetadata meta))
            {
                if (meta.Visuals == null)
                {
                    meta.Visuals = StripBiomeVisuals.CaptureCurrent(cropStartX: 0);
                    _visualsRevision++;
                }
            }
        }

        public static void SyncActiveStripVisuals(bool allowFlash = false)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || SubworldLibraryCompat.IsSubworldActive)
                return;

            if (Main.dedServ || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            int localTileX = (int)(Main.LocalPlayer.Center.X / 16f);
            if (!TryGetStripAndLocalOrigin(localTileX, out int stripId, out int stripLocalOriginX))
                return;

            if (!Metadata.TryGetValue(stripId, out StripMetadata meta) || meta.Visuals == null)
                return;

            bool stripChanged = stripId != _appliedVisualsStripId;
            bool revisionChanged = _visualsRevision != _appliedVisualsRevision;
            bool clientDrifted = Main.netMode == NetmodeID.MultiplayerClient && !meta.Visuals.MatchesCurrentStyles();

            if (stripChanged || revisionChanged || clientDrifted)
            {
                // Allow World Globe flash only when the current strip's own visuals were updated (never on border crossing)
                bool triggerFlash = allowFlash && !stripChanged && revisionChanged;
                meta.Visuals.ApplyStyles(suppressFlash: !triggerFlash);
                meta.Visuals.ApplyAnchoredBounds(stripLocalOriginX);
                _appliedVisualsStripId = stripId;
                _appliedVisualsOriginX = stripLocalOriginX;
                _appliedVisualsRevision = _visualsRevision;
            }
            else if (stripLocalOriginX != _appliedVisualsOriginX)
            {
                meta.Visuals.ApplyAnchoredBounds(stripLocalOriginX);
                _appliedVisualsOriginX = stripLocalOriginX;
            }
        }

        private static bool TryGetStripAndLocalOrigin(int localTileX, out int stripId, out int stripLocalOriginX)
        {
            WorldCluster cluster = InfinityWorldSystem.GetClusterForLocalX(localTileX);
            if (cluster == null || !cluster.Active)
            {
                stripId = -1;
                stripLocalOriginX = 0;
                return false;
            }

            int globalX = Math.Clamp(cluster.LocalToGlobalX(localTileX), 0, InfinityWorldSystem.TotalWorldWidth - 1);
            stripId = InfinityWorldSystem.GetStripId(globalX / InfinityWorldSystem.SliceWidth);
            int stripOriginGlobalX = stripId * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth;
            stripLocalOriginX = localTileX - (globalX - stripOriginGlobalX);
            return true;
        }

        private static StripMetadata GetOrCreateMetadataWithVisuals(int stripId, int stripLocalOriginX)
        {
            if (!Metadata.TryGetValue(stripId, out StripMetadata meta))
            {
                meta = new StripMetadata
                {
                    StripId = stripId,
                    IsCrimson = WorldGen.crimson,
                    Flavor = StripFlavor.Normal,
                    HasDungeon = false,
                    DungeonGlobalX = 50,
                    DungeonTileY = 50
                };
                Metadata[stripId] = meta;
            }

            if (meta.Visuals == null)
                meta.Visuals = StripBiomeVisuals.CaptureCurrent(cropStartX: stripLocalOriginX);

            return meta;
        }

        private static bool IsLocalPlayerInStrip(int stripId)
        {
            if (Main.dedServ || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return false;

            return TryGetStripAndLocalOrigin((int)(Main.LocalPlayer.Center.X / 16f), out int localStrip, out _)
                && localStrip == stripId;
        }

        private static void HookRandomizeBackgroundBasedOnPlayer(On_WorldGen.orig_RandomizeBackgroundBasedOnPlayer orig, UnifiedRandom random, Player player)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || SubworldLibraryCompat.IsSubworldActive || player == null || !player.active)
            {
                orig(random, player);
                return;
            }

            if (!TryGetStripAndLocalOrigin((int)(player.Center.X / 16f), out int stripId, out int stripLocalOriginX))
            {
                orig(random, player);
                return;
            }

            StripMetadata meta = GetOrCreateMetadataWithVisuals(stripId, stripLocalOriginX);
            bool affectsLocalScreen = IsLocalPlayerInStrip(stripId);
            StripBiomeVisuals previousLive = affectsLocalScreen ? null : StripBiomeVisuals.CaptureCurrent(cropStartX: 0);

            if (!affectsLocalScreen || _appliedVisualsStripId != stripId)
                meta.Visuals.ApplyStyles(suppressFlash: true);
            meta.Visuals.ApplyAnchoredBounds(stripLocalOriginX);

            orig(random, player);

            meta.Visuals.CaptureSurfaceBGsFromLive();
            _visualsRevision++;

            if (affectsLocalScreen)
            {
                _appliedVisualsStripId = stripId;
                _appliedVisualsOriginX = stripLocalOriginX;
                _appliedVisualsRevision = _visualsRevision;
            }
            else if (previousLive != null)
            {
                previousLive.ApplyStyles(suppressFlash: true);
                previousLive.ApplyRawBounds();
            }

            if (Main.netMode == NetmodeID.Server)
                BroadcastRegistry();
        }

        private static void HookRandomizeTreeStyleBasedOnWorldPosition(On_TreeTopsInfo.orig_RandomizeTreeStyleBasedOnWorldPosition orig, TreeTopsInfo self, UnifiedRandom rand, Vector2 worldPosition)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || SubworldLibraryCompat.IsSubworldActive)
            {
                orig(self, rand, worldPosition);
                return;
            }

            if (!TryGetStripAndLocalOrigin((int)(worldPosition.X / 16f), out int stripId, out int stripLocalOriginX))
            {
                orig(self, rand, worldPosition);
                return;
            }

            StripMetadata meta = GetOrCreateMetadataWithVisuals(stripId, stripLocalOriginX);
            bool affectsLocalScreen = IsLocalPlayerInStrip(stripId);
            StripBiomeVisuals previousLive = affectsLocalScreen ? null : StripBiomeVisuals.CaptureCurrent(cropStartX: 0);

            if (!affectsLocalScreen || _appliedVisualsStripId != stripId)
                meta.Visuals.ApplyStyles(suppressFlash: true);
            meta.Visuals.ApplyAnchoredBounds(stripLocalOriginX);

            orig(self, rand, worldPosition);

            meta.Visuals.CaptureTreeTopsAndStylesFromLive();
            _visualsRevision++;

            if (affectsLocalScreen)
            {
                _appliedVisualsStripId = stripId;
                _appliedVisualsOriginX = stripLocalOriginX;
                _appliedVisualsRevision = _visualsRevision;
            }
            else if (previousLive != null)
            {
                previousLive.ApplyStyles(suppressFlash: true);
                previousLive.ApplyRawBounds();
            }

            if (Main.netMode == NetmodeID.Server)
                BroadcastRegistry();
        }

        private static void HookProjectileKillMoonGlobe(On_Projectile.orig_Kill orig, Projectile self)
        {
            if (self == null
                || self.type != ProjectileID.MoonGlobe
                || !InfinityWorldSystem.IsInfinityWorld
                || InfinityWorldSystem.IsGeneratingStrip
                || SubworldLibraryCompat.IsSubworldActive
                || Main.netMode == NetmodeID.MultiplayerClient)
            {
                orig(self);
                return;
            }

            if (!TryGetStripAndLocalOrigin((int)(self.Center.X / 16f), out int stripId, out int stripLocalOriginX))
            {
                orig(self);
                return;
            }

            StripMetadata meta = GetOrCreateMetadataWithVisuals(stripId, stripLocalOriginX);
            bool affectsLocalScreen = IsLocalPlayerInStrip(stripId);
            int previousMoon = Main.moonType;

            Main.moonType = meta.Visuals.MoonType;
            orig(self);

            meta.Visuals.MoonType = Main.moonType;
            _visualsRevision++;

            if (affectsLocalScreen)
            {
                _appliedVisualsStripId = stripId;
                _appliedVisualsOriginX = stripLocalOriginX;
                _appliedVisualsRevision = _visualsRevision;
            }
            else
            {
                Main.moonType = previousMoon;
            }

            if (Main.netMode == NetmodeID.Server)
                BroadcastRegistry();
        }

        public static string GetWorldDisplayName(int stripId)
        {
            if (Metadata.TryGetValue(stripId, out StripMetadata meta) && !string.IsNullOrWhiteSpace(meta.CustomName))
                return meta.CustomName;

            return ModLocalization.Format("Map.WorldDefaultName", stripId);
        }

        public static bool TryRenameCurrentWorld(Player player, string newName, out string message)
        {
            message = string.Empty;
            if (player == null || !player.active)
            {
                message = ModLocalization.Get("Messages.RenameWorldNoPlayer");
                return false;
            }

            WorldCluster cluster = InfinityWorldSystem.GetClusterForPlayer(player);
            if (cluster == null || !cluster.Active)
            {
                message = ModLocalization.Get("Messages.RenameNoRegion");
                return false;
            }

            int playerGlobalX = Math.Clamp(cluster.LocalToGlobalX((int)(player.Center.X / 16f)), 0, InfinityWorldSystem.TotalWorldWidth - 1);
            int stripId = InfinityWorldSystem.GetStripId(playerGlobalX / InfinityWorldSystem.SliceWidth);

            string cleaned = (newName ?? string.Empty).Trim();
            if (cleaned.Length > 32)
                cleaned = cleaned.Substring(0, 32).TrimEnd();

            if (!Metadata.TryGetValue(stripId, out StripMetadata meta))
            {
                meta = new StripMetadata
                {
                    StripId = stripId,
                    IsCrimson = WorldGen.crimson,
                    Flavor = StripFlavor.Normal,
                    HasDungeon = false,
                    DungeonGlobalX = 50,
                    DungeonTileY = 50
                };
                Metadata[stripId] = meta;
            }

            meta.CustomName = cleaned;
            if (Main.netMode == NetmodeID.Server)
                BroadcastRegistry();

            message = string.IsNullOrEmpty(cleaned)
                ? ModLocalization.Format("Messages.RenameWorldCleared", GetWorldDisplayName(stripId))
                : ModLocalization.Format("Messages.RenameWorldSuccess", stripId, cleaned);
            return true;
        }

        /// <summary>
        /// Dynamically points Main.dungeonX / Main.dungeonY to whichever generated strip's Dungeon
        /// is currently loaded in an active cluster so Old Man (Skeletron) and Cultists work across continents.
        /// Clears Main.dungeonX/Y when no active cluster contains a Dungeon so they never spawn in random biomes.
        /// </summary>
        public static void SyncActiveDungeonCoordinates()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Metadata.Count == 0)
                return;

            // On multiplayer clients, only match the local player's own cluster (never point into another player's split slot)
            if (Main.netMode == NetmodeID.MultiplayerClient)
            {
                WorldCluster localCluster = Main.LocalPlayer != null && Main.LocalPlayer.active
                    ? InfinityWorldSystem.GetClusterForPlayer(Main.LocalPlayer)
                    : null;

                if (localCluster == null || !TryApplyDungeonFromCluster(localCluster))
                {
                    Main.dungeonX = 0;
                    Main.dungeonY = 0;
                }
                return;
            }

            WorldCluster preferred = !Main.dedServ && Main.LocalPlayer != null && Main.LocalPlayer.active
                ? InfinityWorldSystem.GetClusterForPlayer(Main.LocalPlayer)
                : InfinityWorldSystem.GetPrimaryActiveCluster();

            if (preferred != null && TryApplyDungeonFromCluster(preferred))
                return;

            for (int i = 0; i < InfinityWorldSystem.Clusters.Length; i++)
            {
                WorldCluster c = InfinityWorldSystem.Clusters[i];
                if (c.Active && c != preferred && TryApplyDungeonFromCluster(c))
                    return;
            }

            Main.dungeonX = 0;
            Main.dungeonY = 0;
        }

        private static bool TryApplyDungeonFromCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active)
                return false;

            // O(1) lookup across distinct strips present in this cluster (works across wrap boundaries too)
            int lastCheckedStrip = -1;
            for (int offset = 0; offset < cluster.SliceCount; offset++)
            {
                int s = InfinityWorldSystem.GetStripId(cluster.GetGlobalSliceAtOffset(offset));
                if (s == lastCheckedStrip)
                    continue;
                lastCheckedStrip = s;

                if (!Metadata.TryGetValue(s, out StripMetadata meta) || !meta.HasDungeon)
                    continue;

                if (cluster.ContainsGlobalX(meta.DungeonGlobalX, margin: 40))
                {
                    Main.dungeonX = cluster.GlobalToLocalX(meta.DungeonGlobalX);
                    Main.dungeonY = Math.Clamp(meta.DungeonTileY, 50, InfinityWorldSystem.WindowHeight - 50);
                    return true;
                }
            }

            return false;
        }

        public static string GetFlavorDisplayName(StripFlavor flavor)
        {
            return flavor switch
            {
                StripFlavor.Drunk => "Drunk",
                StripFlavor.NotTheBees => "Not the Bees",
                StripFlavor.Celebration => "Celebrationmk10",
                StripFlavor.ForTheWorthy => "For the Worthy",
                StripFlavor.TheConstant => "The Constant",
                StripFlavor.NoTraps => "No Traps",
                StripFlavor.DontDigUp => "Don't Dig Up",
                StripFlavor.GetFixedBoi => "Get Fixed Boi",
                _ => string.Empty
            };
        }

        private static StripFlavor SanitizeFlavor(StripFlavor flavor)
        {
            return (byte)flavor <= (byte)StripFlavor.GetFixedBoi ? flavor : StripFlavor.Normal;
        }

        public static void SaveToTag(TagCompound tag)
        {
            var list = new List<TagCompound>(Metadata.Count);
            foreach (StripMetadata m in Metadata.Values)
            {
                var entry = new TagCompound
                {
                    ["StripId"] = m.StripId,
                    ["IsCrimson"] = m.IsCrimson,
                    ["Flavor"] = (byte)m.Flavor,
                    ["HasDungeon"] = m.HasDungeon,
                    ["DungeonGlobalX"] = m.DungeonGlobalX,
                    ["DungeonTileY"] = m.DungeonTileY
                };
                if (!string.IsNullOrEmpty(m.CustomName))
                    entry["CustomName"] = m.CustomName;
                if (m.Visuals != null)
                    entry["Visuals"] = m.Visuals.SaveToTag();
                if (m.AppliedAltarCount > 0)
                    entry["AppliedAltarCount"] = m.AppliedAltarCount;
                if (m.AppliedThoriumLodestoneSpawns > 0)
                    entry["AppliedThoriumLodestone"] = m.AppliedThoriumLodestoneSpawns;
                if (m.AppliedThoriumValadiumSpawns > 0)
                    entry["AppliedThoriumValadium"] = m.AppliedThoriumValadiumSpawns;
                if (m.AppliedThoriumIllumite)
                    entry["AppliedThoriumIllumite"] = true;
                list.Add(entry);
            }

            tag["StripMetadata"] = list;
        }

        public static void LoadFromTag(TagCompound tag)
        {
            Metadata.Clear();
            if (!tag.ContainsKey("StripMetadata"))
                return;

            foreach (TagCompound st in tag.GetList<TagCompound>("StripMetadata"))
            {
                int stripId = st.GetInt("StripId");
                if (stripId < 0 || stripId > InfinityWorldSystem.LastStripId)
                    continue;

                Metadata[stripId] = new StripMetadata
                {
                    StripId = stripId,
                    IsCrimson = st.GetBool("IsCrimson"),
                    Flavor = SanitizeFlavor((StripFlavor)st.GetByte("Flavor")),
                    HasDungeon = st.GetBool("HasDungeon"),
                    DungeonGlobalX = Math.Clamp(st.GetInt("DungeonGlobalX"), 50, InfinityWorldSystem.TotalWorldWidth - 50),
                    DungeonTileY = Math.Clamp(st.GetInt("DungeonTileY"), 50, InfinityWorldSystem.WindowHeight - 50),
                    CustomName = st.GetString("CustomName") ?? string.Empty,
                    Visuals = st.ContainsKey("Visuals") ? StripBiomeVisuals.LoadFromTag(st.GetCompound("Visuals")) : null,
                    AppliedAltarCount = st.ContainsKey("AppliedAltarCount") ? st.GetInt("AppliedAltarCount") : WorldGen.altarCount,
                    AppliedThoriumLodestoneSpawns = st.ContainsKey("AppliedThoriumLodestone") ? st.GetInt("AppliedThoriumLodestone") : ThoriumCompat.GetLodestoneSpawns(),
                    AppliedThoriumValadiumSpawns = st.ContainsKey("AppliedThoriumValadium") ? st.GetInt("AppliedThoriumValadium") : ThoriumCompat.GetValadiumSpawns(),
                    AppliedThoriumIllumite = st.ContainsKey("AppliedThoriumIllumite") ? st.GetBool("AppliedThoriumIllumite") : ThoriumCompat.IsIllumiteUnlocked()
                };
            }
            _visualsRevision++;
        }

        public static void WriteRegistry(BinaryWriter writer)
        {
            writer.Write(Metadata.Count);
            foreach (StripMetadata m in Metadata.Values)
            {
                writer.Write(m.StripId);
                writer.Write(m.IsCrimson);
                writer.Write((byte)m.Flavor);
                writer.Write(m.HasDungeon);
                writer.Write(m.DungeonGlobalX);
                writer.Write(m.DungeonTileY);
                writer.Write(m.CustomName ?? string.Empty);
                bool hasVisuals = m.Visuals != null;
                writer.Write(hasVisuals);
                if (hasVisuals)
                    m.Visuals.Write(writer);
            }
        }

        public static void ReadRegistry(BinaryReader reader)
        {
            Metadata.Clear();
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int stripId = reader.ReadInt32();
                bool isCrimson = reader.ReadBoolean();
                StripFlavor flavor = SanitizeFlavor((StripFlavor)reader.ReadByte());
                bool hasDungeon = reader.ReadBoolean();
                int dungeonX = Math.Clamp(reader.ReadInt32(), 50, InfinityWorldSystem.TotalWorldWidth - 50);
                int dungeonY = Math.Clamp(reader.ReadInt32(), 50, InfinityWorldSystem.WindowHeight - 50);
                string customName = reader.ReadString();
                StripBiomeVisuals visuals = reader.ReadBoolean() ? StripBiomeVisuals.Read(reader) : null;

                if (stripId < 0 || stripId > InfinityWorldSystem.LastStripId)
                    continue;

                Metadata[stripId] = new StripMetadata
                {
                    StripId = stripId,
                    IsCrimson = isCrimson,
                    Flavor = flavor,
                    HasDungeon = hasDungeon,
                    DungeonGlobalX = dungeonX,
                    DungeonTileY = dungeonY,
                    CustomName = customName ?? string.Empty,
                    Visuals = visuals
                };
            }
            _visualsRevision++;
        }
    }
}
