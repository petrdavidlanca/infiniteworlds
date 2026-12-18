using System;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityNamePylonCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World;
        public override string Command => "namepylon";
        public override string Usage => "/namepylon <label | clear>";
        public override string Description => ModLocalization.Get("Commands.NamePylon.Description");

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (args.Length < 1)
            {
                caller.Reply(ModLocalization.Format("Messages.Usage", Usage), Color.Yellow);
                return;
            }

            bool isClear = args.Length == 1 && args[0].Equals("clear", StringComparison.OrdinalIgnoreCase);
            string label = isClear ? string.Empty : string.Join(" ", args).Trim();

            if (!isClear && string.IsNullOrWhiteSpace(label))
            {
                caller.Reply(ModLocalization.Format("Commands.NamePylon.EmptyLabel", Usage), Color.OrangeRed);
                return;
            }

            if (GlobalPylonSystem.TryRenameNearestPylon(caller.Player, label, out string reply))
                caller.Reply(reply, Color.LightGreen);
            else
                caller.Reply(reply, Color.OrangeRed);
        }
    }
}
