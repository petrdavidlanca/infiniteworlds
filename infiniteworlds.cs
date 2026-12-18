using System.IO;
using Terraria.ModLoader;

namespace infiniteworlds
{
#pragma warning disable CS8981
    public class infiniteworlds : Mod
#pragma warning restore CS8981
    {
        public override void HandlePacket(BinaryReader reader, int whoAmI)
        {
            InfinityWorldSystem.HandlePacket(reader, whoAmI);
        }
    }
}
