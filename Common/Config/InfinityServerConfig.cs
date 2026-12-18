using System.ComponentModel;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace infiniteworlds
{
    public class InfinityServerConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ServerSide;

        public static InfinityServerConfig Instance => ModContent.GetInstance<InfinityServerConfig>();

        [Header("WorldGeneration")]

        [DefaultValue(true)]
        public bool AllowNewContinentGeneration { get; set; } = true;

        [DefaultValue(false)]
        public bool LoopWorldEdges { get; set; } = false;

        [DefaultValue(0)]
        [Range(0, 100)]
        public int SpecialContinentChancePercent { get; set; } = 0;

        [DefaultValue(4)]
        [Range(0, 50)]
        public int IdleAutoPreGenRadiusStrips { get; set; } = 4;

        [DefaultValue(true)]
        public bool DeferStripGenDuringBoss { get; set; } = true;

        [Header("Multiplayer")]

        [DefaultValue(false)]
        public bool LargeWorldDenseClusters { get; set; } = false;

        [DefaultValue(true)]
        public bool RestrictAdminCommands { get; set; } = true;

        [DefaultValue(false)]
        public bool RegroupRequiresWormholePotion { get; set; } = false;

        public static bool UseDenseLargeClusters => Instance?.LargeWorldDenseClusters ?? false;

        public override bool AcceptClientChanges(ModConfig pendingConfig, int whoAmI, ref NetworkText message)
        {
            if (Main.netMode == NetmodeID.Server && !NetMessage.DoesPlayerSlotCountAsAHost(whoAmI))
            {
                message = ModLocalization.Network("Configs.InfinityServerConfig.HostOnlyError");
                return false;
            }
            return true;
        }

        public override void OnChanged()
        {
            InfinityWorldSystem.ApplyLiveClusterConfigChange();
        }
    }
}
