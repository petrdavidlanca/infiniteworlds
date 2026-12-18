using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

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
    }

    public static class StripMetadataSystem
    {
        private static readonly Dictionary<int, StripMetadata> Metadata = new();

        public static IReadOnlyCollection<StripMetadata> AllStrips => Metadata.Values;
        public static int Count => Metadata.Count;

        public static void Clear()
        {
            Metadata.Clear();
        }

        public static bool TryGet(int stripId, out StripMetadata meta)
        {
            return Metadata.TryGetValue(stripId, out meta);
        }

        public static void BroadcastRegistry()
        {
            InfinityWorldSystem.BroadcastStripMetadata();
        }

        public static void RecordStrip(int stripId, bool isCrimson, StripFlavor flavor, bool hasDungeon, int dungeonGlobalX, int dungeonTileY, bool broadcast = true)
        {
            string existingName = Metadata.TryGetValue(stripId, out StripMetadata existing)
                ? existing.CustomName ?? string.Empty
                : string.Empty;

            Metadata[stripId] = new StripMetadata
            {
                StripId = stripId,
                IsCrimson = isCrimson,
                Flavor = SanitizeFlavor(flavor),
                HasDungeon = hasDungeon,
                DungeonGlobalX = Math.Clamp(dungeonGlobalX, 50, InfinityWorldSystem.TotalWorldWidth - 50),
                DungeonTileY = Math.Clamp(dungeonTileY, 50, InfinityWorldSystem.WindowHeight - 50),
                CustomName = existingName
            };

            if (broadcast && Main.netMode == NetmodeID.Server)
            {
                BroadcastRegistry();
            }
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
                    CustomName = st.GetString("CustomName") ?? string.Empty
                };
            }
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
                    CustomName = customName ?? string.Empty
                };
            }
        }
    }
}
