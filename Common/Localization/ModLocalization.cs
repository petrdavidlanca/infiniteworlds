using Terraria.Localization;

namespace infiniteworlds
{
    internal static class ModLocalization
    {
        private const string Prefix = "Mods.infiniteworlds.";

        public static string Key(string subKey) => Prefix + subKey;

        public static string Get(string subKey) => Language.GetTextValue(Prefix + subKey);

        public static string Format(string subKey, params object[] args) => Language.GetTextValue(Prefix + subKey, args);

        public static NetworkText Network(string subKey, params object[] args) => NetworkText.FromKey(Prefix + subKey, args);
    }
}
