using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityRegroupCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World;
        public override string Command => "regroup";
        public override string Usage => "/regroup [playerName | pull]";
        public override string Description => ModLocalization.Get("Commands.Regroup.Description");

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (Main.netMode == NetmodeID.SinglePlayer)
            {
                caller.Reply(ModLocalization.Get("Commands.Regroup.MpOnly"), Color.Yellow);
                return;
            }

            Player self = caller.Player;
            if (self == null || !self.active || self.dead)
            {
                caller.Reply(ModLocalization.Get("Commands.Regroup.MustBeAlive"), Color.OrangeRed);
                return;
            }

            var otherPlayers = CollectAliveTeammates(self.whoAmI);
            if (otherPlayers.Count == 0)
            {
                caller.Reply(ModLocalization.Get("Commands.Regroup.NoTeammates"), Color.Yellow);
                return;
            }

            if (args.Length >= 1 && (args[0].Equals("pull", StringComparison.OrdinalIgnoreCase) || args[0].Equals("all", StringComparison.OrdinalIgnoreCase)))
            {
                HandlePullParty(caller, self, otherPlayers);
                return;
            }

            bool requireWormhole = InfinityServerConfig.Instance?.RegroupRequiresWormholePotion ?? false;
            if (requireWormhole && !self.HasUnityPotion())
            {
                caller.Reply(ModLocalization.Get("Commands.Regroup.RequiresWormhole"), Color.Orange);
                return;
            }

            if (!TryResolveTarget(args, otherPlayers, out Player target, out string error))
            {
                caller.Reply(error, Color.OrangeRed);
                return;
            }

            if (requireWormhole)
            {
                self.TakeUnityPotion();
                if (Main.netMode == NetmodeID.Server)
                    InfinityWorldSystem.SendConsumeWormholePotion(self.whoAmI);
            }

            InfinityWorldSystem.TeleportPlayerCleanly(self, target.position, TeleportationStyleID.RecallPotion);
            InfinityWorldSystem.BroadcastLocalized("Commands.Regroup.RegroupedTo", Color.LightGreen, self.name, target.name);
        }

        private static List<Player> CollectAliveTeammates(int excludeWhoAmI)
        {
            var list = new List<Player>(8);
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (i == excludeWhoAmI)
                    continue;

                Player p = Main.player[i];
                if (p != null && p.active && !p.dead)
                    list.Add(p);
            }
            return list;
        }

        private static void HandlePullParty(CommandCaller caller, Player self, List<Player> otherPlayers)
        {
            if (!InfinityWorldSystem.IsAdminCaller(caller))
            {
                caller.Reply(ModLocalization.Get("Commands.Regroup.PullRestricted"), Color.OrangeRed);
                return;
            }

            foreach (Player teammate in otherPlayers)
                InfinityWorldSystem.TeleportPlayerCleanly(teammate, self.position, TeleportationStyleID.RecallPotion);

            InfinityWorldSystem.BroadcastLocalized("Commands.Regroup.PulledParty", Color.LightGreen, self.name, otherPlayers.Count);
        }

        private static bool TryResolveTarget(string[] args, List<Player> otherPlayers, out Player target, out string error)
        {
            target = null;
            error = string.Empty;

            if (args.Length >= 1)
            {
                string query = string.Join(" ", args).Trim();
                foreach (Player p in otherPlayers)
                {
                    if (p.name.Equals(query, StringComparison.OrdinalIgnoreCase))
                    {
                        target = p;
                        return true;
                    }
                }

                foreach (Player p in otherPlayers)
                {
                    if (p.name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        target = p;
                        return true;
                    }
                }

                error = ModLocalization.Format("Commands.Regroup.PlayerNotFound", query);
                return false;
            }

            if (otherPlayers.Count == 1)
            {
                target = otherPlayers[0];
                return true;
            }

            // Pick the teammate closest to the active group's GLOBAL horizontal center (works properly across Split Mode regions!)
            long sumGlobalX = 0;
            foreach (Player p in otherPlayers)
                sumGlobalX += InfinityWorldSystem.LocalToGlobalX((int)(p.Center.X / 16f));

            double avgGlobalX = (double)sumGlobalX / otherPlayers.Count;
            double bestDist = double.MaxValue;
            foreach (Player p in otherPlayers)
            {
                int gx = InfinityWorldSystem.LocalToGlobalX((int)(p.Center.X / 16f));
                double dist = Math.Abs(gx - avgGlobalX);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    target = p;
                }
            }

            return target != null;
        }
    }
}
