using System.ComponentModel;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace infiniteworlds
{
    public class InfinityClientConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ClientSide;

        public static InfinityClientConfig Instance => ModContent.GetInstance<InfinityClientConfig>();

        [Header("HUD")]

        [DefaultValue(false)]
        public bool ShowCoordsOnlyInInventory { get; set; } = false;
    }
}
