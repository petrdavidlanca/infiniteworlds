using System;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Weak-referenced compatibility bridge for The Stars Above ("StarsAbove") with zero hard dependency.
    /// - Detects active Stars Above main-world bosses and spatial/domain boundary projectiles for the
    ///   Boss-Arena treadmill shift lock.
    /// - Shifts cached world-pixel Vector2 fields on active Stars Above ModNPCs and ModProjectiles
    ///   if an emergency treadmill shift occurs mid-fight.
    /// (SubworldLibrary transitions for Observatory Hyperborea, Sea of Stars, Katabasis, and boss
    /// subworlds are handled jointly with SubworldLibraryCompat and ModWorldStateSnapshot.)
    /// </summary>
    internal static class StarsAboveCompat
    {
        private static bool _initialized;
        private static Mod _starsAbove;
        private static readonly Dictionary<Type, FieldInfo[]> EntityVectorFieldsCache = new();
        private static readonly Dictionary<Type, bool> DomainProjectileCache = new();

        public static bool IsLoaded
        {
            get
            {
                EnsureInitialized();
                return _starsAbove != null;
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

        private static void ResetState()
        {
            _initialized = false;
            _starsAbove = null;
            EntityVectorFieldsCache.Clear();
            DomainProjectileCache.Clear();
        }

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            ModLoader.TryGetMod("StarsAbove", out _starsAbove);
        }

        /// <summary>
        /// Returns true if an active Stars Above boss or spatial/domain boundary projectile is inside the cluster.
        /// </summary>
        public static bool HasActiveBossOrDomainInCluster(WorldCluster cluster)
        {
            if (cluster == null || !cluster.Active || !IsLoaded)
                return false;

            float minPixX = cluster.LocalStartX * 16f;
            float maxPixX = cluster.LocalEndX * 16f;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (!npc.active || npc.ModNPC == null || npc.ModNPC.Mod != _starsAbove)
                    continue;

                if (npc.Center.X < minPixX || npc.Center.X >= maxPixX)
                    continue;

                if (npc.boss)
                    return true;
            }

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile proj = Main.projectile[i];
                if (!proj.active || proj.ModProjectile == null || proj.ModProjectile.Mod != _starsAbove)
                    continue;

                if (proj.Center.X < minPixX || proj.Center.X >= maxPixX)
                    continue;

                if (IsDomainProjectileType(proj.ModProjectile.GetType()))
                    return true;
            }

            return false;
        }

        private static bool IsDomainProjectileType(Type projType)
        {
            if (DomainProjectileCache.TryGetValue(projType, out bool cached))
                return cached;

            string name = projType.Name;
            bool isDomain = name.IndexOf("Arena", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Domain", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Ritual", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Boundary", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Barrier", StringComparison.OrdinalIgnoreCase) >= 0;

            DomainProjectileCache[projType] = isDomain;
            return isDomain;
        }

        /// <summary>
        /// Shifts cached world-pixel Vector2 fields on active Stars Above ModNPCs and ModProjectiles
        /// if a treadmill shift occurs while they are active.
        /// </summary>
        public static void ShiftModEntityWorldVectors(object modEntity, float dxPixels, float minPixX, float maxPixX)
        {
            if (!IsLoaded)
                return;

            ModCompatUtils.ShiftModEntityWorldVectorsForMod(modEntity, _starsAbove, EntityVectorFieldsCache, dxPixels, minPixX, maxPixX);
        }
    }
}
