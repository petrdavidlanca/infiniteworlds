using System;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityGenCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World | CommandType.Console;
        public override string Command => "gen";
        public override string Usage => "/gen <strips | stop> [left | right]";
        public override string Description => ModLocalization.Get("Commands.Gen.Description");
        protected override bool RequireAdmin => true;

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (args.Length < 1)
            {
                caller.Reply(ModLocalization.Format("Messages.Usage", Usage), Color.Yellow);
                return;
            }

            if (args[0].Equals("stop", StringComparison.OrdinalIgnoreCase) || args[0].Equals("cancel", StringComparison.OrdinalIgnoreCase))
            {
                if (!InfinityWorldSystem.CancelPreGen(notify: true))
                    caller.Reply(ModLocalization.Get("Commands.Gen.NoTask"), Color.Yellow);
                return;
            }

            if (!InfinityWorldSystem.AllowNewContinentGeneration)
            {
                caller.Reply(ModLocalization.Get("Commands.Gen.Disabled"), Color.Orange);
                return;
            }

            if (!int.TryParse(args[0], out int strips) || strips < 1 || strips > 100)
            {
                caller.Reply(ModLocalization.Get("Commands.Gen.InvalidCount"), Color.OrangeRed);
                return;
            }

            bool includeLeft = true;
            bool includeRight = true;

            if (args.Length >= 2)
            {
                string dir = args[1].ToLowerInvariant();
                if (dir == "left" || dir == "west")
                    includeRight = false;
                else if (dir == "right" || dir == "east")
                    includeLeft = false;
                else
                {
                    caller.Reply(ModLocalization.Format("Commands.Gen.UnknownDir", args[1], Usage), Color.OrangeRed);
                    return;
                }
            }

            // Always anchor at world center (Spawn) so /gen expands outward from center,
            // filling the closest empty worlds first even if distant strips were generated via /tp.
            int centerGlobalX = InfinityWorldSystem.GlobalSpawnX;

            int queued = InfinityWorldSystem.QueuePreGenStrips(strips, includeLeft, includeRight, centerGlobalX, out int alreadyExisted, out int alreadyQueued);
            if (queued == 0)
            {
                if (alreadyQueued > 0)
                    caller.Reply(ModLocalization.Format("Commands.Gen.AlreadyQueued", alreadyQueued, alreadyExisted), Color.Yellow);
                else
                    caller.Reply(ModLocalization.Format("Commands.Gen.AlreadyGenerated", alreadyExisted), Color.LightGreen);
                return;
            }

            if (InfinityWorldSystem.TryGetMedianWorldGenSeconds(out double medianSeconds))
            {
                double estTotal = Math.Max(0.1, medianSeconds * queued);
                caller.Reply(ModLocalization.Format("Commands.Gen.QueuedWithEstimate", queued, alreadyExisted, $"{estTotal:F1}"), Color.LightSkyBlue);
            }
            else
            {
                caller.Reply(ModLocalization.Format("Commands.Gen.Queued", queued, alreadyExisted), Color.LightSkyBlue);
            }
        }
    }
}
