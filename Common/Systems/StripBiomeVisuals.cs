using System;
using System.IO;
using System.Reflection;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    /// <summary>
    /// Captures, persists, syncs, and applies all per-world biome background and style variations
    /// (all 13 surface/biome backgrounds, TreeTops, Forest tree styles, Cave/Ice/Jungle/Hell backgrounds,
    /// zone dividers, and Moon style) so each Infinite World strip has independent visuals customizable
    /// with Dryad items (World Globe, Tree Globe, Moon Globe).
    /// </summary>
    public sealed class StripBiomeVisuals
    {
        public const int SurfaceBgCount = 13;
        public const int TreeTopCount = 13;
        public const int StyleZoneCount = 4;
        public const int BoundaryCount = 3;

        private static readonly FieldInfo TreeTopsVariationsField = typeof(TreeTopsInfo)
            .GetField("_variations", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo BackgroundsFlashPowerField = typeof(BackgroundChangeFlashInfo)
            .GetField("_flashPower", BindingFlags.Instance | BindingFlags.NonPublic);

        // Indexed identically to WorldGen.setBG(index, style):
        // 0: treeBG1, 1: corruptBG, 2: jungleBG, 3: snowBG, 4: hallowBG, 5: crimsonBG,
        // 6: desertBG, 7: oceanBG, 8: mushroomBG, 9: underworldBG,
        // 10: treeBG2, 11: treeBG3, 12: treeBG4
        public int[] SurfaceBGs = new int[SurfaceBgCount];

        // WorldGen.TreeTops._variations (0..12 = TreeTopsInfo.AreaId.Forest1..Underworld)
        public int[] TreeTopVariations = new int[TreeTopCount];

        // Forest trunk styles & underground cave/biome background styles
        public int[] TreeStyle = new int[StyleZoneCount];
        public int[] CaveBackStyle = new int[StyleZoneCount];
        public int IceBackStyle;
        public int JungleBackStyle;
        public int HellBackStyle;
        public int MoonType;

        // Forest & cave horizontal zone dividers relative to this strip's left edge
        public int[] TreeRelX = new int[BoundaryCount];
        public int[] CaveBackRelX = new int[BoundaryCount];

        public static StripBiomeVisuals CaptureCurrent(int cropStartX = 0)
        {
            var v = new StripBiomeVisuals();
            v.CaptureSurfaceBGsFromLive();
            v.CaptureTreeTopsAndStylesFromLive();
            v.CaptureCaveStylesFromLive();
            v.MoonType = Main.moonType;

            int treeXLen = Math.Min(BoundaryCount, Main.treeX.Length);
            for (int i = 0; i < treeXLen; i++)
                v.TreeRelX[i] = Main.treeX[i] - cropStartX;

            int caveXLen = Math.Min(BoundaryCount, Main.caveBackX.Length);
            for (int i = 0; i < caveXLen; i++)
                v.CaveBackRelX[i] = Main.caveBackX[i] - cropStartX;

            return v;
        }

        public void CaptureSurfaceBGsFromLive()
        {
            SurfaceBGs[0] = WorldGen.treeBG1;
            SurfaceBGs[1] = WorldGen.corruptBG;
            SurfaceBGs[2] = WorldGen.jungleBG;
            SurfaceBGs[3] = WorldGen.snowBG;
            SurfaceBGs[4] = WorldGen.hallowBG;
            SurfaceBGs[5] = WorldGen.crimsonBG;
            SurfaceBGs[6] = WorldGen.desertBG;
            SurfaceBGs[7] = WorldGen.oceanBG;
            SurfaceBGs[8] = WorldGen.mushroomBG;
            SurfaceBGs[9] = WorldGen.underworldBG;
            SurfaceBGs[10] = WorldGen.treeBG2;
            SurfaceBGs[11] = WorldGen.treeBG3;
            SurfaceBGs[12] = WorldGen.treeBG4;
        }

        public void CaptureTreeTopsAndStylesFromLive()
        {
            if (WorldGen.TreeTops != null)
            {
                if (TreeTopsVariationsField?.GetValue(WorldGen.TreeTops) is int[] liveVars)
                {
                    int len = Math.Min(TreeTopCount, liveVars.Length);
                    Array.Copy(liveVars, TreeTopVariations, len);
                }
                else
                {
                    for (int i = 0; i < TreeTopCount; i++)
                        TreeTopVariations[i] = WorldGen.TreeTops.GetTreeStyle(i);
                }
            }

            int treeStyleLen = Math.Min(StyleZoneCount, Main.treeStyle.Length);
            for (int i = 0; i < treeStyleLen; i++)
                TreeStyle[i] = Main.treeStyle[i];
        }

        public void CaptureCaveStylesFromLive()
        {
            int caveStyleLen = Math.Min(StyleZoneCount, Main.caveBackStyle.Length);
            for (int i = 0; i < caveStyleLen; i++)
                CaveBackStyle[i] = Main.caveBackStyle[i];

            IceBackStyle = Main.iceBackStyle;
            JungleBackStyle = Main.jungleBackStyle;
            HellBackStyle = Main.hellBackStyle;
        }

        public void ApplyStyles(bool suppressFlash)
        {
            for (int i = 0; i < SurfaceBgCount; i++)
                WorldGen.setBG(i, SurfaceBGs[i]);

            if (WorldGen.TreeTops != null && TreeTopsVariationsField?.GetValue(WorldGen.TreeTops) is int[] liveVars)
            {
                int len = Math.Min(TreeTopCount, liveVars.Length);
                Array.Copy(TreeTopVariations, liveVars, len);
            }

            int treeStyleLen = Math.Min(StyleZoneCount, Main.treeStyle.Length);
            for (int i = 0; i < treeStyleLen; i++)
                Main.treeStyle[i] = TreeStyle[i];

            int caveStyleLen = Math.Min(StyleZoneCount, Main.caveBackStyle.Length);
            for (int i = 0; i < caveStyleLen; i++)
                Main.caveBackStyle[i] = CaveBackStyle[i];

            Main.iceBackStyle = IceBackStyle;
            Main.jungleBackStyle = JungleBackStyle;
            Main.hellBackStyle = HellBackStyle;
            Main.moonType = MoonType;

            if (!Main.dedServ && WorldGen.BackgroundsCache != null)
            {
                WorldGen.BackgroundsCache.UpdateCache();
                if (suppressFlash && BackgroundsFlashPowerField?.GetValue(WorldGen.BackgroundsCache) is float[] flashPowers)
                    Array.Clear(flashPowers, 0, flashPowers.Length);
            }
        }

        public void ApplyRawBounds()
        {
            int treeXLen = Math.Min(BoundaryCount, Main.treeX.Length);
            for (int i = 0; i < treeXLen; i++)
                Main.treeX[i] = TreeRelX[i];

            int caveXLen = Math.Min(BoundaryCount, Main.caveBackX.Length);
            for (int i = 0; i < caveXLen; i++)
                Main.caveBackX[i] = CaveBackRelX[i];
        }

        public void ApplyAnchoredBounds(int stripLocalOriginX)
        {
            int maxTileX = Main.maxTilesX;
            int treeXLen = Math.Min(BoundaryCount, Main.treeX.Length);
            for (int i = 0; i < treeXLen; i++)
                Main.treeX[i] = Math.Clamp(stripLocalOriginX + TreeRelX[i], 0, maxTileX);

            int caveXLen = Math.Min(BoundaryCount, Main.caveBackX.Length);
            for (int i = 0; i < caveXLen; i++)
                Main.caveBackX[i] = Math.Clamp(stripLocalOriginX + CaveBackRelX[i], 0, maxTileX);
        }

        public bool MatchesCurrentStyles()
        {
            if (WorldGen.treeBG1 != SurfaceBGs[0]
                || WorldGen.corruptBG != SurfaceBGs[1]
                || WorldGen.jungleBG != SurfaceBGs[2]
                || WorldGen.snowBG != SurfaceBGs[3]
                || WorldGen.hallowBG != SurfaceBGs[4]
                || WorldGen.crimsonBG != SurfaceBGs[5]
                || WorldGen.desertBG != SurfaceBGs[6]
                || WorldGen.oceanBG != SurfaceBGs[7]
                || WorldGen.mushroomBG != SurfaceBGs[8]
                || WorldGen.underworldBG != SurfaceBGs[9]
                || WorldGen.treeBG2 != SurfaceBGs[10]
                || WorldGen.treeBG3 != SurfaceBGs[11]
                || WorldGen.treeBG4 != SurfaceBGs[12])
                return false;

            if (Main.iceBackStyle != IceBackStyle
                || Main.jungleBackStyle != JungleBackStyle
                || Main.hellBackStyle != HellBackStyle
                || Main.moonType != MoonType)
                return false;

            int treeStyleLen = Math.Min(StyleZoneCount, Main.treeStyle.Length);
            for (int i = 0; i < treeStyleLen; i++)
                if (Main.treeStyle[i] != TreeStyle[i])
                    return false;

            int caveStyleLen = Math.Min(StyleZoneCount, Main.caveBackStyle.Length);
            for (int i = 0; i < caveStyleLen; i++)
                if (Main.caveBackStyle[i] != CaveBackStyle[i])
                    return false;

            if (WorldGen.TreeTops != null && TreeTopsVariationsField?.GetValue(WorldGen.TreeTops) is int[] liveVars)
            {
                int len = Math.Min(TreeTopCount, liveVars.Length);
                for (int i = 0; i < len; i++)
                    if (liveVars[i] != TreeTopVariations[i])
                        return false;
            }

            return true;
        }

        public TagCompound SaveToTag()
        {
            return new TagCompound
            {
                ["SurfaceBGs"] = (int[])SurfaceBGs.Clone(),
                ["TreeTops"] = (int[])TreeTopVariations.Clone(),
                ["TreeStyle"] = (int[])TreeStyle.Clone(),
                ["CaveBackStyle"] = (int[])CaveBackStyle.Clone(),
                ["IceBackStyle"] = IceBackStyle,
                ["JungleBackStyle"] = JungleBackStyle,
                ["HellBackStyle"] = HellBackStyle,
                ["MoonType"] = MoonType,
                ["TreeRelX"] = (int[])TreeRelX.Clone(),
                ["CaveBackRelX"] = (int[])CaveBackRelX.Clone()
            };
        }

        public static StripBiomeVisuals LoadFromTag(TagCompound tag)
        {
            if (tag == null)
                return null;

            var v = new StripBiomeVisuals
            {
                IceBackStyle = tag.GetInt("IceBackStyle"),
                JungleBackStyle = tag.GetInt("JungleBackStyle"),
                HellBackStyle = tag.GetInt("HellBackStyle"),
                MoonType = tag.GetInt("MoonType")
            };

            CopyIntArray(tag.GetIntArray("SurfaceBGs"), v.SurfaceBGs);
            CopyIntArray(tag.GetIntArray("TreeTops"), v.TreeTopVariations);
            CopyIntArray(tag.GetIntArray("TreeStyle"), v.TreeStyle);
            CopyIntArray(tag.GetIntArray("CaveBackStyle"), v.CaveBackStyle);
            CopyIntArray(tag.GetIntArray("TreeRelX"), v.TreeRelX);
            CopyIntArray(tag.GetIntArray("CaveBackRelX"), v.CaveBackRelX);
            return v;
        }

        public void Write(BinaryWriter writer)
        {
            WriteIntArray(writer, SurfaceBGs);
            WriteIntArray(writer, TreeTopVariations);
            WriteIntArray(writer, TreeStyle);
            WriteIntArray(writer, CaveBackStyle);
            writer.Write(IceBackStyle);
            writer.Write(JungleBackStyle);
            writer.Write(HellBackStyle);
            writer.Write(MoonType);
            WriteIntArray(writer, TreeRelX);
            WriteIntArray(writer, CaveBackRelX);
        }

        public static StripBiomeVisuals Read(BinaryReader reader)
        {
            var v = new StripBiomeVisuals();
            ReadIntArray(reader, v.SurfaceBGs);
            ReadIntArray(reader, v.TreeTopVariations);
            ReadIntArray(reader, v.TreeStyle);
            ReadIntArray(reader, v.CaveBackStyle);
            v.IceBackStyle = reader.ReadInt32();
            v.JungleBackStyle = reader.ReadInt32();
            v.HellBackStyle = reader.ReadInt32();
            v.MoonType = reader.ReadInt32();
            ReadIntArray(reader, v.TreeRelX);
            ReadIntArray(reader, v.CaveBackRelX);
            return v;
        }

        private static void CopyIntArray(int[] source, int[] dest)
        {
            if (source == null || source.Length == 0)
                return;
            Array.Copy(source, dest, Math.Min(source.Length, dest.Length));
        }

        private static void WriteIntArray(BinaryWriter writer, int[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
                writer.Write(arr[i]);
        }

        private static void ReadIntArray(BinaryReader reader, int[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
                arr[i] = reader.ReadInt32();
        }
    }
}
