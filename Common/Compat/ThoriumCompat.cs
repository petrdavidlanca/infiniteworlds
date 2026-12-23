using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    /// <summary>
    /// Weak-referenced compatibility bridge for Thorium Mod ("ThoriumMod") with zero hard dependency.
    /// - Captures, persists, and syncs per-continent Blood Chamber / Aquatic Depths world coordinates
    ///   (so tracking items such as Grim Pointer work across treadmill shifts and distant continents).
    /// - Seeds progression-aware Thorium Hardmode ores (Lodestone, Valadium, Illumite) onto newly
    ///   generated continents in Hardmode / post-Coznix / post-Plantera worlds.
    /// - Detects active Thorium bosses for the Boss-Arena treadmill shift lock and shifts cached
    ///   world-pixel Vector2 fields on active Thorium NPCs/Projectiles if an emergency shift occurs.
    /// </summary>
    internal static class ThoriumCompat
    {
        private sealed class TrackedCoordField
        {
            public readonly string Key;
            public readonly FieldInfo Field;
            public readonly bool IsPixelScale;
            public int FallbackGlobalTileX = -1;
            public int LastLocalTileX = -1;

            public TrackedCoordField(string key, FieldInfo field, bool isPixelScale)
            {
                Key = key;
                Field = field;
                IsPixelScale = isPixelScale;
            }
        }

        private readonly record struct StripCoordRecord(int GlobalTileX, int TileY, int ExtraW, int ExtraH);

        private static bool _initialized;
        private static Mod _thorium;
        private static ushort _lodestoneTileType;
        private static ushort _valadiumTileType;
        private static ushort _illumiteTileType;
        private static FieldInfo _lodestoneSpawnsField;
        private static FieldInfo _valadiumSpawnsField;
        private static FieldInfo _downedAllMechsField;
        private static MethodInfo _generateIllumiteChunksMethod;
        private static readonly List<TrackedCoordField> WorldCoordFields = new();
        private static readonly Dictionary<string, Dictionary<int, StripCoordRecord>> StripCoordsByField = new();
        private static readonly Dictionary<Type, FieldInfo[]> EntityVectorFieldsCache = new();
        private static bool _loggedError;

        public static bool IsLoaded
        {
            get
            {
                EnsureInitialized();
                return _thorium != null;
            }
        }

        public static void Load()
        {
            ResetState();
        }

        public static void Unload()
        {
            ResetState();
        }

        public static void ClearWorldState()
        {
            StripCoordsByField.Clear();
            for (int i = 0; i < WorldCoordFields.Count; i++)
            {
                WorldCoordFields[i].FallbackGlobalTileX = -1;
                WorldCoordFields[i].LastLocalTileX = -1;
            }
        }

        private static void ResetState()
        {
            _initialized = false;
            _thorium = null;
            _lodestoneTileType = 0;
            _valadiumTileType = 0;
            _illumiteTileType = 0;
            _lodestoneSpawnsField = null;
            _valadiumSpawnsField = null;
            _downedAllMechsField = null;
            _generateIllumiteChunksMethod = null;
            WorldCoordFields.Clear();
            StripCoordsByField.Clear();
            EntityVectorFieldsCache.Clear();
            _loggedError = false;
        }

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            if (!ModLoader.TryGetMod("ThoriumMod", out Mod mod) || mod == null)
                return;

            _thorium = mod;

            try
            {
                DiscoverHardmodeOres(mod);
                DiscoverProgressionMembers(mod);
                DiscoverWorldSystems(mod);
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat init warning: {ex.Message}");
            }
        }

        private static void DiscoverHardmodeOres(Mod mod)
        {
            _lodestoneTileType = FindOreTileType(mod, "Lodestone", "LodeStone", "LodestoneChunk", "LodestoneOre");
            _valadiumTileType = FindOreTileType(mod, "Valadium", "ValadiumChunk", "ValadiumOre");
            _illumiteTileType = FindOreTileType(mod, "Illumite", "IllumiteChunk", "IllumiteOre");
        }

        private static void DiscoverProgressionMembers(Mod mod)
        {
            const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            Assembly asm = mod.Code;
            if (asm == null)
                return;

            Type thoriumWorld = asm.GetType("ThoriumMod.ThoriumWorld");
            if (thoriumWorld != null)
            {
                _lodestoneSpawnsField = thoriumWorld.GetField("lodestoneSpawns", staticFlags);
                _valadiumSpawnsField = thoriumWorld.GetField("valadiumSpawns", staticFlags);
                _downedAllMechsField = thoriumWorld.GetField("downedAllMechs", staticFlags);
            }

            Type thoriumGlobalNpc = asm.GetType("ThoriumMod.NPCs.ThoriumGlobalNPC");
            if (thoriumGlobalNpc != null)
            {
                _generateIllumiteChunksMethod = thoriumGlobalNpc.GetMethod("GenerateIllumiteChunks", staticFlags, Type.EmptyTypes);
            }
        }

        private static ushort FindOreTileType(Mod mod, string keyword, params string[] preferredNames)
        {
            foreach (string name in preferredNames)
            {
                if (mod.TryFind<ModTile>(name, out ModTile exact)
                    && exact.Type >= TileID.Count
                    && Main.tileSolid[exact.Type]
                    && !Main.tileFrameImportant[exact.Type])
                {
                    return exact.Type;
                }
            }

            foreach (ModTile mt in mod.GetContent<ModTile>())
            {
                if (mt == null || mt.Type < TileID.Count)
                    continue;

                if (!Main.tileSolid[mt.Type] || Main.tileFrameImportant[mt.Type])
                    continue;

                string name = mt.Name;
                if (name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (TileID.Sets.Ore[mt.Type]
                    || name.IndexOf("Chunk", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Ore", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return mt.Type;
                }
            }

            return 0;
        }

        private static void DiscoverWorldSystems(Mod mod)
        {
            const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            foreach (ModSystem sys in mod.GetContent<ModSystem>())
            {
                if (sys == null)
                    continue;

                Type t = sys.GetType();
                foreach (FieldInfo fi in t.GetFields(staticFlags))
                {
                    if (fi.IsInitOnly || fi.IsLiteral)
                        continue;

                    string name = fi.Name;
                    Type ft = fi.FieldType;

                    if (ft == typeof(bool))
                        continue;

                    if (name.EndsWith("Default", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool looksLikeTrackedStructure =
                        name.IndexOf("BloodChamber", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("BloodAltar", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("AltarPosition", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Viscount", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Depths", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Aquatic", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (!looksLikeTrackedStructure)
                        continue;

                    string key = $"{t.Name}.{name}";
                    if (ft == typeof(Point) || ft == typeof(Point16) || ft == typeof(Rectangle))
                    {
                        WorldCoordFields.Add(new TrackedCoordField(key, fi, isPixelScale: false));
                    }
                    else if (ft == typeof(Vector2))
                    {
                        WorldCoordFields.Add(new TrackedCoordField(key, fi, isPixelScale: true));
                    }
                }
            }
        }

        /// <summary>
        /// Reads ThoriumMod.ThoriumWorld.lodestoneSpawns (incremented when Coznix, The Fallen Beholder is defeated).
        /// </summary>
        public static int GetLodestoneSpawns()
        {
            if (!IsLoaded || _lodestoneSpawnsField == null)
                return 0;

            try
            {
                return _lodestoneSpawnsField.GetValue(null) is int v && v > 0 ? v : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Reads ThoriumMod.ThoriumWorld.valadiumSpawns (incremented when Coznix, The Fallen Beholder is defeated).
        /// </summary>
        public static int GetValadiumSpawns()
        {
            if (!IsLoaded || _valadiumSpawnsField == null)
                return 0;

            try
            {
                return _valadiumSpawnsField.GetValue(null) is int v && v > 0 ? v : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Reads ThoriumMod.ThoriumWorld.downedAllMechs (the exact condition Thorium uses to generate Illumite Chunks).
        /// </summary>
        public static bool IsIllumiteUnlocked()
        {
            if (!IsLoaded || _downedAllMechsField == null)
                return false;

            try
            {
                return _downedAllMechsField.GetValue(null) is bool b && b;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Generates Thorium Mod's Hardmode ores (Lodestone, Valadium, Illumite) matching Thorium's exact
        /// FallenBeholder.OnBeholderDeath and ThoriumGlobalNPC.GenerateIllumiteChunks algorithms.
        /// </summary>
        public static void ApplyProgressionOresToGeneratedStrip(
            int cropStartX,
            int sliceCount,
            int lodestoneSpawns,
            int valadiumSpawns,
            bool illumiteUnlocked)
        {
            if (!Main.hardMode || !IsLoaded)
                return;

            try
            {
                ApplyLodestoneValadiumWaves(lodestoneSpawns, valadiumSpawns, cropStartX, sliceCount);
                if (illumiteUnlocked)
                    ApplyIllumiteChunksExact();
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat ore seeding warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Matches ThoriumMod.NPCs.BossFallenBeholder.FallenBeholder.OnBeholderDeath exactly:
        /// (stripWidth - 200) * (WindowHeight - 150 - rockLayer) / 7500 OreRunner calls per wave.
        /// </summary>
        public static void ApplyLodestoneValadiumWaves(int lodestoneWaveCount, int valadiumWaveCount, int cropStartX, int sliceCount)
        {
            if (!IsLoaded || (lodestoneWaveCount <= 0 && valadiumWaveCount <= 0))
                return;

            int stripWidth = sliceCount * InfinityWorldSystem.SliceWidth;
            int minX = Math.Clamp(cropStartX + 100, 10, InfinityWorldSystem.WindowWidth - 10);
            int maxX = Math.Clamp(cropStartX + stripWidth - 100, minX + 1, InfinityWorldSystem.WindowWidth - 10);
            int minY = Math.Clamp((int)Main.rockLayer, 50, InfinityWorldSystem.WindowHeight - 160);
            int maxY = Math.Clamp(InfinityWorldSystem.WindowHeight - 150, minY + 1, InfinityWorldSystem.WindowHeight - 10);
            int veinsPerWave = Math.Max(0, (int)(((stripWidth - 200) * (double)(InfinityWorldSystem.WindowHeight - 150 - Main.rockLayer)) / 7500.0));
            if (veinsPerWave <= 0)
                return;

            int minStrength = Main.expertMode ? 4 : 3;
            int maxStrength = Main.expertMode ? 8 : 6; // exclusive upper bound for UnifiedRandom.Next

            try
            {
                if (_lodestoneTileType >= TileID.Count)
                {
                    for (int w = 0; w < lodestoneWaveCount; w++)
                        RunThoriumOreWave(_lodestoneTileType, veinsPerWave, minX, maxX, minY, maxY, minStrength, maxStrength);
                }

                if (_valadiumTileType >= TileID.Count)
                {
                    for (int w = 0; w < valadiumWaveCount; w++)
                        RunThoriumOreWave(_valadiumTileType, veinsPerWave, minX, maxX, minY, maxY, minStrength, maxStrength);
                }
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat Lodestone/Valadium wave warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Invokes ThoriumMod.NPCs.ThoriumGlobalNPC.GenerateIllumiteChunks() directly for 1:1 parity with Thorium.
        /// </summary>
        public static void ApplyIllumiteChunksExact()
        {
            if (!IsLoaded)
                return;

            try
            {
                if (_generateIllumiteChunksMethod != null)
                {
                    _generateIllumiteChunksMethod.Invoke(null, null);
                    return;
                }
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat GenerateIllumiteChunks invoke warning: {ex.Message}");
            }

            // Fallback matching ThoriumGlobalNPC.GenerateIllumiteChunks() IL exactly
            if (_illumiteTileType >= TileID.Count)
                return;

            int minX = Math.Clamp(100, 10, InfinityWorldSystem.WindowWidth - 10);
            int maxX = Math.Clamp(InfinityWorldSystem.WindowWidth - 100, minX + 1, InfinityWorldSystem.WindowWidth - 10);
            int minY = Math.Clamp((int)Main.rockLayer, 50, InfinityWorldSystem.WindowHeight - 160);
            int maxY = Math.Clamp(InfinityWorldSystem.WindowHeight - 150, minY + 1, InfinityWorldSystem.WindowHeight - 10);
            int count = Math.Max(0, (int)(((InfinityWorldSystem.WindowWidth - 200) * (double)(InfinityWorldSystem.WindowHeight - 150 - Main.rockLayer)) / 8000.0));
            RunThoriumOreWave(_illumiteTileType, count, minX, maxX, minY, maxY, 3, 6);
        }

        private static void RunThoriumOreWave(
            ushort tileType,
            int veinCount,
            int minX,
            int maxX,
            int minY,
            int maxY,
            int minStrength,
            int maxStrengthExclusive)
        {
            var rand = WorldGen.genRand;
            for (int i = 0; i < veinCount; i++)
            {
                int x = rand.Next(minX, maxX);
                int y = rand.Next(minY, maxY);
                WorldGen.OreRunner(x, y, rand.Next(minStrength, maxStrengthExclusive), rand.Next(minStrength, maxStrengthExclusive), tileType);
            }
        }

        /// <summary>
        /// Captures Thorium structure coordinates (e.g., Blood Chamber / Aquatic Depths) immediately after
        /// a strip generates so each continent remembers its own structure positions.
        /// </summary>
        public static void CaptureStripCoordinates(int stripId, int cropStartX)
        {
            if (!IsLoaded || WorldCoordFields.Count == 0)
                return;

            int stripStartGlobalX = stripId * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth;

            try
            {
                for (int i = 0; i < WorldCoordFields.Count; i++)
                {
                    TrackedCoordField entry = WorldCoordFields[i];
                    if (!ModCompatUtils.TryReadStaticWorldCoord(entry.Field, entry.IsPixelScale, out int localTileX, out int tileY, out int extraW, out int extraH, out _))
                        continue;

                    if (localTileX < 5 || localTileX >= InfinityWorldSystem.WindowWidth - 5 || tileY <= 0)
                        continue;

                    int globalTileX = stripStartGlobalX + (localTileX - cropStartX);
                    if (!StripCoordsByField.TryGetValue(entry.Key, out var byStrip))
                    {
                        byStrip = new Dictionary<int, StripCoordRecord>();
                        StripCoordsByField[entry.Key] = byStrip;
                    }

                    byStrip[stripId] = new StripCoordRecord(globalTileX, tileY, extraW, extraH);
                }
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat capture strip coords warning: {ex.Message}");
            }
        }

        public static void ShiftWorldCoordinates(int dxTiles, int minTileX, int maxTileX)
        {
            if (dxTiles == 0 || !IsLoaded || WorldCoordFields.Count == 0)
                return;

            try
            {
                for (int i = 0; i < WorldCoordFields.Count; i++)
                {
                    TrackedCoordField entry = WorldCoordFields[i];
                    if (!ModCompatUtils.TryReadStaticWorldCoord(entry.Field, entry.IsPixelScale, out int curTileX, out _, out _, out _, out object rawVal))
                        continue;

                    if (curTileX < minTileX || curTileX >= maxTileX)
                        continue;

                    int newTileX = curTileX + dxTiles;
                    if (ModCompatUtils.TryWriteStaticWorldCoordX(entry.Field, entry.IsPixelScale, rawVal, newTileX))
                        entry.LastLocalTileX = newTileX;
                }
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat world coordinate shift warning: {ex.Message}");
            }
        }

        public static void SyncWorldCoordinatesForCurrentWindow()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || !IsLoaded || WorldCoordFields.Count == 0)
                return;

            try
            {
                int focusGlobalX = InfinityWorldSystem.GlobalSpawnX;
                if (!Main.dedServ && Main.LocalPlayer != null && Main.LocalPlayer.active)
                    focusGlobalX = InfinityWorldSystem.LocalToGlobalX((int)(Main.LocalPlayer.Center.X / 16f));

                for (int i = 0; i < WorldCoordFields.Count; i++)
                {
                    TrackedCoordField entry = WorldCoordFields[i];

                    bool isAltarPosition = entry.Field.FieldType == typeof(Vector2)
                        && entry.Key.EndsWith(".AltarPosition", StringComparison.OrdinalIgnoreCase);

                    // Prefer per-strip recorded coordinates for the closest currently-loaded continent
                    if (StripCoordsByField.TryGetValue(entry.Key, out var byStrip) && byStrip.Count > 0)
                    {
                        if (TryFindClosestLoadedStripCoord(byStrip, focusGlobalX, out int bestLocalX, out StripCoordRecord bestRec)
                            && bestLocalX >= 5 && bestLocalX < InfinityWorldSystem.WindowWidth - 5)
                        {
                            object rawVal = entry.Field.GetValue(null);
                            if (ModCompatUtils.TryWriteStaticWorldCoordFull(entry.Field, entry.IsPixelScale, rawVal, bestLocalX, bestRec.TileY, bestRec.ExtraW, bestRec.ExtraH))
                                entry.LastLocalTileX = bestLocalX;
                            continue;
                        }

                        if (isAltarPosition)
                        {
                            if (TryDeriveAltarFromBloodChamber(focusGlobalX, out int derivedLocalX, out int derivedY))
                            {
                                entry.Field.SetValue(null, new Vector2(derivedLocalX * 16f, derivedY * 16f));
                                entry.LastLocalTileX = derivedLocalX;
                            }
                            else
                            {
                                entry.Field.SetValue(null, new Vector2(-1f, -1f));
                                entry.LastLocalTileX = -1;
                            }
                            continue;
                        }
                    }
                    else if (isAltarPosition)
                    {
                        // Fallback for pre-fix worlds that saved BloodChamberBounds per strip without AltarPosition
                        if (TryDeriveAltarFromBloodChamber(focusGlobalX, out int derivedLocalX, out int derivedY))
                        {
                            entry.Field.SetValue(null, new Vector2(derivedLocalX * 16f, derivedY * 16f));
                            entry.LastLocalTileX = derivedLocalX;
                            continue;
                        }
                    }

                    // Fallback for existing pre-update worlds without per-strip records yet
                    if (!ModCompatUtils.TryReadStaticWorldCoord(entry.Field, entry.IsPixelScale, out int curTileX, out _, out _, out _, out object curRaw))
                        continue;

                    if (entry.FallbackGlobalTileX < 0 || (entry.LastLocalTileX >= 0 && curTileX != entry.LastLocalTileX))
                    {
                        if (curTileX >= 5 && curTileX < InfinityWorldSystem.WindowWidth - 5)
                        {
                            WorldCluster c = InfinityWorldSystem.GetClusterForLocalX(curTileX);
                            if (c != null && c.Active)
                            {
                                entry.FallbackGlobalTileX = c.LocalToGlobalX(curTileX);
                                entry.LastLocalTileX = curTileX;
                            }
                        }
                        continue;
                    }

                    WorldCluster target = InfinityWorldSystem.GetClusterForGlobalX(entry.FallbackGlobalTileX, margin: 10);
                    if (target != null)
                    {
                        int desiredLocalX = target.GlobalToLocalX(entry.FallbackGlobalTileX);
                        if (desiredLocalX >= 5 && desiredLocalX < InfinityWorldSystem.WindowWidth - 5 && desiredLocalX != curTileX)
                        {
                            if (ModCompatUtils.TryWriteStaticWorldCoordX(entry.Field, entry.IsPixelScale, curRaw, desiredLocalX))
                                entry.LastLocalTileX = desiredLocalX;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce($"ThoriumCompat world coordinate sync warning: {ex.Message}");
            }
        }

        private static bool TryFindClosestLoadedStripCoord(
            Dictionary<int, StripCoordRecord> byStrip,
            int focusGlobalX,
            out int bestLocalX,
            out StripCoordRecord bestRec)
        {
            bool found = false;
            int bestDist = int.MaxValue;
            bestLocalX = 0;
            bestRec = default;

            foreach (var kvp in byStrip)
            {
                StripCoordRecord rec = kvp.Value;
                WorldCluster c = InfinityWorldSystem.GetClusterForGlobalX(rec.GlobalTileX, margin: 10);
                if (c == null)
                    continue;

                int dist = Math.Abs(rec.GlobalTileX - focusGlobalX);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestLocalX = c.GlobalToLocalX(rec.GlobalTileX);
                    bestRec = rec;
                    found = true;
                }
            }

            return found;
        }

        private static bool TryDeriveAltarFromBloodChamber(int focusGlobalX, out int altarLocalX, out int altarY)
        {
            altarLocalX = -1;
            altarY = -1;

            if (!StripCoordsByField.TryGetValue("WorldGenerationSystem.BloodChamberBounds", out var chamberByStrip) || chamberByStrip.Count == 0)
                return false;

            if (!TryFindClosestLoadedStripCoord(chamberByStrip, focusGlobalX, out int chamberLocalX, out StripCoordRecord rec))
                return false;

            int candidateX = chamberLocalX + rec.ExtraW / 2;
            int candidateY = rec.TileY + rec.ExtraH - 4;
            if (candidateX < 5 || candidateX >= InfinityWorldSystem.WindowWidth - 5 || candidateY < 5 || candidateY >= InfinityWorldSystem.WindowHeight - 5)
                return false;

            altarLocalX = candidateX;
            altarY = candidateY;
            return true;
        }

        public static void SaveToTag(TagCompound tag)
        {
            if (StripCoordsByField.Count == 0)
                return;

            var list = new List<TagCompound>();
            foreach (var fieldKvp in StripCoordsByField)
            {
                foreach (var stripKvp in fieldKvp.Value)
                {
                    StripCoordRecord rec = stripKvp.Value;
                    list.Add(new TagCompound
                    {
                        ["K"] = fieldKvp.Key,
                        ["S"] = stripKvp.Key,
                        ["X"] = rec.GlobalTileX,
                        ["Y"] = rec.TileY,
                        ["W"] = rec.ExtraW,
                        ["H"] = rec.ExtraH
                    });
                }
            }

            if (list.Count > 0)
                tag["ThoriumStripCoords"] = list;
        }

        public static void LoadFromTag(TagCompound tag)
        {
            StripCoordsByField.Clear();
            if (!tag.ContainsKey("ThoriumStripCoords"))
                return;

            foreach (TagCompound entry in tag.GetList<TagCompound>("ThoriumStripCoords"))
            {
                string key = entry.GetString("K");
                if (string.IsNullOrEmpty(key))
                    continue;

                int stripId = entry.GetInt("S");
                var rec = new StripCoordRecord(
                    entry.GetInt("X"),
                    entry.GetInt("Y"),
                    entry.GetInt("W"),
                    entry.GetInt("H"));

                if (!StripCoordsByField.TryGetValue(key, out var byStrip))
                {
                    byStrip = new Dictionary<int, StripCoordRecord>();
                    StripCoordsByField[key] = byStrip;
                }

                byStrip[stripId] = rec;
            }
        }

        public static void WriteRegistry(BinaryWriter writer)
        {
            int total = 0;
            foreach (var byStrip in StripCoordsByField.Values)
                total += byStrip.Count;

            writer.Write(total);
            foreach (var fieldKvp in StripCoordsByField)
            {
                foreach (var stripKvp in fieldKvp.Value)
                {
                    StripCoordRecord rec = stripKvp.Value;
                    writer.Write(fieldKvp.Key);
                    writer.Write(stripKvp.Key);
                    writer.Write(rec.GlobalTileX);
                    writer.Write(rec.TileY);
                    writer.Write(rec.ExtraW);
                    writer.Write(rec.ExtraH);
                }
            }
        }

        public static void ReadRegistry(BinaryReader reader)
        {
            StripCoordsByField.Clear();
            int total = reader.ReadInt32();
            for (int i = 0; i < total; i++)
            {
                string key = reader.ReadString();
                int stripId = reader.ReadInt32();
                int gx = reader.ReadInt32();
                int y = reader.ReadInt32();
                int w = reader.ReadInt32();
                int h = reader.ReadInt32();

                if (!StripCoordsByField.TryGetValue(key, out var byStrip))
                {
                    byStrip = new Dictionary<int, StripCoordRecord>();
                    StripCoordsByField[key] = byStrip;
                }

                byStrip[stripId] = new StripCoordRecord(gx, y, w, h);
            }
        }

        public static bool HasActiveBossInCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active || !IsLoaded)
                return false;

            float minPixX = cluster.LocalStartX * 16f;
            float maxPixX = cluster.LocalEndX * 16f;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active || !npc.boss || npc.ModNPC == null || npc.ModNPC.Mod != _thorium)
                    continue;

                if (npc.Center.X >= minPixX && npc.Center.X < maxPixX)
                    return true;
            }

            return false;
        }

        public static void ShiftModEntityWorldVectors(object modEntity, float dxPixels, float minPixX, float maxPixX)
        {
            if (!IsLoaded)
                return;

            ModCompatUtils.ShiftModEntityWorldVectorsForMod(modEntity, _thorium, EntityVectorFieldsCache, dxPixels, minPixX, maxPixX);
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
