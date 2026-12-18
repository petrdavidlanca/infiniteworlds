using System;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityNameWorldCommand : InfinityCommandBase
    {
        public override CommandType Type => CommandType.World;
        public override string Command => "nameworld";
        public override string Usage => "/nameworld <name | clear>";
        public override string Description => ModLocalization.Get("Commands.NameWorld.Description");

        protected override void Execute(CommandCaller caller, string input, string[] args)
        {
            if (args.Length < 1)
            {
                caller.Reply(ModLocalization.Format("Messages.Usage", Usage), Color.Yellow);
                return;
            }

            bool isClear = args.Length == 1 && args[0].Equals("clear", StringComparison.OrdinalIgnoreCase);
            string name = isClear ? string.Empty : string.Join(" ", args).Trim();

            if (!isClear && string.IsNullOrWhiteSpace(name))
            {
                caller.Reply(ModLocalization.Format("Commands.NameWorld.EmptyName", Usage), Color.OrangeRed);
                return;
            }

            if (StripMetadataSystem.TryRenameCurrentWorld(caller.Player, name, out string reply))
                caller.Reply(reply, Color.LightGreen);
            else
                caller.Reply(reply, Color.OrangeRed);
        }
    }
}
