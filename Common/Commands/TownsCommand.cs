using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityTownsCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World | CommandType.Console;
        public override string Command => "towns";
        public override string Usage => "/towns [pylons | npcs | clusters]";
        public override string Description => ModLocalization.Get("Commands.Towns.Description");

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            bool showPylons = true;
            bool showNpcs = true;
            bool showClusters = InfinityWorldSystem.IsSplitMode;

            if (args.Length >= 1)
            {
                string filter = args[0].ToLowerInvariant();
                if (filter == "pylons" || filter == "pylon")
                {
                    showNpcs = false;
                    showClusters = false;
                }
                else if (filter == "npcs" || filter == "npc")
                {
                    showPylons = false;
                    showClusters = false;
                }
                else if (filter == "clusters" || filter == "cluster" || filter == "regions" || filter == "region")
                {
                    showPylons = false;
                    showNpcs = false;
                    showClusters = true;
                }
                else
                {
                    caller.Reply(ModLocalization.Format("Commands.Towns.UnknownFilter", args[0], Usage), Color.OrangeRed);
                    return;
                }
            }

            bool printedAnything = false;

            if (showClusters)
            {
                printedAnything = true;
                string mode = InfinityWorldSystem.IsSplitMode
                    ? ModLocalization.Format("Commands.Stats.ModeSplit", InfinityWorldSystem.CountActiveClusters(), InfinityWorldSystem.MaxClusters)
                    : ModLocalization.Format("Commands.Stats.ModeUnified", InfinityWorldSystem.MaxClusters);
                caller.Reply(ModLocalization.Format("Commands.Towns.RegionsHeader", mode), Color.Gold);
                foreach (string line in InfinityWorldSystem.BuildActiveRegionsSummary())
                    caller.Reply(line, Color.White);
            }

            if (showPylons)
            {
                printedAnything |= PrintPylons(caller, onlyPylons: !showNpcs && !showClusters);
            }

            if (showNpcs)
            {
                printedAnything |= PrintTownNpcs(caller, onlyNpcs: !showPylons && !showClusters);
            }

            if (!printedAnything && showPylons && showNpcs)
            {
                caller.Reply(ModLocalization.Get("Commands.Towns.NothingRegistered"), Color.Yellow);
            }
        }

        private static bool PrintPylons(CommandCaller caller, bool onlyPylons)
        {
            var pylons = new List<GlobalPylonSystem.GlobalPylonRecord>(GlobalPylonSystem.RegisteredPylons);
            if (pylons.Count == 0)
            {
                if (onlyPylons)
                    caller.Reply(ModLocalization.Get("Commands.Towns.NoPylons"), Color.Yellow);
                return false;
            }

            string loadedText = ModLocalization.Get("Commands.Towns.Loaded");
            string unloadedText = ModLocalization.Get("Commands.Towns.Unloaded");

            pylons.Sort((a, b) => a.GlobalTileX.CompareTo(b.GlobalTileX));
            caller.Reply(ModLocalization.Format("Commands.Towns.PylonsHeader", pylons.Count), Color.MediumAquamarine);
            foreach (var rec in pylons)
            {
                string name = GlobalPylonSystem.GetPylonDisplayName(rec);
                int stripId = InfinityWorldSystem.GetStripId(rec.GlobalTileX / InfinityWorldSystem.SliceWidth);
                WorldCluster loadedCluster = InfinityWorldSystem.GetClusterForGlobalX(rec.GlobalTileX, margin: 10);
                string status = loadedCluster != null
                    ? (InfinityWorldSystem.IsSplitMode ? $"{loadedText} R#{loadedCluster.Id + 1}" : loadedText)
                    : unloadedText;
                int nearbyNpcs = TownNpcRegistrySystem.CountRegisteredNpcsNear(rec.GlobalTileX, rec.TileY);

                caller.Reply(
                    $"  {name}  |  X: {InfinityWorldSystem.ToDisplayX(rec.GlobalTileX):N0}, Y: {rec.TileY} (#{stripId})  |  {nearbyNpcs} NPC  |  [{status}]",
                    Color.White);
            }
            return true;
        }

        private static bool PrintTownNpcs(CommandCaller caller, bool onlyNpcs)
        {
            var npcs = new List<TownNpcRegistrySystem.GlobalNpcRecord>(TownNpcRegistrySystem.RegisteredTownNpcs);
            if (npcs.Count == 0)
            {
                if (onlyNpcs)
                    caller.Reply(ModLocalization.Get("Commands.Towns.NoNpcs"), Color.Yellow);
                return false;
            }

            string loadedText = ModLocalization.Get("Commands.Towns.Loaded");
            string unloadedText = ModLocalization.Get("Commands.Towns.Unloaded");
            string homelessText = ModLocalization.Get("Commands.Towns.Homeless");

            npcs.Sort((a, b) => a.GlobalX.CompareTo(b.GlobalX));
            caller.Reply(ModLocalization.Format("Commands.Towns.NpcsHeader", npcs.Count), Color.LightSkyBlue);
            foreach (var rec in npcs)
            {
                string typeName = Lang.GetNPCNameValue(rec.NpcType);
                string displayName = string.IsNullOrEmpty(rec.GivenName) ? typeName : $"{rec.GivenName} ({typeName})";
                int stripId = InfinityWorldSystem.GetStripId(rec.GlobalX / InfinityWorldSystem.SliceWidth);
                WorldCluster loadedCluster = NPC.AnyNPCs(rec.NpcType)
                    ? InfinityWorldSystem.GetClusterForGlobalX(rec.GlobalX)
                    : null;
                string status = loadedCluster != null
                    ? (InfinityWorldSystem.IsSplitMode ? $"{loadedText} R#{loadedCluster.Id + 1}" : loadedText)
                    : unloadedText;
                string homeText = rec.Homeless ? homelessText : ModLocalization.Format("Commands.Towns.HomeY", rec.TileY);

                caller.Reply(
                    $"  {displayName}  |  X: {InfinityWorldSystem.ToDisplayX(rec.GlobalX):N0} (#{stripId})  |  {homeText}  |  [{status}]",
                    Color.White);
            }
            return true;
        }
    }
}
