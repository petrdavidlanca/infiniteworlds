using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityStatsCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World | CommandType.Console;
        public override string Command => "infinity";
        public override string Usage => "/infinity [stats]";
        public override string Description => ModLocalization.Get("Commands.Stats.Description");

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (args.Length > 0 && !args[0].Equals("stats", StringComparison.OrdinalIgnoreCase))
            {
                caller.Reply(ModLocalization.Format("Commands.Stats.UnknownSubcommand", args[0], Usage), Color.OrangeRed);
                return;
            }

            var diag = InfinityWorldSystem.GetStorageDiagnostics();
            double diskMb = diag.TotalDiskBytes / (1024.0 * 1024.0);
            string sizeName = InfinityWorldSystem.WindowWidth switch
            {
                8400 => "8400x2400",
                6400 => "6400x1800",
                _ => "4200x1200"
            };
            string clusterMode = InfinityWorldSystem.IsSplitMode
                ? ModLocalization.Format("Commands.Stats.ModeSplit", InfinityWorldSystem.CountActiveClusters(), InfinityWorldSystem.MaxClusters)
                : ModLocalization.Format("Commands.Stats.ModeUnified", InfinityWorldSystem.MaxClusters);

            string progression = Main.hardMode
                ? (NPC.downedPlantBoss ? ModLocalization.Get("Commands.Stats.PostPlantera")
                    : NPC.downedMechBossAny ? ModLocalization.Get("Commands.Stats.PostMech")
                    : ModLocalization.Format("Commands.Stats.Hardmode", WorldGen.altarCount))
                : ModLocalization.Get("Commands.Stats.PreHardmode");

            caller.Reply(ModLocalization.Get("Commands.Stats.Header"), Color.Gold);
            caller.Reply(ModLocalization.Format("Commands.Stats.WorldSize", sizeName, $"{InfinityWorldSystem.TotalWorldWidth:N0}", $"{InfinityWorldSystem.LastStripId + 1:N0}"), Color.White);
            caller.Reply(ModLocalization.Format("Commands.Stats.GeneratedStrips", $"{diag.GeneratedStripsCount:N0}", $"{StripMetadataSystem.Count:N0}", $"{diag.SliceFileCount:N0}", $"{diskMb:F1}"), Color.White);
            caller.Reply(ModLocalization.Format("Commands.Stats.RamCache", diag.CachedSlices, diag.PendingWriteCount), Color.White);
            caller.Reply(ModLocalization.Format("Commands.Stats.MpMode", clusterMode), Color.LightSkyBlue);
            caller.Reply(ModLocalization.Format("Commands.Stats.Registries", GlobalPylonSystem.RegisteredPylons.Count, TownNpcRegistrySystem.RegisteredTownNpcs.Count), Color.LightSkyBlue);
            caller.Reply(ModLocalization.Format("Commands.Stats.Progression", progression), Color.MediumAquamarine);

            foreach (string line in InfinityWorldSystem.BuildActiveRegionsSummary())
                caller.Reply(line, Color.Silver);
        }
    }
}
