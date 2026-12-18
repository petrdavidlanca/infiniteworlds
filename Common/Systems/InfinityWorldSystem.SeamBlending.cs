using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace infiniteworlds
{
    public partial class InfinityWorldSystem
    {
        private static readonly BiomePalette PaletteForest = new(TileID.Grass, TileID.Dirt, TileID.Stone, WallID.DirtUnsafe, WallID.CaveUnsafe);
        private static readonly BiomePalette PaletteSnow = new(TileID.SnowBlock, TileID.SnowBlock, TileID.IceBlock, WallID.SnowWallUnsafe, WallID.IceUnsafe);
        private static readonly BiomePalette PaletteDesert = new(TileID.Sand, TileID.HardenedSand, TileID.Sandstone, WallID.HardenedSand, WallID.Sandstone);
        private static readonly BiomePalette PaletteOcean = new(TileID.Sand, TileID.Sand, TileID.Stone, WallID.DirtUnsafe, WallID.CaveUnsafe);
        private static readonly BiomePalette PaletteJungle = new(TileID.JungleGrass, TileID.Mud, TileID.Mud, WallID.MudUnsafe, WallID.JungleUnsafe);
        private static readonly BiomePalette PaletteCorrupt = new(TileID.CorruptGrass, TileID.Dirt, TileID.Ebonstone, WallID.DirtUnsafe, WallID.EbonstoneUnsafe);
        private static readonly BiomePalette PaletteCrimson = new(TileID.CrimsonGrass, TileID.Dirt, TileID.Crimstone, WallID.DirtUnsafe, WallID.CrimstoneUnsafe);
        private static readonly BiomePalette PaletteHallow = new(TileID.HallowedGrass, TileID.Dirt, TileID.Pearlstone, WallID.DirtUnsafe, WallID.HallowUnsafe1);

        private static void TryBlendSeam(int localSeamX, int leftGlobalSlice, int rightGlobalSlice)
        {
            bool isLoopWrapSeam = leftGlobalSlice != rightGlobalSlice - 1;

            if (isLoopWrapSeam)
            {
                if (BlendedLoopSeams.Contains((leftGlobalSlice, rightGlobalSlice)))
                    return;
            }
            else if (BlendedSeams.Contains(rightGlobalSlice)
                || IsSliceMarkedBlended(rightGlobalSlice)
                || IsSliceMarkedBlended(leftGlobalSlice))
            {
                BlendedSeams.Add(rightGlobalSlice);
                return;
            }

            WorldCluster cluster = GetClusterForLocalX(localSeamX);
            int minBound = cluster != null ? cluster.LocalStartX + 10 : 10;
            int maxBound = cluster != null ? cluster.LocalEndX - 10 : WindowWidth - 10;

            int startX = localSeamX - BlendHalfWidth;
            int endX = localSeamX + BlendHalfWidth;
            if (startX < minBound || endX >= maxBound)
                return;

            int seamHash = isLoopWrapSeam
                ? unchecked(MasterSeed ^ (leftGlobalSlice * 48611) ^ (rightGlobalSlice * 104729))
                : unchecked(MasterSeed ^ (rightGlobalSlice * 48611));
            BlendSeamInBuffer(localSeamX, seamHash, minBound, maxBound, out int trimMinX, out int trimMaxX);

            if (isLoopWrapSeam)
                BlendedLoopSeams.Add((leftGlobalSlice, rightGlobalSlice));
            else
                BlendedSeams.Add(rightGlobalSlice);

            int leftLocalSlice = (localSeamX - 1) / SliceWidth;
            int rightLocalSlice = localSeamX / SliceWidth;

            bool markBlended = !isLoopWrapSeam;
            SliceData leftData = CaptureSliceFromBuffer(leftLocalSlice * SliceWidth, isFramed: true, hasBeenBlended: markBlended || IsSliceMarkedBlended(leftGlobalSlice));
            SliceData rightData = CaptureSliceFromBuffer(rightLocalSlice * SliceWidth, isFramed: true, hasBeenBlended: markBlended || IsSliceMarkedBlended(rightGlobalSlice));

            EnqueueSliceSave(leftGlobalSlice, leftData);
            EnqueueSliceSave(rightGlobalSlice, rightData);

            int syncFirstSlice = leftLocalSlice;
            int syncLastSlice = rightLocalSlice;

            // If legacy ocean water-level equalization trimmed slices beyond the immediate 2 seam slices, persist and resync them too
            if (trimMinX <= trimMaxX && cluster != null)
            {
                int clusterLastLocalSlice = cluster.LocalStartSlice + cluster.SliceCount - 1;
                int minLocalSlice = Math.Clamp(trimMinX / SliceWidth, cluster.LocalStartSlice, clusterLastLocalSlice);
                int maxLocalSlice = Math.Clamp(trimMaxX / SliceWidth, cluster.LocalStartSlice, clusterLastLocalSlice);
                for (int s = minLocalSlice; s <= maxLocalSlice; s++)
                {
                    if (s == leftLocalSlice || s == rightLocalSlice)
                        continue;

                    int gSlice = cluster.GetGlobalSliceAtOffset(s - cluster.LocalStartSlice);
                    SliceData extraData = CaptureSliceFromBuffer(s * SliceWidth, isFramed: true, hasBeenBlended: IsSliceMarkedBlended(gSlice));
                    EnqueueSliceSave(gSlice, extraData);
                }

                syncFirstSlice = Math.Min(syncFirstSlice, minLocalSlice);
                syncLastSlice = Math.Max(syncLastSlice, maxLocalSlice);
            }

            // Re-send affected slices to multiplayer clients so the already-loaded side doesn't stay unblended
            if (Main.netMode == NetmodeID.Server)
            {
                InvalidateServerClientSectionsForRange(syncFirstSlice, syncLastSlice - syncFirstSlice + 1);
            }
        }

        private static int GetSurfaceScanTopY()
        {
            // Scale cleanly below Floating Islands on Small (~330), Medium (~520), and Large (~700) worlds
            return Math.Clamp((int)(Main.worldSurface * 0.55), 110, Math.Max(120, (int)Main.rockLayer - 100));
        }

        private static void ClearTileGeometry(Tile tile)
        {
            tile.HasTile = false;
            tile.Slope = SlopeType.Solid;
            tile.IsHalfBlock = false;
            tile.IsActuated = false;
        }

        private static void BlendSeamInBuffer(int seamX, int seamSeed, int clusterMinX, int clusterMaxX, out int trimMinX, out int trimMaxX)
        {
            trimMinX = 1;
            trimMaxX = 0;

            int startX = seamX - BlendHalfWidth;
            int endX = seamX + BlendHalfWidth;
            int surfaceScanTop = GetSurfaceScanTopY();
            int rockLayerY = Math.Clamp((int)Main.rockLayer, surfaceScanTop + 80, WindowHeight - 180);
            int underworldY = Math.Clamp(Main.UnderworldLayer, rockLayerY + 100, WindowHeight - 80);

            // If an existing pre-fix world had a Dungeon sliced right across this seam, dissolve the remnant safely
            if (RegionHasDungeonBrick(seamX - 6, seamX + 6))
            {
                DissolveDungeonInRange(Math.Max(startX - 40, clusterMinX), Math.Min(endX + 40, clusterMaxX), preservePlayerBuilds: true);
            }

            // Detect Ocean-to-Ocean seam and separate left/right sea levels for smooth water transition
            bool isOceanSeam = TryDetectOceanWaterLevels(seamX, out int leftSeaLevelY, out int rightSeaLevelY);

            // Ensure Ocean-to-Ocean seams are strictly flat so water never drains from higher to lower
            if (isOceanSeam)
            {
                if (MasterOceanLevelY <= 0)
                    MasterOceanLevelY = Math.Max(leftSeaLevelY, rightSeaLevelY);

                if (leftSeaLevelY != rightSeaLevelY)
                {
                    int flatSeaLevelY = Math.Max(leftSeaLevelY, rightSeaLevelY);
                    bool higherIsLeft = leftSeaLevelY < rightSeaLevelY;
                    int oldHigherSeaY = Math.Min(leftSeaLevelY, rightSeaLevelY);
                    TrimHigherOceanWaterInCluster(seamX, higherIsLeft, oldHigherSeaY, flatSeaLevelY, clusterMinX, clusterMaxX, out trimMinX, out trimMaxX);
                    leftSeaLevelY = flatSeaLevelY;
                    rightSeaLevelY = flatSeaLevelY;
                }
            }

            int leftEdgeY = FindSmoothedSurfaceY(seamX - 10);
            int rightEdgeY = FindSmoothedSurfaceY(seamX + 10);
            int outerLeftY = FindSmoothedSurfaceY(startX);
            int outerRightY = FindSmoothedSurfaceY(endX);

            int span = endX - startX + 1;
            Span<int> currentYs = stackalloc int[span];
            Span<int> targetYs = stackalloc int[span];

            ComputeBlendedSurfaceProfile(
                seamX, startX, endX, seamSeed, isOceanSeam, surfaceScanTop, rockLayerY,
                leftEdgeY, rightEdgeY, outerLeftY, outerRightY, currentYs, targetYs);

            BiomePalette leftSurfaceBiome = isOceanSeam ? PaletteOcean : DetectSurfaceBiomePalette(startX, outerLeftY);
            BiomePalette rightSurfaceBiome = isOceanSeam ? PaletteOcean : DetectSurfaceBiomePalette(endX, outerRightY);

            ReshapeSurfaceAndOcean(
                seamX, startX, seamSeed, surfaceScanTop, isOceanSeam, leftSeaLevelY, rightSeaLevelY,
                leftSurfaceBiome, rightSurfaceBiome, currentYs, targetYs);

            FeatherBiomesAcrossSeam(
                seamX, startX, endX, seamSeed, isOceanSeam, outerLeftY, outerRightY, rockLayerY, underworldY,
                leftSurfaceBiome, rightSurfaceBiome, targetYs);

            int safeCaveTop = Math.Max(leftEdgeY, rightEdgeY) + (isOceanSeam ? 35 : 25);
            StitchSeveredCavesAcrossSeam(seamX, safeCaveTop, underworldY - 20, seamSeed + 4242, isOceanSeam);
            CarveSeamPassages(seamX, Math.Max(leftEdgeY, rightEdgeY) + 55, underworldY - 45, seamSeed);
            SmoothSurfaceSlopes(startX, endX, targetYs);

            FrameTileColumns(startX - 3, endX + 3);
        }

        private static void ComputeBlendedSurfaceProfile(
            int seamX, int startX, int endX, int seamSeed, bool isOceanSeam, int surfaceScanTop, int rockLayerY,
            int leftEdgeY, int rightEdgeY, int outerLeftY, int outerRightY, Span<int> currentYs, Span<int> targetYs)
        {
            int span = currentYs.Length;
            float seamMidY = (leftEdgeY + rightEdgeY) * 0.5f;
            int minSurfaceY = Math.Max(surfaceScanTop, Math.Min(Math.Min(leftEdgeY, rightEdgeY), Math.Min(outerLeftY, outerRightY)) - 20);
            int maxSurfaceY = Math.Min(rockLayerY - 20, Math.Max((int)Main.worldSurface + 120, Math.Max(Math.Max(leftEdgeY, rightEdgeY), Math.Max(outerLeftY, outerRightY)) + 20));

            for (int i = 0; i < span; i++)
                currentYs[i] = FindNaturalSurfaceY(startX + i);

            for (int i = 0; i < span; i++)
            {
                int x = startX + i;
                float localAvgY = currentYs[i];
                int sampleRadius = Math.Max(1, (int)((1f - Math.Abs(x - seamX) / (float)BlendHalfWidth) * 6f));
                if (sampleRadius > 1)
                {
                    float sum = 0f;
                    int count = 0;
                    for (int k = -sampleRadius; k <= sampleRadius; k++)
                    {
                        int idx = Math.Clamp(i + k, 0, span - 1);
                        if ((x < seamX && startX + idx >= seamX) || (x >= seamX && startX + idx < seamX))
                            continue;
                        sum += currentYs[idx];
                        count++;
                    }
                    if (count > 0)
                        localAvgY = sum / count;
                }

                float u = x < seamX
                    ? (x - startX) / (float)BlendHalfWidth
                    : (endX - x) / (float)BlendHalfWidth;
                u = Math.Clamp(u, 0f, 1f);
                float w = u * u * u * (u * (u * 6f - 15f) + 10f);

                float hillNoise = (ValueNoise1D(x * 0.045f, seamSeed) - 0.5f) * (isOceanSeam ? 5f : 8f) * w;
                float blendedY = MathHelper.Lerp(localAvgY, seamMidY, w) + hillNoise;
                targetYs[i] = Math.Clamp((int)Math.Round(blendedY), minSurfaceY, maxSurfaceY);
            }
        }

        private static void ReshapeSurfaceAndOcean(
            int seamX, int startX, int seamSeed, int surfaceScanTop, bool isOceanSeam, int leftSeaLevelY, int rightSeaLevelY,
            BiomePalette leftSurfaceBiome, BiomePalette rightSurfaceBiome, ReadOnlySpan<int> currentYs, ReadOnlySpan<int> targetYs)
        {
            int span = currentYs.Length;
            for (int i = 0; i < span; i++)
            {
                int x = startX + i;
                int currentY = currentYs[i];
                int targetY = targetYs[i];

                float t = i / (float)(span - 1);
                float smoothT = t * t * (3f - 2f * t);
                int colSeaLevelY = (int)Math.Round(MathHelper.Lerp(leftSeaLevelY, rightSeaLevelY, smoothT));

                BiomePalette activeBiome = isOceanSeam
                    ? PaletteOcean
                    : ((smoothT + (FbmNoise2D(x * 0.035f, targetY * 0.035f, seamSeed) - 0.5f) * 0.55f) >= 0.5f
                        ? rightSurfaceBiome
                        : leftSurfaceBiome);

                if (currentY < targetY)
                {
                    int clearTop = Math.Max(surfaceScanTop - 25, currentY - 35);
                    for (int y = clearTop; y < targetY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                            continue;

                        ClearTileGeometry(tile);
                        tile.WallType = WallID.None;
                        if (isOceanSeam && y >= colSeaLevelY)
                        {
                            tile.LiquidType = LiquidID.Water;
                            tile.LiquidAmount = 255;
                        }
                        else
                        {
                            tile.LiquidAmount = 0;
                        }
                    }

                    SetSurfaceCap(x, targetY, activeBiome);
                }
                else if (currentY > targetY)
                {
                    for (int y = Math.Max(surfaceScanTop - 25, targetY - 25); y < targetY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (!tile.HasTile || IsProtectedTile(tile))
                            continue;

                        if (IsNaturalSurfaceDecor(tile.TileType))
                            ClearTileGeometry(tile);
                    }

                    for (int y = targetY; y <= currentY + 4; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                            continue;

                        tile.HasTile = true;
                        tile.TileType = y == targetY ? activeBiome.SurfaceTile : activeBiome.FillTile;
                        tile.Slope = SlopeType.Solid;
                        tile.IsHalfBlock = false;
                        tile.IsActuated = false;
                        tile.LiquidAmount = 0;
                        if (!isOceanSeam && y > targetY + 1)
                            tile.WallType = activeBiome.WallType;
                    }
                }
                else if (!isOceanSeam && Math.Abs(x - seamX) < BlendHalfWidth - 10)
                {
                    Tile cap = Main.tile[x, targetY];
                    if (cap.HasTile && !IsProtectedTile(cap) && IsBlendableTerrainTile(cap.TileType) && !Main.tile[x, targetY - 1].HasTile)
                        cap.TileType = activeBiome.SurfaceTile;
                }

                // Equalize Ocean water smoothly across the seam while respecting player-built underwater rooms
                if (isOceanSeam)
                {
                    int topClear = Math.Max(surfaceScanTop - 25, colSeaLevelY - 20);
                    for (int y = topClear; y < colSeaLevelY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (!tile.HasTile && tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Water && !Main.wallHouse[tile.WallType])
                            tile.LiquidAmount = 0;
                    }

                    for (int y = colSeaLevelY; y < targetY; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if (!tile.HasTile && !Main.wallHouse[tile.WallType])
                        {
                            tile.LiquidType = LiquidID.Water;
                            tile.LiquidAmount = 255;
                            tile.WallType = WallID.None;
                        }
                    }
                }
            }
        }

        private static void FeatherBiomesAcrossSeam(
            int seamX, int startX, int endX, int seamSeed, bool isOceanSeam,
            int outerLeftY, int outerRightY, int rockLayerY, int underworldY,
            BiomePalette leftSurfaceBiome, BiomePalette rightSurfaceBiome, ReadOnlySpan<int> targetYs)
        {
            const int depthBands = 6;
            Span<BiomePalette> leftBandBiomes = stackalloc BiomePalette[depthBands];
            Span<BiomePalette> rightBandBiomes = stackalloc BiomePalette[depthBands];

            for (int b = 0; b < depthBands; b++)
            {
                float frac = (b + 0.5f) / depthBands;
                int leftBandY = (int)MathHelper.Lerp(outerLeftY + 20, underworldY - 20, frac);
                int rightBandY = (int)MathHelper.Lerp(outerRightY + 20, underworldY - 20, frac);
                leftBandBiomes[b] = DetectDepthBiomePalette(startX, leftBandY, leftSurfaceBiome, rockLayerY);
                rightBandBiomes[b] = DetectDepthBiomePalette(endX, rightBandY, rightSurfaceBiome, rockLayerY);
            }

            int span = targetYs.Length;
            for (int i = 0; i < span; i++)
            {
                int x = startX + i;
                float t = i / (float)(span - 1);
                float smoothT = t * t * (3f - 2f * t);
                bool onLeftOfSeam = x < seamX;

                // Mathematical prune: (n - 0.5f) * 0.72f is strictly in [-0.36, +0.36],
                // so columns outside [0.14, 0.86] can never cross the 0.5 boundary
                if ((onLeftOfSeam && smoothT < 0.14f) || (!onLeftOfSeam && smoothT > 0.86f))
                    continue;

                int surfY = targetYs[i];
                // On Ocean seams, leave the top 14 tiles of sand seafloor untouched so Step 3 never turns sand into dirt/hardened sand
                int startY = isOceanSeam ? Math.Min(underworldY, surfY + 14) : surfY;
                float invDepth = 1f / Math.Max(1, underworldY - surfY);

                for (int y = startY; y < underworldY; y++)
                {
                    Tile tile = Main.tile[x, y];
                    bool hasBlendTile = tile.HasTile && IsBlendableTerrainTile(tile.TileType);
                    bool hasBlendWall = tile.WallType > WallID.None && !Main.wallHouse[tile.WallType] && IsBlendableWall(tile.WallType);
                    if (!hasBlendTile && !hasBlendWall)
                        continue;

                    if (IsProtectedTile(tile))
                        continue;

                    int bandIdx = Math.Clamp((int)((y - surfY) * invDepth * depthBands), 0, depthBands - 1);
                    if (leftBandBiomes[bandIdx] == rightBandBiomes[bandIdx] && (y > surfY || leftSurfaceBiome == rightSurfaceBiome))
                        continue;

                    float n = FbmNoise2D(x * 0.025f, y * 0.025f, seamSeed + 1337);
                    bool pickRight = (smoothT + (n - 0.5f) * 0.72f) >= 0.5f;
                    if (onLeftOfSeam != pickRight)
                        continue;

                    BiomePalette destBiome = pickRight ? rightBandBiomes[bandIdx] : leftBandBiomes[bandIdx];

                    if (hasBlendTile)
                    {
                        if (y == surfY && !Main.tile[x, y - 1].HasTile)
                            tile.TileType = (pickRight ? rightSurfaceBiome : leftSurfaceBiome).SurfaceTile;
                        else if (IsRockTierTile(tile.TileType))
                            tile.TileType = destBiome.RockTile;
                        else
                            tile.TileType = destBiome.FillTile;
                    }

                    if (hasBlendWall)
                    {
                        tile.WallType = y < rockLayerY ? destBiome.WallType : destBiome.DeepWallType;
                    }
                }
            }
        }

        private static void CarveSeamPassages(int seamX, int caveTop, int caveBottom, int seamSeed)
        {
            if (caveBottom > caveTop + 80)
            {
                int tunnelCount = WindowHeight >= 2400 ? 5 : WindowHeight >= 1800 ? 4 : 3;
                for (int c = 0; c < tunnelCount; c++)
                {
                    float depthFraction = (c + 0.5f) / tunnelCount;
                    int baseY = (int)MathHelper.Lerp(caveTop, caveBottom, depthFraction);
                    CarveConnectingTunnel(seamX - 75, seamX + 75, baseY, radius: 5, seamSeed + c * 997);
                }
            }

            int hellPassageY = Math.Clamp(Main.UnderworldLayer + 90, Main.UnderworldLayer + 40, WindowHeight - 35);
            CarveConnectingTunnel(seamX - 55, seamX + 55, hellPassageY, radius: 7, seamSeed + 7777);
        }

        private static void SmoothSurfaceSlopes(int startX, int endX, ReadOnlySpan<int> targetYs)
        {
            for (int x = startX + 2; x <= endX - 2; x++)
            {
                int y = targetYs[x - startX];
                if (y > 5 && y < WindowHeight - 5)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && !IsProtectedTile(t) && Main.tileSolid[t.TileType] && !Main.tile[x, y - 1].HasTile)
                    {
                        Tile.SmoothSlope(x, y, applyToNeighbors: false);
                    }
                }
            }
        }

        /// <summary>
        /// Detects underground cave openings cut flat at seamX and extends natural tapered pockets
        /// across the seam so underground cavities look organically generated instead of sliced vertically.
        /// </summary>
        private static void StitchSeveredCavesAcrossSeam(int seamX, int minY, int maxY, int seed, bool isOceanSeam)
        {
            for (int y = minY; y < maxY; y += 6)
            {
                bool leftOpen = !Main.tile[seamX - 2, y].HasTile && !Main.tile[seamX - 2, y + 1].HasTile;
                bool rightOpen = !Main.tile[seamX + 2, y].HasTile && !Main.tile[seamX + 2, y + 1].HasTile;

                if (leftOpen == rightOpen)
                    continue;

                int dir = leftOpen ? 1 : -1;
                int pocketLen = 8 + (int)(Hash01(seamX, y, seed) * 16f);
                int pocketRad = 3 + (int)(Hash01(seamX + 19, y, seed) * 3f);

                for (int step = 0; step <= pocketLen; step++)
                {
                    int x = seamX + dir * step;
                    float fade = 1f - step / (float)(pocketLen + 1);
                    int r = Math.Max(1, (int)Math.Round(pocketRad * fade));

                    for (int dy = -r; dy <= r; dy++)
                    {
                        int ty = y + dy;
                        if (ty <= minY || ty >= maxY)
                            continue;

                        Tile tile = Main.tile[x, ty];
                        if (IsProtectedTile(tile) || HasProtectedTileAbove(x, ty))
                            continue;

                        ClearTileGeometry(tile);
                        if (!isOceanSeam)
                            tile.LiquidAmount = 0;
                    }
                }
            }
        }

        private static void CarveConnectingTunnel(int startX, int endX, int centerY, int radius, int seed)
        {
            int minY = GetSurfaceScanTopY();
            for (int x = startX; x <= endX; x++)
            {
                float progress = (x - startX) / (float)(endX - startX);
                int yOffset = (int)(Math.Sin(progress * Math.PI * 2.0 + seed) * 8.0);
                int cy = centerY + yOffset;

                for (int dy = -radius; dy <= radius; dy++)
                {
                    int y = cy + dy;
                    if (y <= minY || y >= WindowHeight - 15)
                        continue;

                    float dist = Math.Abs(dy) + (Hash01(x, y, seed) - 0.5f) * 1.8f;
                    if (dist > radius)
                        continue;

                    Tile tile = Main.tile[x, y];
                    if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                        continue;

                    ClearTileGeometry(tile);
                }
            }
        }

        internal static int ComputeInitialMasterOceanLevelY()
        {
            bool hasWest = TryDetectEdgeOceanSeaLevel(isEastEdge: false, out int westSeaY);
            bool hasEast = TryDetectEdgeOceanSeaLevel(isEastEdge: true, out int eastSeaY);

            if (hasWest && hasEast)
                return (westSeaY + eastSeaY) / 2;
            if (hasWest)
                return westSeaY;
            if (hasEast)
                return eastSeaY;

            return Math.Clamp((int)(Main.worldSurface * 0.80), 140, Math.Max(150, (int)Main.worldSurface - 25));
        }

        private static bool TryDetectEdgeOceanSeaLevel(bool isEastEdge, out int seaLevelY)
        {
            seaLevelY = 0;

            int step = isEastEdge ? -1 : 1;
            int edgeX = isEastEdge ? WindowWidth - 15 : 15;
            int scanStart = Math.Max(45, (int)(Main.worldSurface * 0.40));
            int scanEnd = Math.Clamp((int)Main.rockLayer + 60, scanStart + 80, WindowHeight - 200);

            Span<int> waterSamples = stackalloc int[64];
            int sampleCount = 0;

            for (int d = 0; d <= 120 && sampleCount < waterSamples.Length; d += 2)
            {
                int x = Math.Clamp(edgeX + step * d, 5, WindowWidth - 6);
                int firstWaterY = -1;
                int depth = 0;

                for (int y = scanStart; y < scanEnd; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])
                    {
                        if (firstWaterY != -1)
                            break;
                        if (t.TileType is TileID.Cloud or TileID.RainCloud or TileID.SnowCloud or TileID.Sunplate)
                            continue;
                        break;
                    }

                    if (t.LiquidAmount >= 128 && t.LiquidType == LiquidID.Water)
                    {
                        if (firstWaterY == -1)
                            firstWaterY = y;
                        depth++;
                    }
                }

                if (firstWaterY != -1 && depth >= 8)
                    waterSamples[sampleCount++] = firstWaterY;
            }

            if (sampleCount < 10)
                return false;

            waterSamples.Slice(0, sampleCount).Sort();
            seaLevelY = waterSamples[sampleCount / 2];
            return true;
        }

        /// <summary>
        /// Safety fallback for pre-existing worlds where two already-generated oceans meet at different sea levels:
        /// lowers the higher ocean's water surface back to its shoreline to match flatSeaLevelY without flooding beaches.
        /// </summary>
        private static void TrimHigherOceanWaterInCluster(
            int seamX, bool higherIsLeft, int oldHigherSeaY, int flatSeaLevelY, int clusterMinX, int clusterMaxX,
            out int trimMinX, out int trimMaxX)
        {
            trimMinX = 1;
            trimMaxX = 0;

            int step = higherIsLeft ? -1 : 1;
            int minY = Math.Max(42, oldHigherSeaY - 12);
            int maxY = Math.Min(WindowHeight - 40, flatSeaLevelY - 1);
            if (maxY < minY)
                return;

            int dryRun = 0;
            for (int d = 0; d <= 480; d++)
            {
                int x = seamX + step * d;
                if (x < clusterMinX || x > clusterMaxX)
                    break;

                bool clearedWater = false;
                for (int y = minY; y <= maxY; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (!t.HasTile && t.LiquidAmount > 0 && t.LiquidType == LiquidID.Water && !Main.wallHouse[t.WallType])
                    {
                        t.LiquidAmount = 0;
                        clearedWater = true;
                    }
                }

                if (clearedWater)
                {
                    dryRun = 0;
                    if (trimMinX > trimMaxX)
                    {
                        trimMinX = x;
                        trimMaxX = x;
                    }
                    else
                    {
                        if (x < trimMinX) trimMinX = x;
                        if (x > trimMaxX) trimMaxX = x;
                    }
                }
                else
                {
                    dryRun++;
                    if (dryRun >= 20 && d > BlendHalfWidth)
                        break;
                }
            }
        }

        private static bool TryDetectOceanWaterLevels(int seamX, out int leftSeaLevelY, out int rightSeaLevelY)
        {
            int defaultLevel = (int)Main.worldSurface - 40;
            leftSeaLevelY = defaultLevel;
            rightSeaLevelY = defaultLevel;

            int scanStart = GetSurfaceScanTopY();
            int rockY = Math.Clamp((int)Main.rockLayer, scanStart + 60, WindowHeight - 100);

            int leftCols = 0, leftSum = 0;
            int rightCols = 0, rightSum = 0;

            for (int dx = -60; dx <= 60; dx += 6)
            {
                int x = Math.Clamp(seamX + dx, 10, WindowWidth - 10);
                int firstWaterY = -1;
                int waterDepth = 0;

                for (int y = scanStart; y < rockY; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])
                        break;

                    if (t.LiquidAmount >= 128 && t.LiquidType == LiquidID.Water)
                    {
                        if (firstWaterY == -1)
                            firstWaterY = y;
                        waterDepth++;
                    }
                }

                if (firstWaterY != -1 && waterDepth >= 8)
                {
                    if (dx < 0)
                    {
                        leftCols++;
                        leftSum += firstWaterY;
                    }
                    else
                    {
                        rightCols++;
                        rightSum += firstWaterY;
                    }
                }
            }

            if (leftCols + rightCols >= 6)
            {
                int avg = (leftSum + rightSum) / (leftCols + rightCols);
                leftSeaLevelY = leftCols > 0 ? leftSum / leftCols : avg;
                rightSeaLevelY = rightCols > 0 ? rightSum / rightCols : avg;
                return true;
            }

            return false;
        }

        private static int FindSmoothedSurfaceY(int centerX)
        {
            const int half = 7;
            Span<int> samples = stackalloc int[half * 2 + 1];
            int count = 0;
            for (int dx = -half; dx <= half; dx++)
            {
                int x = Math.Clamp(centerX + dx, 10, WindowWidth - 10);
                samples[count++] = FindNaturalSurfaceY(x);
            }
            samples.Slice(0, count).Sort();
            return samples[count / 2]; // Median rejects isolated ponds/chasms/trees
        }

        private static int FindNaturalSurfaceY(int x)
        {
            int scanStart = GetSurfaceScanTopY();
            int rockY = Math.Clamp((int)Main.rockLayer, scanStart + 60, WindowHeight - 100);
            for (int y = scanStart; y < rockY; y++)
            {
                Tile tile = Main.tile[x, y];
                if (tile.HasTile && Main.tileSolid[tile.TileType] && IsBlendableTerrainTile(tile.TileType))
                    return y;
            }

            return (int)Main.worldSurface - 40;
        }

        private static void SetSurfaceCap(int x, int y, BiomePalette biome)
        {
            Tile tile = Main.tile[x, y];
            if (IsProtectedTile(tile) || HasProtectedTileAbove(x, y))
                return;

            tile.HasTile = true;
            tile.TileType = biome.SurfaceTile;
            tile.Slope = SlopeType.Solid;
            tile.IsHalfBlock = false;
            tile.IsActuated = false;
            tile.LiquidAmount = 0;
        }

        private static BiomePalette ResolveDominantBiome(int snow, int sand, int jungle, int corrupt, int crimson, int hallow, int best)
        {
            if (best == snow) return PaletteSnow;
            if (best == sand) return PaletteDesert;
            if (best == jungle) return PaletteJungle;
            if (best == corrupt) return PaletteCorrupt;
            if (best == crimson) return PaletteCrimson;
            return PaletteHallow;
        }

        private static BiomePalette DetectSurfaceBiomePalette(int x, int surfaceY)
        {
            int snow = 0, sand = 0, jungle = 0, corrupt = 0, crimson = 0, hallow = 0;
            int minX = Math.Clamp(x - 10, 10, WindowWidth - 10);
            int maxX = Math.Clamp(x + 10, 10, WindowWidth - 10);
            int minY = Math.Clamp(surfaceY - 4, 10, WindowHeight - 10);
            int maxY = Math.Clamp(surfaceY + 18, 10, WindowHeight - 10);

            for (int tx = minX; tx <= maxX; tx += 2)
            {
                for (int ty = minY; ty <= maxY; ty += 2)
                {
                    Tile t = Main.tile[tx, ty];
                    if (!t.HasTile)
                        continue;

                    switch (t.TileType)
                    {
                        case TileID.SnowBlock:
                        case TileID.IceBlock:
                            snow++;
                            break;
                        case TileID.Sand:
                        case TileID.HardenedSand:
                        case TileID.Sandstone:
                            sand++;
                            break;
                        case TileID.JungleGrass:
                        case TileID.Mud:
                            jungle++;
                            break;
                        case TileID.CorruptGrass:
                        case TileID.Ebonstone:
                        case TileID.Ebonsand:
                            corrupt++;
                            break;
                        case TileID.CrimsonGrass:
                        case TileID.Crimstone:
                        case TileID.Crimsand:
                            crimson++;
                            break;
                        case TileID.HallowedGrass:
                        case TileID.Pearlstone:
                        case TileID.Pearlsand:
                            hallow++;
                            break;
                    }
                }
            }

            int best = Math.Max(Math.Max(snow, sand), Math.Max(Math.Max(jungle, corrupt), Math.Max(crimson, hallow)));
            return best < 4 ? PaletteForest : ResolveDominantBiome(snow, sand, jungle, corrupt, crimson, hallow, best);
        }

        private static BiomePalette DetectDepthBiomePalette(int x, int centerY, BiomePalette fallbackSurface, int rockLayerY)
        {
            int snow = 0, sand = 0, jungle = 0, corrupt = 0, crimson = 0, hallow = 0, stone = 0;
            int minX = Math.Clamp(x - 16, 10, WindowWidth - 10);
            int maxX = Math.Clamp(x + 16, 10, WindowWidth - 10);
            int minY = Math.Clamp(centerY - 24, 10, WindowHeight - 10);
            int maxY = Math.Clamp(centerY + 24, 10, WindowHeight - 10);

            for (int tx = minX; tx <= maxX; tx += 3)
            {
                for (int ty = minY; ty <= maxY; ty += 3)
                {
                    Tile t = Main.tile[tx, ty];
                    if (!t.HasTile)
                        continue;

                    switch (t.TileType)
                    {
                        case TileID.SnowBlock:
                        case TileID.IceBlock:
                            snow++;
                            break;
                        case TileID.Sand:
                        case TileID.HardenedSand:
                        case TileID.Sandstone:
                            sand++;
                            break;
                        case TileID.Mud:
                        case TileID.JungleGrass:
                            jungle++;
                            break;
                        case TileID.Ebonstone:
                        case TileID.CorruptIce:
                        case TileID.Ebonsand:
                            corrupt++;
                            break;
                        case TileID.Crimstone:
                        case TileID.FleshIce:
                        case TileID.Crimsand:
                            crimson++;
                            break;
                        case TileID.Pearlstone:
                        case TileID.HallowedIce:
                        case TileID.Pearlsand:
                            hallow++;
                            break;
                        case TileID.Stone:
                        case TileID.Dirt:
                            stone++;
                            break;
                    }
                }
            }

            int best = Math.Max(Math.Max(snow, sand), Math.Max(Math.Max(jungle, corrupt), Math.Max(crimson, hallow)));
            if (best >= 6)
                return ResolveDominantBiome(snow, sand, jungle, corrupt, crimson, hallow, best);

            if (centerY >= rockLayerY || stone >= 6)
                return PaletteForest;

            return fallbackSurface;
        }

        private static bool IsRockTierTile(ushort type)
        {
            return type is TileID.Stone
                or TileID.IceBlock
                or TileID.Sandstone
                or TileID.CorruptSandstone
                or TileID.CrimsonSandstone
                or TileID.HallowSandstone
                or TileID.Ebonstone
                or TileID.Crimstone
                or TileID.Pearlstone
                or TileID.CorruptIce
                or TileID.FleshIce
                or TileID.HallowedIce;
        }

        private static bool IsNaturalSurfaceDecor(ushort type)
        {
            return type is TileID.Trees
                or TileID.PalmTree
                or TileID.Plants
                or TileID.Plants2
                or TileID.JunglePlants
                or TileID.JunglePlants2
                or TileID.CorruptPlants
                or TileID.CrimsonPlants
                or TileID.HallowedPlants
                or TileID.HallowedPlants2
                or TileID.Vines
                or TileID.JungleVines
                or TileID.HallowedVines
                or TileID.CrimsonVines
                or TileID.CorruptVines
                or TileID.Cactus
                or TileID.SmallPiles
                or TileID.LargePiles
                or TileID.LargePiles2
                or TileID.MushroomPlants
                or TileID.Sunflower
                or TileID.JungleThorns
                or TileID.CorruptThorns
                or TileID.CrimsonThorns;
        }

        private static bool IsBlendableTerrainTile(ushort type)
        {
            return type is TileID.Dirt
                or TileID.Grass
                or TileID.Stone
                or TileID.ClayBlock
                or TileID.SnowBlock
                or TileID.IceBlock
                or TileID.CorruptIce
                or TileID.FleshIce
                or TileID.HallowedIce
                or TileID.Sand
                or TileID.HardenedSand
                or TileID.Sandstone
                or TileID.Mud
                or TileID.JungleGrass
                or TileID.CorruptGrass
                or TileID.CrimsonGrass
                or TileID.HallowedGrass
                or TileID.Ebonstone
                or TileID.Crimstone
                or TileID.Pearlstone
                or TileID.Ebonsand
                or TileID.Crimsand
                or TileID.Pearlsand
                or TileID.CorruptHardenedSand
                or TileID.CrimsonHardenedSand
                or TileID.HallowHardenedSand
                or TileID.CorruptSandstone
                or TileID.CrimsonSandstone
                or TileID.HallowSandstone;
        }

        private static bool IsBlendableWall(ushort wall)
        {
            return wall is WallID.DirtUnsafe
                or WallID.DirtUnsafe1
                or WallID.DirtUnsafe2
                or WallID.DirtUnsafe3
                or WallID.DirtUnsafe4
                or WallID.RocksUnsafe1
                or WallID.RocksUnsafe2
                or WallID.RocksUnsafe3
                or WallID.RocksUnsafe4
                or WallID.CaveUnsafe
                or WallID.Cave2Unsafe
                or WallID.Cave3Unsafe
                or WallID.Cave4Unsafe
                or WallID.Cave5Unsafe
                or WallID.Cave6Unsafe
                or WallID.Cave7Unsafe
                or WallID.Cave8Unsafe
                or WallID.MudUnsafe
                or WallID.JungleUnsafe
                or WallID.JungleUnsafe1
                or WallID.JungleUnsafe2
                or WallID.JungleUnsafe3
                or WallID.JungleUnsafe4
                or WallID.SnowWallUnsafe
                or WallID.IceUnsafe
                or WallID.HardenedSand
                or WallID.Sandstone
                or WallID.CorruptHardenedSand
                or WallID.CrimsonHardenedSand
                or WallID.HallowHardenedSand
                or WallID.CorruptSandstone
                or WallID.CrimsonSandstone
                or WallID.HallowSandstone
                or WallID.EbonstoneUnsafe
                or WallID.CrimstoneUnsafe
                or WallID.CorruptionUnsafe1
                or WallID.CorruptionUnsafe2
                or WallID.CorruptionUnsafe3
                or WallID.CorruptionUnsafe4
                or WallID.CrimsonUnsafe1
                or WallID.CrimsonUnsafe2
                or WallID.CrimsonUnsafe3
                or WallID.CrimsonUnsafe4
                or WallID.HallowUnsafe1
                or WallID.HallowUnsafe2
                or WallID.HallowUnsafe3
                or WallID.HallowUnsafe4
                or WallID.GrassUnsafe
                or WallID.CorruptGrassUnsafe
                or WallID.CrimsonGrassUnsafe
                or WallID.HallowedGrassUnsafe
                or WallID.FlowerUnsafe;
        }

        private static bool IsProtectedTile(Tile tile)
        {
            // Protect player-placed housing background walls AND modded background walls
            // (e.g., Thorium's Aquatic Depths marine/depths walls backing flooded water pockets)
            if (tile.WallType > WallID.None && (tile.WallType >= WallID.Count || Main.wallHouse[tile.WallType]))
                return true;

            if (!tile.HasTile)
                return false;

            ushort t = tile.TileType;
            // Protect modded tiles (e.g., Thorium Aquatic Depths / Blood Chamber, Calamity Abyss/structures, etc.)
            if (t >= TileID.Count)
                return true;

            return TileID.Sets.BasicChest[t]
                || Main.tileContainer[t]
                || IsDungeonBrick(t)
                || t is TileID.TeleportationPylon
                    or TileID.Beds
                    or TileID.Signs
                    or TileID.LihzahrdBrick
                    or TileID.LihzahrdAltar
                    or TileID.DemonAltar
                    or TileID.ShadowOrbs
                    or TileID.Heart
                    or TileID.LifeFruit
                    or TileID.ItemFrame
                    or TileID.WeaponsRack
                    or TileID.WeaponsRack2
                    or TileID.DisplayDoll
                    or TileID.HatRack
                    or TileID.LogicSensor
                    or TileID.FoodPlatter
                    or TileID.TargetDummy;
        }

        private static bool HasProtectedTileAbove(int x, int y)
        {
            if (y <= 1)
                return false;
            return IsProtectedTile(Main.tile[x, y - 1]);
        }

        private static float ValueNoise1D(float x, int seed)
        {
            int x0 = (int)Math.Floor(x);
            float fx = x - x0;
            float u = fx * fx * (3f - 2f * fx);
            float a = Hash01(x0, 0, seed);
            float b = Hash01(x0 + 1, 0, seed);
            return a + (b - a) * u;
        }

        private static float ValueNoise2D(float x, float y, int seed)
        {
            int x0 = (int)Math.Floor(x);
            int y0 = (int)Math.Floor(y);
            float fx = x - x0;
            float fy = y - y0;
            float u = fx * fx * (3f - 2f * fx);
            float v = fy * fy * (3f - 2f * fy);

            float c00 = Hash01(x0, y0, seed);
            float c10 = Hash01(x0 + 1, y0, seed);
            float c01 = Hash01(x0, y0 + 1, seed);
            float c11 = Hash01(x0 + 1, y0 + 1, seed);

            float nx0 = c00 + (c10 - c00) * u;
            float nx1 = c01 + (c11 - c01) * u;
            return nx0 + (nx1 - nx0) * v;
        }

        private static float FbmNoise2D(float x, float y, int seed)
        {
            float n1 = ValueNoise2D(x, y, seed);
            float n2 = ValueNoise2D(x * 2.3f, y * 2.3f, seed + 7919);
            return n1 * 0.7f + n2 * 0.3f;
        }

        private static float Hash01(int x, int y, int seed)
        {
            return (HashUInt(x, y, (uint)seed) & 0x00FFFFFFu) / 16777215f;
        }

        private readonly record struct BiomePalette(ushort SurfaceTile, ushort FillTile, ushort RockTile, ushort WallType, ushort DeepWallType);
    }
}
