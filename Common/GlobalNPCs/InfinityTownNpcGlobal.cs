using Terraria;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public class InfinityTownNpcGlobal : GlobalNPC
    {
        public override void OnKill(NPC npc)
        {
            TownNpcRegistrySystem.OnTownNpcKilled(npc);
        }
    }
}
