using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Weak-referenced compatibility bridge for Fargo's Mutant Mod ("Fargowiltas") and
    /// Fargo's Souls Mod ("FargowiltasSouls") with zero hard mod dependencies.
    /// - Guards Split-Mode Void Dividers, foreign player clusters, and window borders during
    ///   Fargo world-wide Insta-Builders and massive explosives (Instabridge, Double Obsidian
    ///   Instabridge, Instatrack, City Buster, Instavator, Galactic Reformer, etc.).
    /// - Detects active Fargo's Souls bosses and Ritual/Arena projectiles for the Boss-Arena
    ///   treadmill shift lock, and shifts cached world-pixel Vector2 fields if an emergency shift occurs.
    /// - Tracks and syncs Fargo's Souls WorldSavingSystem arena coordinates (e.g., Cursed Coffin)
    ///   across shifts and reloads.
    /// </summary>
    internal static class FargosCompat
    {
        private enum BuilderGuardMode
        {
            None = 0,
            HorizontalBand = 1,
            FullHeight = 2
        }

        private sealed class TrackedWorldCoordField
        {
            public readonly FieldInfo Field;
            public readonly bool IsPixelScale;
            public int GlobalTileX = -1;
            public int LastLocalTileX = -1;

            public TrackedWorldCoordField(FieldInfo field, bool isPixelScale)
            {
                Field = field;
                IsPixelScale = isPixelScale;
            }
        }

        private readonly struct TileColumnSnapshot
        {
            public readonly int X;
            public readonly int MinY;
            public readonly int Height;
            public readonly TileTypeData[] Types;
            public readonly WallTypeData[] Walls;
            public readonly LiquidData[] Liquids;
            public readonly TileWallWireStateData[] States;
            public readonly TileWallBrightnessInvisibilityData[] Brightness;

            public TileColumnSnapshot(int x, int minY, int height)
            {
                X = x;
                MinY = minY;
                Height = height;
                Types = new TileTypeData[height];
                Walls = new WallTypeData[height];
                Liquids = new LiquidData[height];
                States = new TileWallWireStateData[height];
                Brightness = new TileWallBrightnessInvisibilityData[height];

                for (int dy = 0; dy < height; dy++)
                {
                    Tile tile = Main.tile[x, minY + dy];
                    Types[dy] = tile.Get<TileTypeData>();
                    Walls[dy] = tile.Get<WallTypeData>();
                    Liquids[dy] = tile.Get<LiquidData>();
                    States[dy] = tile.Get<TileWallWireStateData>();
                    Brightness[dy] = tile.Get<TileWallBrightnessInvisibilityData>();
                }
            }

            public void Restore()
            {
                for (int dy = 0; dy < Height; dy++)
                {
                    Tile tile = Main.tile[X, MinY + dy];
                    tile.Get<TileTypeData>() = Types[dy];
                    tile.Get<WallTypeData>() = Walls[dy];
                    tile.Get<LiquidData>() = Liquids[dy];
                    tile.Get<TileWallWireStateData>() = States[dy];
                    tile.Get<TileWallBrightnessInvisibilityData>() = Brightness[dy];
                }
            }
        }

        private static bool _initialized;
        private static bool _hookRegistered;
        private static Mod _fargosMutant;
        private static Mod _fargosSouls;
        private static FieldInfo _pyramidLocationField;
        private static readonly List<TrackedWorldCoordField> WorldCoordFields = new();
        private static readonly Dictionary<Type, FieldInfo[]> EntityVectorFieldsCache = new();
        private static readonly Dictionary<Type, BuilderGuardMode> ProjectileBuilderModeCache = new();
        private static readonly Dictionary<Type, bool> RitualProjectileCache = new();
        private static bool _loggedError;

        public static bool IsAnyFargoLoaded
        {
            get
            {
                EnsureInitialized();
                return _fargosMutant != null || _fargosSouls != null;
            }
        }

        public static bool IsSoulsLoaded
        {
            get
            {
                EnsureInitialized();
                return _fargosSouls != null;
            }
        }

        public static void Load()
        {
            ResetState();
            if (!_hookRegistered)
            {
                On_Projectile.Kill += HookProjectileKill;
                _hookRegistered = true;
            }
        }

        public static void Unload()
        {
            if (_hookRegistered)
            {
                On_Projectile.Kill -= HookProjectileKill;
                _hookRegistered = false;
            }
            ResetState();
        }

        public static void ClearWorldState()
        {
            for (int i = 0; i < WorldCoordFields.Count; i++)
            {
                WorldCoordFields[i].GlobalTileX = -1;
                WorldCoordFields[i].LastLocalTileX = -1;
            }
        }

        private static void ResetState()
        {
            _initialized = false;
            _fargosMutant = null;
            _fargosSouls = null;
            _pyramidLocationField = null;
            WorldCoordFields.Clear();
            EntityVectorFieldsCache.Clear();
            ProjectileBuilderModeCache.Clear();
            RitualProjectileCache.Clear();
            _loggedError = false;
        }

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            ModLoader.TryGetMod("Fargowiltas", out _fargosMutant);
            ModLoader.TryGetMod("FargowiltasSouls", out _fargosSouls);

            if (_fargosSouls != null)
            {
                DiscoverSoulsWorldCoordinateFields(_fargosSouls);
            }
        }

        private static void DiscoverSoulsWorldCoordinateFields(Mod soulsMod)
        {
            try
            {
                Assembly asm = soulsMod.Code;
                if (asm == null)
                    return;

                const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (ModSystem sys in soulsMod.GetContent<ModSystem>())
                {
                    if (sys == null)
                        continue;

                    Type t = sys.GetType();
                    if (t.Name == "PyramidGenSystem")
                    {
                        FieldInfo pyrField = t.GetField("PyramidLocation", staticFlags);
                        if (pyrField != null && pyrField.FieldType == typeof(Point))
                            _pyramidLocationField = pyrField;
                    }

                    if (t.Name.IndexOf("World", StringComparison.OrdinalIgnoreCase) < 0
                        && t.Name.IndexOf("Saving", StringComparison.OrdinalIgnoreCase) < 0
                        && t.Name.IndexOf("Coffin", StringComparison.OrdinalIgnoreCase) < 0
                        && t.Name.IndexOf("Pyramid", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    foreach (FieldInfo fi in t.GetFields(staticFlags))
                    {
                        if (fi.IsInitOnly || fi.IsLiteral)
                            continue;

                        string name = fi.Name;
                        bool looksLikeStructureCoord =
                            name.IndexOf("Coffin", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("Arena", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("Structure", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("Statue", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!looksLikeStructureCoord)
                            continue;

                        Type ft = fi.FieldType;
                        if (ft == typeof(Point) || ft == typeof(Point16) || ft == typeof(Rectangle))
                        {
                            WorldCoordFields.Add(new TrackedWorldCoordField(fi, isPixelScale: false));
                        }
                        else if (ft == typeof(Vector2))
                        {
                            WorldCoordFields.Add(new TrackedWorldCoordField(fi, isPixelScale: true));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce($"FargosCompat world coordinate discovery warning: {ex.Message}");
            }
        }

        private static void HookProjectileKill(On_Projectile.orig_Kill orig, Projectile self)
        {
            if (self == null
                || self.ModProjectile == null
                || !InfinityWorldSystem.IsInfinityWorld
                || InfinityWorldSystem.IsGeneratingStrip
                || SubworldLibraryCompat.IsSubworldActive
                || Main.netMode == NetmodeID.MultiplayerClient
                || !IsAnyFargoLoaded)
            {
                orig(self);
                return;
            }

            Mod projMod = self.ModProjectile.Mod;
            if (projMod != _fargosMutant && projMod != _fargosSouls)
            {
                orig(self);
                return;
            }

            BuilderGuardMode mode = GetBuilderGuardMode(self.ModProjectile.GetType());
            if (mode == BuilderGuardMode.None)
            {
                orig(self);
                return;
            }

            int projTileX = Math.Clamp((int)(self.Center.X / 16f), 0, InfinityWorldSystem.WindowWidth - 1);
            int projTileY = Math.Clamp((int)(self.Center.Y / 16f), 0, InfinityWorldSystem.WindowHeight - 1);
            WorldCluster ownerCluster = InfinityWorldSystem.GetClusterForLocalX(projTileX);

            int safeMinX;
            int safeMaxX;
            if (InfinityWorldSystem.IsSplitMode && ownerCluster != null && ownerCluster.Active)
            {
                safeMinX = Math.Clamp(ownerCluster.LocalStartX + 5, 5, InfinityWorldSystem.WindowWidth - 5);
                safeMaxX = Math.Clamp(ownerCluster.LocalEndX - 5, safeMinX, InfinityWorldSystem.WindowWidth - 5);
            }
            else
            {
                safeMinX = 5;
                safeMaxX = InfinityWorldSystem.WindowWidth - 5;
            }

            int minY = mode == BuilderGuardMode.HorizontalBand
                ? Math.Clamp(projTileY - 64, 0, InfinityWorldSystem.WindowHeight - 1)
                : 0;
            int maxY = mode == BuilderGuardMode.HorizontalBand
                ? Math.Clamp(projTileY + 64, minY + 1, InfinityWorldSystem.WindowHeight)
                : InfinityWorldSystem.WindowHeight;
            int bandHeight = maxY - minY;

            // Snapshot protected columns outside [safeMinX, safeMaxX)
            int protectedColCount = safeMinX + (InfinityWorldSystem.WindowWidth - safeMaxX);
            var savedColumns = new List<TileColumnSnapshot>(protectedColCount);
            for (int x = 0; x < safeMinX; x++)
                savedColumns.Add(new TileColumnSnapshot(x, minY, bandHeight));
            for (int x = safeMaxX; x < InfinityWorldSystem.WindowWidth; x++)
                savedColumns.Add(new TileColumnSnapshot(x, minY, bandHeight));

            // Snapshot Chests, Signs, and TileEntities outside [safeMinX, safeMaxX)
            var savedChests = new List<(int Slot, Chest Chest)>();
            for (int i = 0; i < Main.maxChests; i++)
            {
                Chest c = Main.chest[i];
                if (c != null && (c.x < safeMinX || c.x >= safeMaxX))
                    savedChests.Add((i, c));
            }

            var savedSigns = new List<(int Slot, Sign Sign)>();
            for (int i = 0; i < Sign.maxSigns; i++)
            {
                Sign s = Main.sign[i];
                if (s != null && (s.x < safeMinX || s.x >= safeMaxX))
                    savedSigns.Add((i, s));
            }

            List<TileEntity> savedTEs = null;
            lock (TileEntity.EntityCreationLock)
            {
                foreach (TileEntity te in TileEntity.ByID.Values)
                {
                    if (te.Position.X < safeMinX || te.Position.X >= safeMaxX)
                        (savedTEs ??= new List<TileEntity>()).Add(te);
                }
            }

            try
            {
                orig(self);
            }
            finally
            {
                for (int i = 0; i < savedColumns.Count; i++)
                    savedColumns[i].Restore();

                for (int i = 0; i < savedChests.Count; i++)
                    Main.chest[savedChests[i].Slot] = savedChests[i].Chest;

                for (int i = 0; i < savedSigns.Count; i++)
                    Main.sign[savedSigns[i].Slot] = savedSigns[i].Sign;

                if (savedTEs != null)
                {
                    lock (TileEntity.EntityCreationLock)
                    {
                        for (int i = 0; i < savedTEs.Count; i++)
                        {
                            TileEntity te = savedTEs[i];
                            TileEntity.ByID[te.ID] = te;
                            TileEntity.ByPosition[te.Position] = te;
                        }
                    }
                }

                // Cleanly re-frame the protected boundary columns
                if (safeMinX > 5)
                    InfinityWorldSystem.FrameTileColumns(Math.Max(5, safeMinX - 1), Math.Min(InfinityWorldSystem.WindowWidth - 6, safeMinX + 1));
                if (safeMaxX < InfinityWorldSystem.WindowWidth - 5)
                    InfinityWorldSystem.FrameTileColumns(Math.Max(5, safeMaxX - 1), Math.Min(InfinityWorldSystem.WindowWidth - 6, safeMaxX + 1));
            }
        }

        private static BuilderGuardMode GetBuilderGuardMode(Type projType)
        {
            if (ProjectileBuilderModeCache.TryGetValue(projType, out BuilderGuardMode cached))
                return cached;

            string name = projType.Name;
            BuilderGuardMode mode = BuilderGuardMode.None;

            if (name.IndexOf("Instabridge", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("DoubleObsidian", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Instatrack", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Skybridge", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                mode = BuilderGuardMode.HorizontalBand;
            }
            else if (name.IndexOf("CityBuster", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Instavator", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("GalacticReformer", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("LihzahrdInstactuation", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("InstaHouse", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("OmniBuilder", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                mode = BuilderGuardMode.FullHeight;
            }

            ProjectileBuilderModeCache[projType] = mode;
            return mode;
        }

        /// <summary>
        /// Returns true if an active Fargo's Souls boss or Ritual/Arena boundary projectile is inside the cluster.
        /// </summary>
        public static bool HasActiveRitualOrBossInCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active || !IsSoulsLoaded)
                return false;

            float minPixX = cluster.LocalStartX * 16f;
            float maxPixX = cluster.LocalEndX * 16f;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active || npc.ModNPC == null || npc.ModNPC.Mod != _fargosSouls)
                    continue;

                if (npc.Center.X < minPixX || npc.Center.X >= maxPixX)
                    continue;

                if (npc.boss)
                    return true;
            }

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile proj = Main.projectile[i];
                if (!proj.active || proj.ModProjectile == null || proj.ModProjectile.Mod != _fargosSouls)
                    continue;

                if (proj.Center.X < minPixX || proj.Center.X >= maxPixX)
                    continue;

                if (IsRitualProjectileType(proj.ModProjectile.GetType()))
                    return true;
            }

            return false;
        }

        private static bool IsRitualProjectileType(Type projType)
        {
            if (RitualProjectileCache.TryGetValue(projType, out bool cached))
                return cached;

            string name = projType.Name;
            bool isRitual = name.IndexOf("Ritual", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Arena", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Boundary", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Cage", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Coffin", StringComparison.OrdinalIgnoreCase) >= 0;

            RitualProjectileCache[projType] = isRitual;
            return isRitual;
        }

        /// <summary>
        /// Shifts cached world-pixel Vector2 fields on active Fargo's Souls ModNPCs and ModProjectiles
        /// if a treadmill shift occurs while they are active.
        /// </summary>
        public static void ShiftModEntityWorldVectors(object modEntity, float dxPixels, float minPixX, float maxPixX)
        {
            if (!IsSoulsLoaded)
                return;

            ModCompatUtils.ShiftModEntityWorldVectorsForMod(modEntity, _fargosSouls, EntityVectorFieldsCache, dxPixels, minPixX, maxPixX);
        }

        public static void ShiftWorldCoordinates(int dxTiles, int minTileX, int maxTileX)
        {
            if (dxTiles == 0 || !IsSoulsLoaded || WorldCoordFields.Count == 0)
                return;

            try
            {
                for (int i = 0; i < WorldCoordFields.Count; i++)
                {
                    TrackedWorldCoordField entry = WorldCoordFields[i];
                    if (!ModCompatUtils.TryReadStaticWorldCoord(entry.Field, entry.IsPixelScale, out int curTileX, out _, out _, out _, out object rawVal))
                        continue;

                    if (curTileX < minTileX || curTileX >= maxTileX)
                        continue;

                    int newTileX = curTileX + dxTiles;
                    if (ModCompatUtils.TryWriteStaticWorldCoordX(entry.Field, entry.IsPixelScale, rawVal, newTileX))
                    {
                        entry.LastLocalTileX = newTileX;
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce($"FargosCompat world coordinate shift warning: {ex.Message}");
            }
        }

        public static void SyncWorldCoordinatesForCurrentWindow()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || !IsSoulsLoaded || WorldCoordFields.Count == 0)
                return;

            try
            {
                for (int i = 0; i < WorldCoordFields.Count; i++)
                {
                    TrackedWorldCoordField entry = WorldCoordFields[i];
                    if (!ModCompatUtils.TryReadStaticWorldCoord(entry.Field, entry.IsPixelScale, out int curTileX, out _, out _, out _, out object rawVal))
                        continue;

                    // Capture initial GlobalTileX or detect when Fargo's Souls regenerated/placed a new arena (e.g. Coffin Roominator)
                    if (entry.GlobalTileX < 0 || (entry.LastLocalTileX >= 0 && curTileX != entry.LastLocalTileX))
                    {
                        if (curTileX >= 5 && curTileX < InfinityWorldSystem.WindowWidth - 5)
                        {
                            WorldCluster c = InfinityWorldSystem.GetClusterForLocalX(curTileX);
                            if (c != null && c.Active)
                            {
                                entry.GlobalTileX = c.LocalToGlobalX(curTileX);
                                entry.LastLocalTileX = curTileX;
                            }
                        }
                        continue;
                    }

                    WorldCluster targetCluster = InfinityWorldSystem.GetClusterForGlobalX(entry.GlobalTileX, margin: 10);
                    if (targetCluster != null)
                    {
                        int desiredLocalX = targetCluster.GlobalToLocalX(entry.GlobalTileX);
                        if (desiredLocalX >= 5 && desiredLocalX < InfinityWorldSystem.WindowWidth - 5 && desiredLocalX != curTileX)
                        {
                            if (ModCompatUtils.TryWriteStaticWorldCoordX(entry.Field, entry.IsPixelScale, rawVal, desiredLocalX))
                                entry.LastLocalTileX = desiredLocalX;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce($"FargosCompat world coordinate sync warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Saves and resets Fargo's Souls per-worldgen static PyramidLocation before generating a new strip
        /// so each continent places its Cursed Coffin Arena inside its own Pyramid instead of Strip 0's coordinates.
        /// </summary>
        public static Point? CaptureAndResetPyramidLocationForStripGen()
        {
            if (!IsSoulsLoaded || _pyramidLocationField == null)
                return null;

            try
            {
                if (_pyramidLocationField.GetValue(null) is Point saved)
                {
                    _pyramidLocationField.SetValue(null, Point.Zero);
                    return saved;
                }
            }
            catch
            {
            }

            return null;
        }

        public static void RestorePyramidLocationAfterStripGen(Point? saved)
        {
            if (!saved.HasValue || _pyramidLocationField == null)
                return;

            try
            {
                _pyramidLocationField.SetValue(null, saved.Value);
            }
            catch
            {
            }
        }

        private static void LogOnce(string message)
        {
            if (_loggedError)
                return;

            _loggedError = true;
            ModContent.GetInstance<infiniteworlds>()?.Logger.Warn(message);
        }
    }
}
