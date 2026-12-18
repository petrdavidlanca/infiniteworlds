using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Light;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // Terraria.Lighting
        private static readonly FieldInfo LightingNewEngineField = typeof(Lighting).GetField("NewEngine", PrivateStatic);
        private static readonly FieldInfo LightingLegacyEngineField = typeof(Lighting).GetField("LegacyEngine", PrivateStatic);

        // Terraria.Graphics.Light.LightingEngine (Color / White modern lighting)
        private static readonly FieldInfo EngineActiveAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", PrivateInstance);
        private static readonly FieldInfo EngineWorkingAreaField = typeof(LightingEngine).GetField("_workingProcessedArea", PrivateInstance);
        private static readonly FieldInfo EnginePerFrameLightsField = typeof(LightingEngine).GetField("_perFrameLights", PrivateInstance);
        private static readonly Type PerFrameLightType = typeof(LightingEngine).GetNestedType("PerFrameLight", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo PerFrameLightPosField = PerFrameLightType?.GetField("Position", PrivateInstance);

        // Terraria.Graphics.Light.LegacyLighting (Retro / Trippy lighting)
        private static readonly FieldInfo LegacyMinXField = typeof(LegacyLighting).GetField("_minX", PrivateInstance);
        private static readonly FieldInfo LegacyMaxXField = typeof(LegacyLighting).GetField("_maxX", PrivateInstance);
        private static readonly FieldInfo LegacyScrXField = typeof(LegacyLighting).GetField("_scrX", PrivateInstance);
        private static readonly FieldInfo LegacyReqLeftField = typeof(LegacyLighting).GetField("_requestedRectLeft", PrivateInstance);
        private static readonly FieldInfo LegacyReqRightField = typeof(LegacyLighting).GetField("_requestedRectRight", PrivateInstance);
        private static readonly FieldInfo LegacyExpLeftField = typeof(LegacyLighting).GetField("_expandedRectLeft", PrivateInstance);
        private static readonly FieldInfo LegacyExpRightField = typeof(LegacyLighting).GetField("_expandedRectRight", PrivateInstance);
        private static readonly FieldInfo LegacyMinBoundAreaField = typeof(LegacyLighting).GetField("_minBoundArea", PrivateInstance);
        private static readonly FieldInfo LegacyReqAreaField = typeof(LegacyLighting).GetField("_requestedArea", PrivateInstance);
        private static readonly FieldInfo LegacyExpAreaField = typeof(LegacyLighting).GetField("_expandedArea", PrivateInstance);
        private static readonly FieldInfo LegacyOffScreen2AreaField = typeof(LegacyLighting).GetField("_offScreenTiles2ExpandedArea", PrivateInstance);
        private static readonly FieldInfo LegacyTempLightsField = typeof(LegacyLighting).GetField("_tempLights", PrivateInstance);
        private static readonly Type LegacyRectAreaType = typeof(LegacyLighting).GetNestedType("RectArea", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo LegacyRectLeftField = LegacyRectAreaType?.GetField("Left", PrivateInstance);
        private static readonly FieldInfo LegacyRectRightField = LegacyRectAreaType?.GetField("Right", PrivateInstance);

        // Terraria.GameContent.Liquid.LiquidRenderer
        private static readonly FieldInfo LiquidDrawAreaField = typeof(LiquidRenderer).GetField("_drawArea", PrivateInstance);

        // Terraria.GameContent.Drawing.TileDrawing
        private static readonly FieldInfo TileSpecialsCountField = typeof(TileDrawing).GetField("_specialsCount", PrivateInstance);
        private static readonly FieldInfo TileSpecialPositionsField = typeof(TileDrawing).GetField("_specialPositions", PrivateInstance);
        private static readonly FieldInfo TileSpecialTilesCountField = typeof(TileDrawing).GetField("_specialTilesCount", PrivateInstance);
        private static readonly FieldInfo TileSpecialTileXField = typeof(TileDrawing).GetField("_specialTileX", PrivateInstance);
        private static readonly FieldInfo TileSpecialTileYField = typeof(TileDrawing).GetField("_specialTileY", PrivateInstance);
        private static readonly FieldInfo TileVineRootsField = typeof(TileDrawing).GetField("_vineRootsPositions", PrivateInstance);
        private static readonly FieldInfo TileReverseVineRootsField = typeof(TileDrawing).GetField("_reverseVineRootsPositions", PrivateInstance);
        private static readonly FieldInfo[] TilePositionDictFields = new[]
        {
            typeof(TileDrawing).GetField("_chestPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_displayDollTileEntityPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_hatRackTileEntityPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_trainingDummyTileEntityPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_itemFrameTileEntityPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_foodPlatterTileEntityPositions", PrivateInstance),
            typeof(TileDrawing).GetField("_weaponRackTileEntityPositions", PrivateInstance)
        };

        // Terraria.WaterfallManager
        private static readonly FieldInfo WaterfallCurrentMaxField = typeof(WaterfallManager).GetField("currentMax", PrivateInstance);
        private static readonly FieldInfo WaterfallArrayField = typeof(WaterfallManager).GetField("waterfalls", PrivateInstance);
        private static readonly Type WaterfallDataType = typeof(WaterfallManager).GetNestedType("WaterfallData", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo WaterfallDataXField = WaterfallDataType?.GetField("x", PrivateInstance);

        // Reusable scratch buffers to minimize per-shift allocations
        private static readonly List<(Point Key, int Val)> TileDictScratch = new(64);
        private static readonly List<(Point16 Key, object Val)> LegacyLightsScratch = new(128);
        private static bool _loggedVisualShiftWarning;

        // Continuous camera-X accumulator so Surface & Underworld parallax backgrounds never jump on treadmill shifts
        private static double _bgParallaxOffsetPixels;

        private static void LoadVisualShiftHooks()
        {
            On_Main.DrawSurfaceBG += HookDrawSurfaceBG;
            On_Main.DrawUnderworldBackground += HookDrawUnderworldBackground;
        }

        private static void UnloadVisualShiftHooks()
        {
            On_Main.DrawSurfaceBG -= HookDrawSurfaceBG;
            On_Main.DrawUnderworldBackground -= HookDrawUnderworldBackground;
            _bgParallaxOffsetPixels = 0.0;
            _loggedVisualShiftWarning = false;
            TileDictScratch.Clear();
            LegacyLightsScratch.Clear();
        }

        private static void ResetBackgroundParallaxOffset()
        {
            _bgParallaxOffsetPixels = 0.0;
        }

        private static void HookDrawSurfaceBG(On_Main.orig_DrawSurfaceBG orig, Main self)
        {
            if (!IsInfinityWorld || Main.gameMenu || _bgParallaxOffsetPixels == 0.0)
            {
                orig(self);
                return;
            }

            float savedScreenX = Main.screenPosition.X;
            Main.screenPosition.X = (float)(savedScreenX + _bgParallaxOffsetPixels);
            try
            {
                orig(self);
            }
            finally
            {
                Main.screenPosition.X = savedScreenX;
            }
        }

        private static void HookDrawUnderworldBackground(On_Main.orig_DrawUnderworldBackground orig, Main self, bool flat)
        {
            if (!IsInfinityWorld || Main.gameMenu || _bgParallaxOffsetPixels == 0.0)
            {
                orig(self, flat);
                return;
            }

            float savedScreenX = Main.screenPosition.X;
            Main.screenPosition.X = (float)(savedScreenX + _bgParallaxOffsetPixels);
            try
            {
                orig(self, flat);
            }
            finally
            {
                Main.screenPosition.X = savedScreenX;
            }
        }

        /// <summary>
        /// Shifts all client-side cached render targets, active lightmap bounds, liquid draw area, special tile caches,
        /// waterfalls, and world-space visual effects in lockstep with a treadmill shift so there is zero
        /// black flash, background parallax jump, or out-of-bounds renderer crash.
        /// </summary>
        private static void ShiftClientVisualState(int dxTiles, float dxPixels, float minPixX, float maxPixX)
        {
            if (Main.dedServ)
                return;

            _bgParallaxOffsetPixels -= dxPixels;

            int minTileX = Math.Clamp((int)(minPixX / 16f), 1, WindowWidth - 2);
            int maxTileX = Math.Clamp((int)(maxPixX / 16f), minTileX + 1, WindowWidth - 1);

            // 1. Shift cached GPU render-target world anchors so tileTarget/wallTarget/waterTarget/blackTarget
            // stay pixel-locked to Main.screenPosition without triggering a dark target rebuild frame.
            Main.sceneTilePos.X += dxPixels;
            Main.sceneTile2Pos.X += dxPixels;
            Main.sceneWallPos.X += dxPixels;
            Main.sceneWaterPos.X += dxPixels;
            Main.sceneBackgroundPos.X += dxPixels;
            Main.mapFullscreenPos.X += dxTiles;

            // 2. Shift ONLY the currently active lighting engine so Lighting.GetColor never falls outside
            // processed bounds (which otherwise returns pure black for 1-4 frames).
            if (Lighting.NotRetro)
                ShiftModernLightingEngine(dxTiles);
            else
                ShiftLegacyLightingEngine(dxTiles, minTileX, maxTileX);

            // 3. Shift cached liquid rendering area so water/lava surfaces don't blink out for 1 frame.
            ShiftLiquidRenderer(dxTiles);

            // 4. Shift and bounds-compact TileDrawing's cached special-tile lists so PostDrawTiles stays aligned and safe.
            ShiftTileDrawingCaches(dxTiles, minTileX, maxTileX);

            // 5. Shift and bounds-compact active waterfalls (WaterfallManager.DrawWaterfall indexes Main.tile without X bounds checks).
            ShiftWaterfalls(dxTiles, minTileX, maxTileX);

            // 6. Shift world-space rain, combat text, and item pickup popups.
            ShiftWorldParticles(dxPixels, minPixX, maxPixX);
        }

        private static void LogVisualShiftErrorOnce(string context, Exception ex)
        {
            if (_loggedVisualShiftWarning)
                return;

            _loggedVisualShiftWarning = true;
            ModContent.GetInstance<infiniteworlds>()?.Logger.Warn($"VisualShift reflection warning in {context}: {ex.Message}");
        }

        private static void ShiftModernLightingEngine(int dxTiles)
        {
            try
            {
                object engine = LightingNewEngineField?.GetValue(null);
                if (engine == null)
                    return;

                if (EngineActiveAreaField?.GetValue(engine) is Rectangle activeArea && activeArea.Width > 0 && activeArea.Height > 0)
                {
                    activeArea.X += dxTiles;
                    EngineActiveAreaField.SetValue(engine, activeArea);
                }

                if (EngineWorkingAreaField?.GetValue(engine) is Rectangle workingArea && workingArea.Width > 0 && workingArea.Height > 0)
                {
                    workingArea.X += dxTiles;
                    EngineWorkingAreaField.SetValue(engine, workingArea);
                }

                if (EnginePerFrameLightsField?.GetValue(engine) is IList lights && PerFrameLightPosField != null)
                {
                    for (int i = 0; i < lights.Count; i++)
                    {
                        object entry = lights[i];
                        if (entry == null)
                            continue;

                        Point pos = (Point)PerFrameLightPosField.GetValue(entry);
                        pos.X += dxTiles;
                        PerFrameLightPosField.SetValue(entry, pos);
                        lights[i] = entry;
                    }
                }
            }
            catch (Exception ex)
            {
                LogVisualShiftErrorOnce(nameof(ShiftModernLightingEngine), ex);
            }
        }

        private static void ShiftLegacyLightingEngine(int dxTiles, int minTileX, int maxTileX)
        {
            try
            {
                object legacy = LightingLegacyEngineField?.GetValue(null);
                if (legacy == null)
                    return;

                ShiftIntField(legacy, LegacyMinXField, dxTiles);
                ShiftIntField(legacy, LegacyMaxXField, dxTiles);
                ShiftIntField(legacy, LegacyScrXField, dxTiles);
                ShiftIntField(legacy, LegacyReqLeftField, dxTiles);
                ShiftIntField(legacy, LegacyReqRightField, dxTiles);
                ShiftIntField(legacy, LegacyExpLeftField, dxTiles);
                ShiftIntField(legacy, LegacyExpRightField, dxTiles);

                ShiftLegacyRectAreaField(legacy, LegacyMinBoundAreaField, dxTiles);
                ShiftLegacyRectAreaField(legacy, LegacyReqAreaField, dxTiles);
                ShiftLegacyRectAreaField(legacy, LegacyExpAreaField, dxTiles);
                ShiftLegacyRectAreaField(legacy, LegacyOffScreen2AreaField, dxTiles);

                if (LegacyTempLightsField?.GetValue(legacy) is IDictionary tempLights && tempLights.Count > 0)
                {
                    LegacyLightsScratch.Clear();
                    foreach (DictionaryEntry de in tempLights)
                    {
                        if (de.Key is Point16 pt)
                        {
                            int newX = pt.X + dxTiles;
                            if (newX >= minTileX && newX < maxTileX)
                                LegacyLightsScratch.Add((new Point16((short)newX, pt.Y), de.Value));
                        }
                    }

                    tempLights.Clear();
                    for (int i = 0; i < LegacyLightsScratch.Count; i++)
                        tempLights[LegacyLightsScratch[i].Key] = LegacyLightsScratch[i].Val;
                    LegacyLightsScratch.Clear();
                }
            }
            catch (Exception ex)
            {
                LogVisualShiftErrorOnce(nameof(ShiftLegacyLightingEngine), ex);
            }
        }

        private static void ShiftIntField(object target, FieldInfo field, int delta)
        {
            if (field?.GetValue(target) is int val)
                field.SetValue(target, val + delta);
        }

        private static void ShiftLegacyRectAreaField(object target, FieldInfo field, int dxTiles)
        {
            if (field == null || LegacyRectLeftField == null || LegacyRectRightField == null)
                return;

            object boxed = field.GetValue(target);
            if (boxed == null)
                return;

            int left = (int)LegacyRectLeftField.GetValue(boxed);
            int right = (int)LegacyRectRightField.GetValue(boxed);
            LegacyRectLeftField.SetValue(boxed, left + dxTiles);
            LegacyRectRightField.SetValue(boxed, right + dxTiles);
            field.SetValue(target, boxed);
        }

        private static void ShiftLiquidRenderer(int dxTiles)
        {
            try
            {
                LiquidRenderer instance = LiquidRenderer.Instance;
                if (instance == null || LiquidDrawAreaField == null)
                    return;

                if (LiquidDrawAreaField.GetValue(instance) is Rectangle area && area.Width > 0 && area.Height > 0)
                {
                    area.X += dxTiles;
                    LiquidDrawAreaField.SetValue(instance, area);
                }
            }
            catch (Exception ex)
            {
                LogVisualShiftErrorOnce(nameof(ShiftLiquidRenderer), ex);
            }
        }

        private static void ShiftTileDrawingCaches(int dxTiles, int minTileX, int maxTileX)
        {
            try
            {
                TileDrawing renderer = Main.instance?.TilesRenderer;
                if (renderer == null)
                    return;

                if (TileSpecialsCountField?.GetValue(renderer) is int[] counts
                    && TileSpecialPositionsField?.GetValue(renderer) is Point[][] positions)
                {
                    int layers = Math.Min(counts.Length, positions.Length);
                    for (int layer = 0; layer < layers; layer++)
                    {
                        Point[] arr = positions[layer];
                        if (arr == null)
                            continue;

                        int count = Math.Min(counts[layer], arr.Length);
                        int writeIdx = 0;
                        for (int i = 0; i < count; i++)
                        {
                            int newX = arr[i].X + dxTiles;
                            if (newX >= minTileX && newX < maxTileX)
                            {
                                arr[writeIdx++] = new Point(newX, arr[i].Y);
                            }
                        }
                        counts[layer] = writeIdx;
                    }
                }

                if (TileSpecialTilesCountField?.GetValue(renderer) is int specialCount
                    && TileSpecialTileXField?.GetValue(renderer) is int[] specialXs
                    && TileSpecialTileYField?.GetValue(renderer) is int[] specialYs)
                {
                    int count = Math.Min(specialCount, Math.Min(specialXs.Length, specialYs.Length));
                    int writeIdx = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int newX = specialXs[i] + dxTiles;
                        if (newX >= minTileX && newX < maxTileX)
                        {
                            specialXs[writeIdx] = newX;
                            specialYs[writeIdx] = specialYs[i];
                            writeIdx++;
                        }
                    }
                    TileSpecialTilesCountField.SetValue(renderer, writeIdx);
                }

                ShiftAndCompactPointList(TileVineRootsField?.GetValue(renderer) as List<Point>, dxTiles, minTileX, maxTileX);
                ShiftAndCompactPointList(TileReverseVineRootsField?.GetValue(renderer) as List<Point>, dxTiles, minTileX, maxTileX);

                for (int d = 0; d < TilePositionDictFields.Length; d++)
                {
                    if (TilePositionDictFields[d]?.GetValue(renderer) is Dictionary<Point, int> dict && dict.Count > 0)
                    {
                        TileDictScratch.Clear();
                        foreach (var kvp in dict)
                        {
                            int newX = kvp.Key.X + dxTiles;
                            if (newX >= minTileX && newX < maxTileX)
                                TileDictScratch.Add((new Point(newX, kvp.Key.Y), kvp.Value));
                        }

                        dict.Clear();
                        for (int i = 0; i < TileDictScratch.Count; i++)
                            dict[TileDictScratch[i].Key] = TileDictScratch[i].Val;
                        TileDictScratch.Clear();
                    }
                }
            }
            catch (Exception ex)
            {
                LogVisualShiftErrorOnce(nameof(ShiftTileDrawingCaches), ex);
            }
        }

        private static void ShiftAndCompactPointList(List<Point> list, int dxTiles, int minTileX, int maxTileX)
        {
            if (list == null)
                return;

            int writeIdx = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Point p = list[i];
                int newX = p.X + dxTiles;
                if (newX >= minTileX && newX < maxTileX)
                    list[writeIdx++] = new Point(newX, p.Y);
            }
            if (writeIdx < list.Count)
                list.RemoveRange(writeIdx, list.Count - writeIdx);
        }

        private static void ShiftWaterfalls(int dxTiles, int minTileX, int maxTileX)
        {
            try
            {
                WaterfallManager wf = Main.instance?.waterfallManager;
                if (wf == null || WaterfallCurrentMaxField == null || WaterfallArrayField == null || WaterfallDataXField == null)
                    return;

                int count = (int)WaterfallCurrentMaxField.GetValue(wf);
                if (WaterfallArrayField.GetValue(wf) is Array arr)
                {
                    int limit = Math.Min(count, arr.Length);
                    int writeIdx = 0;
                    for (int i = 0; i < limit; i++)
                    {
                        object entry = arr.GetValue(i);
                        if (entry == null)
                            continue;

                        int newX = (int)WaterfallDataXField.GetValue(entry) + dxTiles;
                        if (newX >= minTileX && newX < maxTileX)
                        {
                            WaterfallDataXField.SetValue(entry, newX);
                            arr.SetValue(entry, writeIdx++);
                        }
                    }

                    if (writeIdx != count)
                        WaterfallCurrentMaxField.SetValue(wf, writeIdx);
                }
            }
            catch (Exception ex)
            {
                LogVisualShiftErrorOnce(nameof(ShiftWaterfalls), ex);
            }
        }

        private static void ShiftWorldParticles(float dxPixels, float minPixX, float maxPixX)
        {
            if (Main.rain != null)
            {
                for (int i = 0; i < Main.maxRain; i++)
                {
                    Rain r = Main.rain[i];
                    if (r != null && r.active && r.position.X >= minPixX && r.position.X < maxPixX)
                    {
                        r.position.X += dxPixels;
                        if (r.position.X < minPixX || r.position.X >= maxPixX)
                            r.active = false;
                    }
                }
            }

            if (Main.combatText != null)
            {
                for (int i = 0; i < Main.maxCombatText; i++)
                {
                    CombatText ct = Main.combatText[i];
                    if (ct != null && ct.active && ct.position.X >= minPixX && ct.position.X < maxPixX)
                    {
                        ct.position.X += dxPixels;
                        if (ct.position.X < minPixX || ct.position.X >= maxPixX)
                            ct.active = false;
                    }
                }
            }

            if (Main.popupText != null)
            {
                for (int i = 0; i < Main.maxItemText; i++)
                {
                    PopupText pt = Main.popupText[i];
                    if (pt != null && pt.active && pt.position.X >= minPixX && pt.position.X < maxPixX)
                    {
                        pt.position.X += dxPixels;
                        if (pt.position.X < minPixX || pt.position.X >= maxPixX)
                            pt.active = false;
                    }
                }
            }
        }
    }
}
