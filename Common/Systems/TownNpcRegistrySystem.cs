using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    public static class TownNpcRegistrySystem
    {
        public sealed class GlobalNpcRecord
        {
            public int NpcType;
            public string ModNpcFullName = string.Empty;
            public string GivenName = string.Empty;
            public int GlobalX;
            public int TileY;
            public bool Homeless = true;
            public int VariationIndex;
        }

        private static readonly Dictionary<int, GlobalNpcRecord> TownNpcRegistry = new();
        private static readonly HashSet<int> ActiveTownNpcTypesScratch = new();
        private static readonly IEntitySource RestoreNpcSource = new EntitySource_WorldGen();
        private static bool _isRestoringRegistryNpc;

        public static IReadOnlyCollection<GlobalNpcRecord> RegisteredTownNpcs => TownNpcRegistry.Values;

        public static void Load()
        {
            On_NPC.NewNPC += HookNewNpc;
        }

        public static void Unload()
        {
            On_NPC.NewNPC -= HookNewNpc;
            Clear();
        }

        public static void Clear()
        {
            TownNpcRegistry.Clear();
            ActiveTownNpcTypesScratch.Clear();
            _isRestoringRegistryNpc = false;
        }

        public static bool IsPersistentTownNpc(NPC npc)
        {
            if (npc == null || !npc.active || !npc.townNPC)
                return false;

            return npc.type != NPCID.OldMan
                && npc.type != NPCID.TravellingMerchant
                && npc.type != NPCID.SkeletonMerchant;
        }

        private static int GetLocalAnchorX(NPC npc)
        {
            return !npc.homeless && npc.homeTileX >= 0 && npc.homeTileY > 0
                ? npc.homeTileX
                : (int)(npc.Center.X / 16f);
        }

        private static void DespawnNpcAndSync(int npcIndex)
        {
            Main.npc[npcIndex].active = false;
            if (Main.netMode == NetmodeID.Server)
                NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, npcIndex);
        }

        private static int HookNewNpc(
            On_NPC.orig_NewNPC orig,
            IEntitySource source,
            int X,
            int Y,
            int Type,
            int Start,
            float ai0,
            float ai1,
            float ai2,
            float ai3,
            int Target)
        {
            // Prevent vanilla from spawning a duplicate Town NPC when that NPC is already alive in an unloaded strip
            if (InfinityWorldSystem.IsInfinityWorld
                && !InfinityWorldSystem.IsGeneratingStrip
                && !_isRestoringRegistryNpc
                && Main.netMode != NetmodeID.MultiplayerClient
                && source is EntitySource_SpawnNPC
                && TownNpcRegistry.ContainsKey(Type)
                && !NPC.AnyNPCs(Type))
            {
                return Main.maxNPCs;
            }

            return orig(source, X, Y, Type, Start, ai0, ai1, ai2, ai3, Target);
        }

        public static void OnTownNpcKilled(NPC npc)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || Main.netMode == NetmodeID.MultiplayerClient)
                return;

            if (!IsPersistentTownNpc(npc))
                return;

            if (TownNpcRegistry.Remove(npc.type) && Main.netMode == NetmodeID.Server)
            {
                BroadcastRegistry();
            }
        }

        public static bool CaptureActiveTownNpcsIntoRegistry()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip || Main.netMode == NetmodeID.MultiplayerClient)
                return false;

            bool changed = false;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!IsPersistentTownNpc(npc))
                    continue;

                bool hasHome = !npc.homeless && npc.homeTileX >= 0 && npc.homeTileY > 0;
                int localAnchorX = hasHome ? npc.homeTileX : (int)(npc.Center.X / 16f);
                WorldCluster owner = InfinityWorldSystem.GetClusterForLocalX(localAnchorX);
                if (owner == null || !owner.ContainsLocalX(localAnchorX))
                    continue;

                int anchorY = hasHome ? npc.homeTileY : (int)(npc.Center.Y / 16f);
                int globalX = Math.Clamp(owner.LocalToGlobalX(localAnchorX), 50, InfinityWorldSystem.TotalWorldWidth - 50);
                int tileY = Math.Clamp(anchorY, 50, InfinityWorldSystem.WindowHeight - 50);
                string givenName = npc.GivenName ?? string.Empty;
                string modFullName = npc.type >= NPCID.Count ? (npc.ModNPC?.FullName ?? string.Empty) : string.Empty;

                if (TownNpcRegistry.TryGetValue(npc.type, out GlobalNpcRecord existing))
                {
                    if (existing.GlobalX != globalX
                        || existing.TileY != tileY
                        || existing.Homeless != npc.homeless
                        || existing.GivenName != givenName
                        || existing.VariationIndex != npc.townNpcVariationIndex)
                    {
                        existing.GlobalX = globalX;
                        existing.TileY = tileY;
                        existing.Homeless = npc.homeless;
                        existing.GivenName = givenName;
                        existing.VariationIndex = npc.townNpcVariationIndex;
                        existing.ModNpcFullName = modFullName;
                        changed = true;
                    }
                }
                else
                {
                    TownNpcRegistry[npc.type] = new GlobalNpcRecord
                    {
                        NpcType = npc.type,
                        ModNpcFullName = modFullName,
                        GivenName = givenName,
                        GlobalX = globalX,
                        TileY = tileY,
                        Homeless = npc.homeless,
                        VariationIndex = npc.townNpcVariationIndex
                    };
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>
        /// Despawns Town NPCs inside <paramref name="cluster"/> whose anchor would exit the cluster's safe margin
        /// after a multi-slice shift, preventing them from crossing Split Mode dividers or landing off-window.
        /// </summary>
        public static void DespawnTownNpcsLeavingClusterAfterShift(WorldCluster cluster, int tileShift)
        {
            if (cluster == null || !cluster.Active)
                return;

            int minSafe = cluster.LocalStartX + InfinityWorldSystem.NpcActiveEdgeMargin;
            int maxSafe = cluster.LocalEndX - InfinityWorldSystem.NpcActiveEdgeMargin;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!IsPersistentTownNpc(npc))
                    continue;

                int localAnchorX = GetLocalAnchorX(npc);
                if (localAnchorX < cluster.LocalStartX || localAnchorX >= cluster.LocalEndX)
                    continue;

                int postShiftX = localAnchorX + tileShift;
                if (postShiftX < minSafe || postShiftX >= maxSafe)
                {
                    DespawnNpcAndSync(i);
                }
            }
        }

        public static void DespawnAllTownNpcsInCluster(WorldCluster cluster)
        {
            if (cluster == null)
                return;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!IsPersistentTownNpc(npc))
                    continue;

                int localAnchorX = GetLocalAnchorX(npc);
                if (localAnchorX >= cluster.LocalStartX && localAnchorX < cluster.LocalEndX)
                    DespawnNpcAndSync(i);
            }
        }

        public static void DespawnOutOfWindowTownNpcs(WorldCluster cluster = null, bool despawnAll = false)
        {
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!IsPersistentTownNpc(npc))
                    continue;

                bool outOfRange = despawnAll;
                if (!outOfRange)
                {
                    int localAnchorX = GetLocalAnchorX(npc);

                    if (cluster != null)
                    {
                        if (localAnchorX < cluster.LocalStartX || localAnchorX >= cluster.LocalEndX)
                            continue;

                        outOfRange = localAnchorX < cluster.LocalStartX + InfinityWorldSystem.NpcActiveEdgeMargin
                            || localAnchorX >= cluster.LocalEndX - InfinityWorldSystem.NpcActiveEdgeMargin;
                    }
                    else
                    {
                        WorldCluster owner = InfinityWorldSystem.GetClusterForLocalX(localAnchorX);
                        outOfRange = owner == null
                            || !owner.Active
                            || localAnchorX < owner.LocalStartX + InfinityWorldSystem.NpcActiveEdgeMargin
                            || localAnchorX >= owner.LocalEndX - InfinityWorldSystem.NpcActiveEdgeMargin;
                    }
                }

                if (outOfRange)
                    DespawnNpcAndSync(i);
            }
        }

        public static void SpawnRegisteredTownNpcsInAllClusters()
        {
            for (int i = 0; i < InfinityWorldSystem.Clusters.Length; i++)
            {
                WorldCluster c = InfinityWorldSystem.Clusters[i];
                if (c.Active)
                    SpawnRegisteredTownNpcsInCluster(c);
            }
        }

        public static void SpawnRegisteredTownNpcsInCluster(WorldCluster cluster)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient || cluster == null || !cluster.Active || TownNpcRegistry.Count == 0)
                return;

            // Single-pass active Town NPC set (O(1) lookup instead of O(R * maxNPCs))
            ActiveTownNpcTypesScratch.Clear();
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC activeNpc = Main.npc[i];
                if (activeNpc.active && activeNpc.townNPC)
                    ActiveTownNpcTypesScratch.Add(activeNpc.type);
            }

            _isRestoringRegistryNpc = true;
            try
            {
                foreach (GlobalNpcRecord rec in TownNpcRegistry.Values)
                {
                    if (!cluster.ContainsGlobalX(rec.GlobalX, InfinityWorldSystem.NpcSpawnEdgeMargin))
                        continue;

                    if (ActiveTownNpcTypesScratch.Contains(rec.NpcType))
                        continue;

                    int localX = cluster.GlobalToLocalX(rec.GlobalX);
                    // NPC.NewNPC places bottom-center at (X, Y), so homed NPCs spawn directly on their floor tileY
                    int spawnTileY = rec.Homeless
                        ? InfinityWorldSystem.FindSafeTeleportY(localX)
                        : Math.Clamp(rec.TileY, 50, InfinityWorldSystem.WindowHeight - 50);

                    int idx = NPC.NewNPC(RestoreNpcSource, localX * 16 + 8, spawnTileY * 16, rec.NpcType);
                    if (idx < 0 || idx >= Main.maxNPCs)
                        continue;

                    ActiveTownNpcTypesScratch.Add(rec.NpcType);

                    NPC npc = Main.npc[idx];
                    if (!string.IsNullOrEmpty(rec.GivenName))
                        npc.GivenName = rec.GivenName;

                    npc.townNpcVariationIndex = rec.VariationIndex;
                    npc.homeless = rec.Homeless;

                    if (!rec.Homeless)
                    {
                        npc.homeTileX = localX;
                        npc.homeTileY = Math.Clamp(rec.TileY, 50, InfinityWorldSystem.WindowHeight - 50);
                    }
                    else
                    {
                        npc.homeTileX = -1;
                        npc.homeTileY = -1;
                    }

                    if (Main.netMode == NetmodeID.Server)
                    {
                        NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, idx);
                        NetMessage.SendData(MessageID.UniqueTownNPCInfoSyncRequest, -1, -1, null, idx);
                        NetMessage.SendData(MessageID.NPCHome, -1, -1, null, idx, npc.homeTileX, npc.homeTileY, npc.homeless ? 1 : 2);
                    }
                }
            }
            finally
            {
                _isRestoringRegistryNpc = false;
                ActiveTownNpcTypesScratch.Clear();
            }
        }

        public static int CountRegisteredNpcsNear(int globalX, int tileY, int radiusX = 120, int radiusY = 67)
        {
            int count = 0;
            foreach (GlobalNpcRecord rec in TownNpcRegistry.Values)
            {
                if (Math.Abs(rec.GlobalX - globalX) <= radiusX && Math.Abs(rec.TileY - tileY) <= radiusY)
                    count++;
            }
            return count;
        }

        public static void SaveToTag(TagCompound tag)
        {
            var npcList = new List<TagCompound>(TownNpcRegistry.Count);
            foreach (GlobalNpcRecord rec in TownNpcRegistry.Values)
            {
                npcList.Add(new TagCompound
                {
                    ["NpcType"] = rec.NpcType,
                    ["ModNpcFullName"] = rec.ModNpcFullName ?? string.Empty,
                    ["GivenName"] = rec.GivenName ?? string.Empty,
                    ["GlobalX"] = rec.GlobalX,
                    ["TileY"] = rec.TileY,
                    ["Homeless"] = rec.Homeless,
                    ["VariationIndex"] = rec.VariationIndex
                });
            }

            tag["TownNpcRegistry"] = npcList;
        }

        public static void LoadFromTag(TagCompound tag)
        {
            TownNpcRegistry.Clear();
            foreach (TagCompound nt in tag.GetList<TagCompound>("TownNpcRegistry"))
            {
                string modFullName = nt.GetString("ModNpcFullName") ?? string.Empty;
                int npcType = nt.GetInt("NpcType");

                if (!string.IsNullOrEmpty(modFullName))
                {
                    if (!ModContent.TryFind<ModNPC>(modFullName, out ModNPC modNpc))
                        continue;
                    npcType = modNpc.Type;
                }
                else if (npcType <= 0 || npcType >= NPCLoader.NPCCount)
                {
                    continue;
                }

                TownNpcRegistry[npcType] = new GlobalNpcRecord
                {
                    NpcType = npcType,
                    ModNpcFullName = modFullName,
                    GivenName = nt.GetString("GivenName") ?? string.Empty,
                    GlobalX = Math.Clamp(nt.GetInt("GlobalX"), 50, InfinityWorldSystem.TotalWorldWidth - 50),
                    TileY = Math.Clamp(nt.GetInt("TileY"), 50, InfinityWorldSystem.WindowHeight - 50),
                    Homeless = nt.GetBool("Homeless"),
                    VariationIndex = nt.GetInt("VariationIndex")
                };
            }
        }

        public static void WriteRegistry(BinaryWriter writer)
        {
            writer.Write(TownNpcRegistry.Count);
            foreach (GlobalNpcRecord rec in TownNpcRegistry.Values)
            {
                writer.Write(rec.NpcType);
                writer.Write(rec.GivenName ?? string.Empty);
                writer.Write(rec.GlobalX);
                writer.Write(rec.TileY);
                writer.Write(rec.Homeless);
                writer.Write(rec.VariationIndex);
            }
        }

        public static void ReadRegistry(BinaryReader reader)
        {
            TownNpcRegistry.Clear();
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int npcType = reader.ReadInt32();
                string givenName = reader.ReadString();
                int globalX = reader.ReadInt32();
                int tileY = reader.ReadInt32();
                bool homeless = reader.ReadBoolean();
                int variation = reader.ReadInt32();

                if (npcType <= 0 || npcType >= NPCLoader.NPCCount)
                    continue;

                TownNpcRegistry[npcType] = new GlobalNpcRecord
                {
                    NpcType = npcType,
                    ModNpcFullName = npcType >= NPCID.Count ? (ModContent.GetModNPC(npcType)?.FullName ?? string.Empty) : string.Empty,
                    GivenName = givenName,
                    GlobalX = Math.Clamp(globalX, 50, InfinityWorldSystem.TotalWorldWidth - 50),
                    TileY = Math.Clamp(tileY, 50, InfinityWorldSystem.WindowHeight - 50),
                    Homeless = homeless,
                    VariationIndex = variation
                };
            }
        }

        public static void BroadcastRegistry()
        {
            InfinityWorldSystem.BroadcastTownNpcRegistry();
        }
    }
}
