using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Shared base class for Infinite Worlds commands providing consistent world and admin checks.
    /// </summary>
    public abstract class InfinityCommandBase : ModCommand
    {
        protected virtual bool RequireAdmin => false;

        public sealed override void Action(CommandCaller caller, string input, string[] args)
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
            {
                caller.Reply(ModLocalization.Get("Messages.OnlyInfiniteWorld"), Color.OrangeRed);
                return;
            }

            if (RequireAdmin && !InfinityWorldSystem.IsAdminCaller(caller))
            {
                caller.Reply(ModLocalization.Format("Messages.AdminRestricted", Command), Color.OrangeRed);
                return;
            }

            Execute(caller, input, args);
        }

        protected abstract void Execute(CommandCaller caller, string input, string[] args);
    }
}
