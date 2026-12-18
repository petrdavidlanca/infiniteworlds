using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityTeleportCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World | CommandType.Console;
        public override string Command => "tp";
        public override string Usage => "/tp <x | spawn | left | right | center> [tileY] [party]";
        public override string Description => ModLocalization.Get("Commands.Tp.Description");
        protected override bool RequireAdmin => true;

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (args.Length < 1)
            {
                caller.Reply(ModLocalization.Format("Messages.Usage", Usage), Color.Yellow);
                return;
            }

            if (!TryParseTargetGlobalX(args[0], out int targetGlobalX))
            {
                caller.Reply(ModLocalization.Format("Commands.Tp.InvalidX", args[0], Usage), Color.OrangeRed);
                return;
            }

            if (!TryParseOptionalArgs(args, out bool partyWarp, out int? explicitY, out string badArg))
            {
                caller.Reply(ModLocalization.Format("Commands.Tp.InvalidArg", badArg, Usage), Color.OrangeRed);
                return;
            }

            if (!InfinityWorldSystem.AllowNewContinentGeneration)
            {
                int targetStrip = InfinityWorldSystem.GetStripId(Math.Clamp(targetGlobalX, 0, InfinityWorldSystem.TotalWorldWidth - 1) / InfinityWorldSystem.SliceWidth);
                if (!InfinityWorldSystem.IsStripGeneratedOrOnDisk(targetStrip))
                {
                    caller.Reply(ModLocalization.Format("Commands.Tp.UngeneratedDisabled", targetStrip), Color.Orange);
                    return;
                }
            }

            int newWorldsNeeded = InfinityWorldSystem.CountNewWorldsRequiredForTeleport(targetGlobalX);

            if (Main.netMode == NetmodeID.Server && partyWarp)
            {
                if (newWorldsNeeded > 0)
                    InfinityWorldSystem.ScheduleDeferredTeleport(() => ExecuteServerPartyWarp(targetGlobalX, explicitY), newWorldsNeeded);
                else
                    ExecuteServerPartyWarp(targetGlobalX, explicitY);
                return;
            }

            Player player = caller.Player;
            if (player == null || !player.active)
            {
                caller.Reply(ModLocalization.Get("Commands.Tp.ConsoleHint"), Color.Yellow);
                return;
            }

            if (player.dead)
            {
                caller.Reply(ModLocalization.Get("Commands.Tp.MustBeAlive"), Color.OrangeRed);
                return;
            }

            int playerWhoAmI = player.whoAmI;
            if (Main.netMode == NetmodeID.Server)
            {
                if (newWorldsNeeded > 0)
                {
                    InfinityWorldSystem.ScheduleDeferredTeleport(() =>
                    {
                        Player p = Main.player[playerWhoAmI];
                        if (p != null && p.active && !p.dead)
                            ExecuteServerSoloWarp(caller, p, targetGlobalX, explicitY);
                    }, newWorldsNeeded);
                }
                else
                {
                    ExecuteServerSoloWarp(caller, player, targetGlobalX, explicitY);
                }
                return;
            }

            // Singleplayer
            if (newWorldsNeeded > 0)
            {
                InfinityWorldSystem.ScheduleDeferredTeleport(() =>
                {
                    Player p = Main.LocalPlayer;
                    if (p != null && p.active && !p.dead)
                        ExecuteSinglePlayerWarp(caller, p, targetGlobalX, explicitY);
                }, newWorldsNeeded);
            }
            else
            {
                ExecuteSinglePlayerWarp(caller, player, targetGlobalX, explicitY);
            }
        }

        private static void ExecuteSinglePlayerWarp(CommandCaller caller, Player player, int targetGlobalX, int? explicitY)
        {
            InfinityWorldSystem.EnsureGlobalXCentered(targetGlobalX);
            int spLocalX = Math.Clamp(InfinityWorldSystem.GlobalToLocalX(targetGlobalX), 50, InfinityWorldSystem.WindowWidth - 52);
            int spTargetY = explicitY ?? InfinityWorldSystem.FindSafeTeleportY(spLocalX);
            Vector2 spDest = InfinityWorldSystem.GetSafeTeleportPosition(spLocalX, player, spTargetY);

            InfinityWorldSystem.TeleportPlayerCleanly(player, spDest, TeleportationStyleID.RodOfDiscord);
            int actualGlobalX = InfinityWorldSystem.LocalToGlobalX(spLocalX);
            int stripId = InfinityWorldSystem.GetStripId(actualGlobalX / InfinityWorldSystem.SliceWidth);
            caller.Reply(ModLocalization.Format("Commands.Tp.SoloTeleported", $"{InfinityWorldSystem.ToDisplayX(actualGlobalX):N0}", spTargetY, stripId, string.Empty), Color.LightGreen);
        }

        private static bool TryParseTargetGlobalX(string raw, out int targetGlobalX)
        {
            string arg0 = raw.ToLowerInvariant();
            switch (arg0)
            {
                case "spawn":
                case "center":
                case "mid":
                    targetGlobalX = InfinityWorldSystem.GlobalSpawnX;
                    return true;
                case "left":
                case "west":
                    if (!InfinityWorldSystem.AllowNewContinentGeneration)
                    {
                        var (genStart, _) = InfinityWorldSystem.GetContiguousGeneratedSliceRange(InfinityWorldSystem.GlobalSpawnX / InfinityWorldSystem.SliceWidth);
                        targetGlobalX = genStart * InfinityWorldSystem.SliceWidth + 200;
                    }
                    else
                    {
                        targetGlobalX = 200;
                    }
                    return true;
                case "right":
                case "east":
                    if (!InfinityWorldSystem.AllowNewContinentGeneration)
                    {
                        var (_, genEnd) = InfinityWorldSystem.GetContiguousGeneratedSliceRange(InfinityWorldSystem.GlobalSpawnX / InfinityWorldSystem.SliceWidth);
                        targetGlobalX = genEnd * InfinityWorldSystem.SliceWidth - 200;
                    }
                    else
                    {
                        targetGlobalX = InfinityWorldSystem.TotalWorldWidth - 200;
                    }
                    return true;
                default:
                    if (!long.TryParse(arg0.Replace(",", "").Replace("_", ""), out long parsedDisplayX))
                    {
                        targetGlobalX = 0;
                        return false;
                    }
                    targetGlobalX = InfinityWorldSystem.FromDisplayX(parsedDisplayX);
                    return true;
            }
        }

        private static bool TryParseOptionalArgs(string[] args, out bool partyWarp, out int? explicitY, out string badArg)
        {
            partyWarp = false;
            explicitY = null;
            badArg = null;

            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "party" || a == "all")
                {
                    partyWarp = true;
                }
                else if (int.TryParse(a.Replace(",", "").Replace("_", ""), out int parsedY))
                {
                    explicitY = Math.Clamp(parsedY, 50, InfinityWorldSystem.WindowHeight - 50);
                }
                else
                {
                    badArg = args[i];
                    return false;
                }
            }

            return true;
        }

        private static void ExecuteServerPartyWarp(int targetGlobalX, int? explicitY)
        {
            InfinityWorldSystem.EnsureGlobalXCentered(targetGlobalX);
            int localX = Math.Clamp(InfinityWorldSystem.GlobalToLocalX(targetGlobalX), 50, InfinityWorldSystem.WindowWidth - 52);
            int targetY = explicitY ?? InfinityWorldSystem.FindSafeTeleportY(localX);

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active || p.dead)
                    continue;

                Vector2 dest = InfinityWorldSystem.GetSafeTeleportPosition(localX, p, targetY);
                InfinityWorldSystem.TeleportPlayerCleanly(p, dest, TeleportationStyleID.RodOfDiscord);
            }

            int actualGlobalX = InfinityWorldSystem.LocalToGlobalX(localX);
            int stripId = InfinityWorldSystem.GetStripId(actualGlobalX / InfinityWorldSystem.SliceWidth);
            InfinityWorldSystem.BroadcastLocalized(
                "Commands.Tp.PartyTeleported",
                Color.LightGreen,
                $"{InfinityWorldSystem.ToDisplayX(actualGlobalX):N0}",
                targetY,
                stripId);
        }

        private static void ExecuteServerSoloWarp(CommandCaller caller, Player p, int targetGlobalX, int? explicitY)
        {
            if (!InfinityWorldSystem.EnsureClusterForPlayer(p, targetGlobalX, out WorldCluster destCluster, out _, innerMargin: 120))
            {
                caller.Reply(ModLocalization.Format("Commands.Tp.AllOccupied", InfinityWorldSystem.MaxClusters), Color.Orange);
                return;
            }

            int localX = Math.Clamp(destCluster.GlobalToLocalX(targetGlobalX), destCluster.LocalStartX + 40, destCluster.LocalEndX - 42);
            int targetY = explicitY ?? InfinityWorldSystem.FindSafeTeleportY(localX);
            Vector2 destination = InfinityWorldSystem.GetSafeTeleportPosition(localX, p, targetY);

            InfinityWorldSystem.TeleportPlayerCleanly(p, destination, TeleportationStyleID.RodOfDiscord);
            int actualGlobalX = destCluster.LocalToGlobalX(localX);
            int stripId = InfinityWorldSystem.GetStripId(actualGlobalX / InfinityWorldSystem.SliceWidth);
            string regionSuffix = InfinityWorldSystem.IsSplitMode ? $" [R#{destCluster.Id + 1}]" : string.Empty;
            caller.Reply(ModLocalization.Format("Commands.Tp.SoloTeleported", $"{InfinityWorldSystem.ToDisplayX(actualGlobalX):N0}", targetY, stripId, regionSuffix), Color.LightGreen);
        }
    }
}
