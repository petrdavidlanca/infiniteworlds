using System;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace infiniteworlds
{
    public static class OceanBiomeSystem
    {
        public const int OceanEdgeWidthTiles = 380;

        public static void Load()
        {
            On_WorldGen.oceanDepths += HookOceanDepths;
            On_Player.UpdateBiomes += HookUpdateBiomes;
            IL_Player.UpdateBiomes += PatchPlayerUpdateBiomes;
            IL_Projectile.FishingCheck += PatchFishingCheck;
            IL_Projectile.FishingCheck_RollItemDrop += PatchFishingCheckRollItemDrop;
            IL_NPC.SpawnNPC += PatchNpcSpawnOceanChecks;
            IL_NPC.AI_069_DukeFishron += PatchDukeFishronEnrage;
        }

        public static void Unload()
        {
            On_WorldGen.oceanDepths -= HookOceanDepths;
            On_Player.UpdateBiomes -= HookUpdateBiomes;
            IL_Player.UpdateBiomes -= PatchPlayerUpdateBiomes;
            IL_Projectile.FishingCheck -= PatchFishingCheck;
            IL_Projectile.FishingCheck_RollItemDrop -= PatchFishingCheckRollItemDrop;
            IL_NPC.SpawnNPC -= PatchNpcSpawnOceanChecks;
            IL_NPC.AI_069_DukeFishron -= PatchDukeFishronEnrage;
        }

        public static bool IsGlobalTileXInOcean(int globalTileX, int edgeWidthTiles = OceanEdgeWidthTiles)
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return false;

            if (globalTileX < 0 || globalTileX >= InfinityWorldSystem.TotalWorldWidth)
                return false;

            int stripWidth = InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth;
            if (stripWidth <= 0)
                return false;

            int stripId = InfinityWorldSystem.GetStripId(globalTileX / InfinityWorldSystem.SliceWidth);
            int stripStartX = stripId * stripWidth;
            int stripEndX = Math.Min(InfinityWorldSystem.TotalWorldWidth, stripStartX + stripWidth);
            int distFromWest = globalTileX - stripStartX;
            int distFromEast = stripEndX - globalTileX;

            return distFromWest < edgeWidthTiles || distFromEast < edgeWidthTiles;
        }

        public static bool IsGlobalCoordInOcean(int globalTileX, int tileY)
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return false;

            if (tileY > WorldGen.oceanLevel || tileY < 40)
                return false;

            return IsGlobalTileXInOcean(globalTileX, WorldGen.beachDistance);
        }

        public static bool IsLocalTileXInOcean(int localTileX)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip)
                return localTileX < WorldGen.beachDistance || localTileX > Main.maxTilesX - WorldGen.beachDistance;

            return IsGlobalTileXInOcean(InfinityWorldSystem.LocalToGlobalX(localTileX), WorldGen.beachDistance);
        }

        public static bool IsLocalPixelXOutsideDukeOcean(float localPixelX)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip)
                return localPixelX > 6400f && localPixelX < Main.maxTilesX * 16 - 6400;

            int localTileX = (int)(localPixelX / 16f);
            return !IsGlobalTileXInOcean(InfinityWorldSystem.LocalToGlobalX(localTileX), edgeWidthTiles: 400);
        }

        /// <summary>
        /// Replaces Terraria's central WorldGen.oceanDepths(x, y) check so Ocean music, Ocean backgrounds,
        /// ZoneBeach, SceneMetrics, Coral Torch luck, and Ocean water settling work on EVERY strip's Oceans.
        /// </summary>
        private static bool HookOceanDepths(On_WorldGen.orig_oceanDepths orig, int x, int y)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || InfinityWorldSystem.IsGeneratingStrip)
                return orig(x, y);

            return y <= WorldGen.oceanLevel && IsGlobalTileXInOcean(InfinityWorldSystem.LocalToGlobalX(x), WorldGen.beachDistance);
        }

        private static void HookUpdateBiomes(On_Player.orig_UpdateBiomes orig, Player self)
        {
            orig(self);

            if (!InfinityWorldSystem.IsInfinityWorld || self == null || !self.active)
                return;

            // Match vanilla Ocean behavior: Ocean overrides surface Desert & Sandstorm when sand is counted mid-window
            if (self.ZoneBeach)
            {
                self.ZoneDesert = false;
                self.ZoneSandstorm = false;
            }
        }

        private static void PatchPlayerUpdateBiomes(ILContext il)
        {
            var c = new ILCursor(il);
            ILLabel trueLabel = null;
            ILLabel endLabel = null;

            if (c.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdcI4(380),
                i => i.MatchBlt(out trueLabel),
                i => i.MatchLdloc(0),
                i => i.MatchLdfld(typeof(Point), nameof(Point.X)),
                i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                i => i.MatchLdcI4(380),
                i => i.MatchSub(),
                i => i.MatchCgt(),
                i => i.MatchBr(out endLabel)))
            {
                c.EmitDelegate(IsLocalTileXInOcean);
                c.Emit(OpCodes.Br, endLabel);
            }
            else
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("OceanBiomeSystem: Failed to patch Player.UpdateBiomes ocean check.");
            }
        }

        private static void PatchFishingCheck(ILContext il)
        {
            var c = new ILCursor(il);
            ILLabel inOceanLabel = null;
            ILLabel skipLabel = null;

            if (c.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdcI4(380),
                i => i.MatchBlt(out inOceanLabel),
                i => i.MatchLdloc(0),
                i => i.MatchLdfld(typeof(FishingAttempt), nameof(FishingAttempt.X)),
                i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                i => i.MatchLdcI4(380),
                i => i.MatchSub(),
                i => i.MatchBle(out skipLabel)))
            {
                c.EmitDelegate(IsLocalTileXInOcean);
                c.Emit(OpCodes.Brtrue, inOceanLabel);
                c.Emit(OpCodes.Br, skipLabel);
            }
            else
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("OceanBiomeSystem: Failed to patch Projectile.FishingCheck Duke Fishron ocean check.");
            }
        }

        private static void PatchFishingCheckRollItemDrop(ILContext il)
        {
            var c = new ILCursor(il);
            ILLabel inOceanLabel = null;
            ILLabel skipLabel = null;

            if (c.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdcI4(380),
                i => i.MatchBlt(out inOceanLabel),
                i => i.MatchLdarg(1),
                i => i.MatchLdfld(typeof(FishingAttempt), nameof(FishingAttempt.X)),
                i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                i => i.MatchLdcI4(380),
                i => i.MatchSub(),
                i => i.MatchBle(out skipLabel)))
            {
                c.EmitDelegate(IsLocalTileXInOcean);
                c.Emit(OpCodes.Brtrue, inOceanLabel);
                c.Emit(OpCodes.Br, skipLabel);
            }
            else
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("OceanBiomeSystem: Failed to patch Projectile.FishingCheck_RollItemDrop ocean check.");
            }
        }

        private static void PatchDukeFishronEnrage(ILContext il)
        {
            var c = new ILCursor(il);
            ILLabel notEnragedLabel = null;
            ILLabel endLabel = null;
            int targetLocal = -1;

            if (c.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdcR4(6400f),
                i => i.MatchBleUn(out notEnragedLabel),
                i => i.MatchLdloc(out targetLocal),
                i => i.MatchLdflda(typeof(Entity), nameof(Entity.position)),
                i => i.MatchLdfld(typeof(Vector2), nameof(Vector2.X)),
                i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                i => i.MatchLdcI4(16),
                i => i.MatchMul(),
                i => i.MatchLdcI4(6400),
                i => i.MatchSub(),
                i => i.MatchConvR4(),
                i => i.MatchClt(),
                i => i.MatchBr(out endLabel)))
            {
                c.EmitDelegate(IsLocalPixelXOutsideDukeOcean);
                c.Emit(OpCodes.Br, endLabel);
            }
            else
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("OceanBiomeSystem: Failed to patch NPC.AI_069_DukeFishron enrage ocean check.");
            }
        }

        private static void PatchNpcSpawnOceanChecks(ILContext il)
        {
            int patched = 0;

            // Pattern 1: boolean expression (spawnX < beachDistance || spawnX > maxTilesX - beachDistance)
            var c1 = new ILCursor(il);
            while (true)
            {
                ILLabel trueLabel = null;
                ILLabel endLabel = null;
                int localIdx = -1;

                if (!c1.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchBlt(out trueLabel),
                    i => i.MatchLdloc(out localIdx),
                    i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchSub(),
                    i => i.MatchCgt(),
                    i => i.MatchBr(out endLabel)))
                {
                    break;
                }

                c1.EmitDelegate(IsLocalTileXInOcean);
                c1.Emit(OpCodes.Br, endLabel);
                c1.Index += 8;
                patched++;
            }

            // Pattern 2: branch-if-NOT-in-ocean (if (spawnX < beachDistance || spawnX > maxTilesX - beachDistance) { ... })
            var c2 = new ILCursor(il);
            while (true)
            {
                ILLabel inOceanLabel = null;
                ILLabel skipLabel = null;
                int localIdx = -1;

                if (!c2.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchBlt(out inOceanLabel),
                    i => i.MatchLdloc(out localIdx),
                    i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchSub(),
                    i => i.MatchBle(out skipLabel)))
                {
                    break;
                }

                c2.EmitDelegate(IsLocalTileXInOcean);
                c2.Emit(OpCodes.Brtrue, inOceanLabel);
                c2.Emit(OpCodes.Br, skipLabel);
                c2.Index += 7;
                patched++;
            }

            // Pattern 3: branch-if-IN-ocean (if (spawnX > beachDistance && spawnX < maxTilesX - beachDistance) { ... })
            var c3 = new ILCursor(il);
            while (true)
            {
                ILLabel skipLabel1 = null;
                ILLabel skipLabel2 = null;
                int localIdx = -1;

                if (!c3.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchBle(out skipLabel1),
                    i => i.MatchLdloc(out localIdx),
                    i => i.MatchLdsfld(typeof(Main), nameof(Main.maxTilesX)),
                    i => i.MatchLdsfld(typeof(WorldGen), nameof(WorldGen.beachDistance)),
                    i => i.MatchSub(),
                    i => i.MatchBge(out skipLabel2)))
                {
                    break;
                }

                ILLabel continueLabel = c3.DefineLabel();
                int insertAt = c3.Index;
                c3.Index = insertAt + 7;
                c3.MarkLabel(continueLabel);
                c3.Index = insertAt;

                c3.EmitDelegate(IsLocalTileXInOcean);
                c3.Emit(OpCodes.Brtrue, skipLabel1);
                c3.Emit(OpCodes.Br, continueLabel);
                c3.Index += 7;
                patched++;
            }

            if (patched == 0)
            {
                ModContent.GetInstance<infiniteworlds>()?.Logger.Warn("OceanBiomeSystem: Failed to patch NPC.SpawnNPC ocean checks.");
            }
        }
    }

    public class InfinityOceanGlobalPylon : GlobalPylon
    {
        public override bool? ValidTeleportCheck_PreBiomeRequirements(TeleportPylonInfo pylonInfo, SceneMetrics sceneData)
        {
            if (!InfinityWorldSystem.IsInfinityWorld)
                return null;

            int globalX = InfinityWorldSystem.LocalToGlobalX(pylonInfo.PositionInTiles.X);
            int tileY = pylonInfo.PositionInTiles.Y;
            bool inStripOcean = OceanBiomeSystem.IsGlobalCoordInOcean(globalX, tileY);

            if (pylonInfo.TypeOfPylon == TeleportPylonType.Beach)
                return inStripOcean;

            // Prevent Forest Pylons from falsely failing near local window edges (or falsely passing inside mid-window Strip Oceans)
            if (pylonInfo.TypeOfPylon == TeleportPylonType.SurfacePurity)
            {
                if (inStripOcean)
                    return false;

                bool atLocalEdge = pylonInfo.PositionInTiles.X < OceanBiomeSystem.OceanEdgeWidthTiles
                    || pylonInfo.PositionInTiles.X > Main.maxTilesX - OceanBiomeSystem.OceanEdgeWidthTiles;
                if (atLocalEdge && tileY < Main.worldSurface)
                {
                    bool pure = !sceneData.EnoughTilesForJungle
                        && !sceneData.EnoughTilesForSnow
                        && !sceneData.EnoughTilesForDesert
                        && !sceneData.EnoughTilesForGlowingMushroom
                        && !sceneData.EnoughTilesForHallow
                        && !sceneData.EnoughTilesForCrimson
                        && !sceneData.EnoughTilesForCorruption
                        && !sceneData.EnoughTilesForMeteor;
                    return pure;
                }
            }

            return null;
        }
    }
}
