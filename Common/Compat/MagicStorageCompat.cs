using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace infiniteworlds
{
    /// <summary>
    /// Weak-referenced compatibility bridge for Magic Storage (no hard mod dependency).
    /// Keeps Magic Storage TileEntity Point16 links, open StoragePlayer UI state, and
    /// Locator / Portable Remote Access items synchronized across treadmill shifts,
    /// cross-slice boundaries, and cluster reloads.
    /// </summary>
    internal static class MagicStorageCompat
    {
        private sealed class PointFieldMap
        {
            public readonly List<FieldInfo> SinglePoints = new();
            public readonly List<FieldInfo> PointLists = new();
            public readonly List<FieldInfo> PointSets = new();
            public readonly List<FieldInfo> PointArrays = new();

            public bool HasAny =>
                SinglePoints.Count > 0 || PointLists.Count > 0 || PointSets.Count > 0 || PointArrays.Count > 0;
        }

        private static bool _initialized;
        private static Mod _magicStorage;
        private static Type _teStorageComponentType;
        private static Type _teStorageCenterType;
        private static FieldInfo _centerManagerField;
        private static FieldInfo _managerComponentsField;
        private static FieldInfo _managerFoundHeartField;
        private static FieldInfo _managerLocationCacheField;
        private static FieldInfo _componentLocationField;
        private static Type _storagePlayerType;
        private static FieldInfo _storageAccessField;
        private static PropertyInfo _storageAccessProperty;
        private static MethodInfo _closeStorageMethod;

        private static readonly Dictionary<Type, PointFieldMap> TileEntityFieldCache = new();
        private static readonly Dictionary<Type, (PropertyInfo Prop, FieldInfo Field)> LocatorLocationMemberCache = new();
        private static bool _loggedError;

        public static bool IsLoaded
        {
            get
            {
                EnsureInitialized();
                return _magicStorage != null;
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
            _magicStorage = null;
            _teStorageComponentType = null;
            _teStorageCenterType = null;
            _centerManagerField = null;
            _managerComponentsField = null;
            _managerFoundHeartField = null;
            _managerLocationCacheField = null;
            _componentLocationField = null;
            _storagePlayerType = null;
            _storageAccessField = null;
            _storageAccessProperty = null;
            _closeStorageMethod = null;
            TileEntityFieldCache.Clear();
            LocatorLocationMemberCache.Clear();
            _loggedError = false;
        }

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            if (!ModLoader.TryGetMod("MagicStorage", out Mod mod) || mod == null)
                return;

            _magicStorage = mod;

            try
            {
                Assembly asm = mod.Code;
                if (asm == null)
                    return;

                Type[] types = GetLoadableTypes(asm);
                const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                foreach (Type t in types)
                {
                    if (t == null)
                        continue;

                    if (_teStorageComponentType == null && t.Name == "TEStorageComponent" && typeof(ModTileEntity).IsAssignableFrom(t))
                    {
                        _teStorageComponentType = t;
                    }
                    else if (_teStorageCenterType == null && t.Name == "TEStorageCenter" && typeof(ModTileEntity).IsAssignableFrom(t))
                    {
                        _teStorageCenterType = t;
                        DiscoverConnectedComponentManagerMembers(t, instFlags);
                    }
                    else if (_storagePlayerType == null && t.Name == "StoragePlayer" && typeof(ModPlayer).IsAssignableFrom(t))
                    {
                        _storagePlayerType = t;
                        DiscoverStoragePlayerMembers(t, instFlags);
                    }
                    else if (!t.IsAbstract && typeof(ModItem).IsAssignableFrom(t))
                    {
                        var member = FindLocationPointMember(t);
                        if (member.Prop != null || member.Field != null)
                            LocatorLocationMemberCache[t] = member;
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce($"MagicStorageCompat init warning: {ex.Message}");
            }
        }

        private static Type[] GetLoadableTypes(Assembly asm)
        {
            try
            {
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types ?? Array.Empty<Type>();
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }

        private static void DiscoverStoragePlayerMembers(Type storagePlayerType, BindingFlags instFlags)
        {
            // Look for StorageAccess property or field (Point16)
            _storageAccessProperty = storagePlayerType.GetProperty("StorageAccess", instFlags);
            if (_storageAccessProperty != null && (_storageAccessProperty.PropertyType != typeof(Point16) || !_storageAccessProperty.CanRead))
                _storageAccessProperty = null;

            string[] candidateFieldNames = { "storageAccess", "StorageAccess", "<StorageAccess>k__BackingField" };
            foreach (string name in candidateFieldNames)
            {
                FieldInfo fi = storagePlayerType.GetField(name, instFlags);
                if (fi != null && fi.FieldType == typeof(Point16))
                {
                    _storageAccessField = fi;
                    break;
                }
            }

            if (_storageAccessField == null)
            {
                foreach (FieldInfo fi in storagePlayerType.GetFields(instFlags))
                {
                    if (fi.FieldType == typeof(Point16) && fi.Name.IndexOf("access", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _storageAccessField = fi;
                        break;
                    }
                }
            }

            _closeStorageMethod = storagePlayerType.GetMethod("CloseStorage", instFlags, null, Type.EmptyTypes, null);
        }

        private static void DiscoverConnectedComponentManagerMembers(Type teStorageCenterType, BindingFlags instFlags)
        {
            // Magic Storage 0.7+ stores connected unit/access Point16 locations inside TEStorageCenter._manager
            // (ConnectedComponentManager), which CheckForRemovedEntities() validates every Update() tick!
            _centerManagerField = teStorageCenterType.GetField("_manager", instFlags);
            if (_centerManagerField == null)
            {
                foreach (FieldInfo fi in teStorageCenterType.GetFields(instFlags))
                {
                    if (fi.FieldType.Name.IndexOf("ConnectedComponentManager", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _centerManagerField = fi;
                        break;
                    }
                }
            }

            if (_centerManagerField == null)
                return;

            Type mgrType = _centerManagerField.FieldType;
            _managerComponentsField = mgrType.GetField("_components", instFlags);
            _managerFoundHeartField = mgrType.GetField("_foundHeart", instFlags);
            _managerLocationCacheField = mgrType.GetField("_knownComponentLocationCache", instFlags);

            if (_managerComponentsField != null && _managerComponentsField.FieldType.IsGenericType)
            {
                Type compType = _managerComponentsField.FieldType.GetGenericArguments()[0];
                _componentLocationField = compType.GetField("location", instFlags);
            }
        }

        private static (PropertyInfo Prop, FieldInfo Field) FindLocationPointMember(Type itemType)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            PropertyInfo prop = null;
            FieldInfo field = null;

            for (Type cur = itemType; cur != null && cur != typeof(ModItem) && cur != typeof(object); cur = cur.BaseType)
            {
                if (prop == null)
                {
                    PropertyInfo pi = cur.GetProperty("Location", flags);
                    if (pi != null && pi.PropertyType == typeof(Point16) && pi.CanRead && pi.CanWrite)
                        prop = pi;
                }

                if (field == null)
                {
                    foreach (FieldInfo fi in cur.GetFields(flags))
                    {
                        if (fi.FieldType == typeof(Point16) && fi.Name.Equals("location", StringComparison.OrdinalIgnoreCase))
                        {
                            field = fi;
                            break;
                        }
                    }
                }

                if (prop != null && field != null)
                    break;
            }

            return (prop, field);
        }

        private static PointFieldMap GetOrBuildTileEntityFieldMap(Type teType)
        {
            if (TileEntityFieldCache.TryGetValue(teType, out PointFieldMap cached))
                return cached;

            var map = new PointFieldMap();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            // Walk only ModTileEntity subclasses (never into TileEntity itself so TileEntity.Position is untouched)
            for (Type cur = teType; cur != null && cur != typeof(ModTileEntity) && cur != typeof(TileEntity) && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (FieldInfo fi in cur.GetFields(flags))
                {
                    if (fi.IsStatic || fi.IsInitOnly && fi.FieldType == typeof(Point16))
                        continue;

                    string name = fi.Name;
                    if (name.IndexOf("Size", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Dimension", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Offset", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Anchor", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }

                    Type ft = fi.FieldType;
                    if (ft == typeof(Point16))
                        map.SinglePoints.Add(fi);
                    else if (ft == typeof(List<Point16>))
                        map.PointLists.Add(fi);
                    else if (ft == typeof(HashSet<Point16>))
                        map.PointSets.Add(fi);
                    else if (ft == typeof(Point16[]))
                        map.PointArrays.Add(fi);
                }
            }

            TileEntityFieldCache[teType] = map;
            return map;
        }

        public static bool IsMagicStorageTileEntity(TileEntity te)
        {
            if (te is not ModTileEntity mte)
                return false;

            EnsureInitialized();
            if (_magicStorage == null)
                return false;

            if (mte.Mod == _magicStorage)
                return true;

            return _teStorageComponentType != null && _teStorageComponentType.IsInstanceOfType(mte);
        }

        /// <summary>
        /// Shifts all internal Point16 coordinate fields/collections on a Magic Storage TileEntity by dxTiles.
        /// Leaves TileEntity.Position (handled by InfinityWorldSystem) and sentinel values (Y &lt;= 0 / NegativeOne) untouched.
        /// </summary>
        public static void ShiftTileEntityInternalPoints(TileEntity te, int dxTiles)
        {
            if (dxTiles == 0 || !IsMagicStorageTileEntity(te))
                return;

            try
            {
                PointFieldMap map = GetOrBuildTileEntityFieldMap(te.GetType());
                if (!map.HasAny)
                    return;

                for (int i = 0; i < map.SinglePoints.Count; i++)
                {
                    FieldInfo fi = map.SinglePoints[i];
                    if (fi.GetValue(te) is Point16 pt && TryShiftPoint(pt, dxTiles, out Point16 shifted))
                        fi.SetValue(te, shifted);
                }

                for (int i = 0; i < map.PointLists.Count; i++)
                {
                    if (map.PointLists[i].GetValue(te) is List<Point16> list)
                    {
                        for (int j = 0; j < list.Count; j++)
                        {
                            if (TryShiftPoint(list[j], dxTiles, out Point16 shifted))
                                list[j] = shifted;
                        }
                    }
                }

                for (int i = 0; i < map.PointArrays.Count; i++)
                {
                    if (map.PointArrays[i].GetValue(te) is Point16[] arr)
                    {
                        for (int j = 0; j < arr.Length; j++)
                        {
                            if (TryShiftPoint(arr[j], dxTiles, out Point16 shifted))
                                arr[j] = shifted;
                        }
                    }
                }

                for (int i = 0; i < map.PointSets.Count; i++)
                {
                    if (map.PointSets[i].GetValue(te) is HashSet<Point16> set && set.Count > 0)
                    {
                        ShiftPointHashSet(set, dxTiles);
                    }
                }

                // Shift Magic Storage 0.7+ TEStorageCenter._manager (ConnectedComponentManager) internal Point16 caches
                if (_teStorageCenterType != null && _centerManagerField != null && _teStorageCenterType.IsInstanceOfType(te))
                {
                    ShiftConnectedComponentManager(_centerManagerField.GetValue(te), dxTiles);
                }
            }
            catch (Exception ex)
            {
                LogOnce($"MagicStorageCompat TE shift warning: {ex.Message}");
            }
        }

        private static void ShiftConnectedComponentManager(object manager, int dxTiles)
        {
            if (manager == null)
                return;

            if (_managerFoundHeartField != null
                && _managerFoundHeartField.GetValue(manager) is Point16 heartPt
                && TryShiftPoint(heartPt, dxTiles, out Point16 shiftedHeart))
            {
                _managerFoundHeartField.SetValue(manager, shiftedHeart);
            }

            if (_managerComponentsField != null && _componentLocationField != null
                && _managerComponentsField.GetValue(manager) is IList compList)
            {
                for (int i = 0; i < compList.Count; i++)
                {
                    object comp = compList[i];
                    if (comp == null)
                        continue;

                    if (_componentLocationField.GetValue(comp) is Point16 loc
                        && TryShiftPoint(loc, dxTiles, out Point16 shiftedLoc))
                    {
                        _componentLocationField.SetValue(comp, shiftedLoc);
                        compList[i] = comp; // Re-assign in case Component is a struct value type
                    }
                }
            }

            if (_managerLocationCacheField != null
                && _managerLocationCacheField.GetValue(manager) is IDictionary cacheDict)
            {
                foreach (DictionaryEntry entry in cacheDict)
                {
                    if (entry.Value is HashSet<Point16> set && set.Count > 0)
                        ShiftPointHashSet(set, dxTiles);
                }
            }
        }

        private static void ShiftPointHashSet(HashSet<Point16> set, int dxTiles)
        {
            var rebuilt = new List<Point16>(set.Count);
            foreach (Point16 pt in set)
                rebuilt.Add(TryShiftPoint(pt, dxTiles, out Point16 shifted) ? shifted : pt);

            set.Clear();
            for (int j = 0; j < rebuilt.Count; j++)
                set.Add(rebuilt[j]);
        }

        /// <summary>
        /// Shifts a player's currently open Magic Storage UI access point and linked Locator/Portable Access items
        /// when their cluster shifts on the treadmill.
        /// </summary>
        public static void ShiftPlayerStorageState(Player player, int dxTiles, int minTileX, int maxTileX)
        {
            if (dxTiles == 0 || player == null || !player.active || !IsLoaded)
                return;

            try
            {
                ModPlayer sp = FindStoragePlayer(player);
                if (sp != null)
                {
                    Point16 current = GetStorageAccess(sp);
                    if (current.Y > 0 && current.X >= minTileX && current.X < maxTileX
                        && TryShiftPoint(current, dxTiles, out Point16 shifted))
                    {
                        SetStorageAccess(sp, shifted);
                    }
                }

                ShiftPlayerLocatorItems(player, dxTiles, minTileX, maxTileX);
            }
            catch (Exception ex)
            {
                LogOnce($"MagicStorageCompat player shift warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Cleanly closes any open Magic Storage UI for the given player (called on cluster reload/split/collapse).
        /// </summary>
        public static void CloseOpenStorage(Player player)
        {
            if (player == null || !player.active || !IsLoaded)
                return;

            try
            {
                ModPlayer sp = FindStoragePlayer(player);
                if (sp == null)
                    return;

                Point16 current = GetStorageAccess(sp);
                if (current.Y <= 0)
                    return;

                if (_closeStorageMethod != null)
                    _closeStorageMethod.Invoke(sp, null);
                else
                    SetStorageAccess(sp, Point16.NegativeOne);
            }
            catch (Exception ex)
            {
                LogOnce($"MagicStorageCompat close storage warning: {ex.Message}");
            }
        }

        public static bool IsLocatorItem(Item item)
        {
            if (item == null || item.IsAir || item.ModItem == null || !IsLoaded)
                return false;

            return LocatorLocationMemberCache.ContainsKey(item.ModItem.GetType());
        }

        public static bool TryGetLocatorLocation(Item item, out Point16 location)
        {
            location = Point16.NegativeOne;
            if (item == null || item.IsAir || item.ModItem == null || !IsLoaded)
                return false;

            if (!LocatorLocationMemberCache.TryGetValue(item.ModItem.GetType(), out var member))
                return false;

            try
            {
                object val = member.Prop != null
                    ? member.Prop.GetValue(item.ModItem)
                    : member.Field?.GetValue(item.ModItem);

                if (val is Point16 pt)
                {
                    location = pt;
                    return true;
                }
            }
            catch { }

            return false;
        }

        public static bool TrySetLocatorLocation(Item item, Point16 location)
        {
            if (item == null || item.IsAir || item.ModItem == null || !IsLoaded)
                return false;

            if (!LocatorLocationMemberCache.TryGetValue(item.ModItem.GetType(), out var member))
                return false;

            try
            {
                if (member.Prop != null)
                    member.Prop.SetValue(item.ModItem, location);
                else if (member.Field != null)
                    member.Field.SetValue(item.ModItem, location);
                else
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void SyncAllPlayerLocatorsForCurrentWindow()
        {
            if (!InfinityWorldSystem.IsInfinityWorld || !IsLoaded)
                return;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active)
                    SyncPlayerLocatorsForCurrentWindow(p);
            }
        }

        public static void SyncPlayerLocatorsForCurrentWindow(Player player)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || player == null || !player.active || !IsLoaded)
                return;

            try
            {
                Item[] inv = player.inventory;
                if (inv != null)
                {
                    for (int i = 0; i < inv.Length; i++)
                        SyncSingleLocatorItem(inv[i]);
                }

                if (!Main.dedServ && player.whoAmI == Main.myPlayer && Main.mouseItem != null && !Main.mouseItem.IsAir)
                    SyncSingleLocatorItem(Main.mouseItem);
            }
            catch (Exception ex)
            {
                LogOnce($"MagicStorageCompat locator sync warning: {ex.Message}");
            }
        }

        private static void ShiftPlayerLocatorItems(Player player, int dxTiles, int minTileX, int maxTileX)
        {
            if (LocatorLocationMemberCache.Count == 0)
                return;

            Item[] inv = player.inventory;
            if (inv != null)
            {
                for (int i = 0; i < inv.Length; i++)
                    ShiftSingleLocatorItem(inv[i], dxTiles, minTileX, maxTileX);
            }

            if (!Main.dedServ && player.whoAmI == Main.myPlayer && Main.mouseItem != null && !Main.mouseItem.IsAir)
                ShiftSingleLocatorItem(Main.mouseItem, dxTiles, minTileX, maxTileX);
        }

        private static void ShiftSingleLocatorItem(Item item, int dxTiles, int minTileX, int maxTileX)
        {
            if (!TryGetLocatorLocation(item, out Point16 loc) || loc.Y <= 0)
                return;

            if (loc.X < minTileX || loc.X >= maxTileX)
                return;

            if (!TryShiftPoint(loc, dxTiles, out Point16 shifted))
                return;

            if (TrySetLocatorLocation(item, shifted) && item.TryGetGlobalItem(out MagicStorageLocatorGlobalItem gItem))
                gItem.NotifyShifted(shifted);
        }

        private static void SyncSingleLocatorItem(Item item)
        {
            if (item == null || item.IsAir || !IsLocatorItem(item))
                return;

            if (item.TryGetGlobalItem(out MagicStorageLocatorGlobalItem gItem))
                gItem.SyncWithCurrentWindow(item);
        }

        private static ModPlayer FindStoragePlayer(Player player)
        {
            if (_storagePlayerType == null)
                return null;

            foreach (ModPlayer mp in player.ModPlayers)
            {
                if (_storagePlayerType.IsInstanceOfType(mp))
                    return mp;
            }
            return null;
        }

        private static Point16 GetStorageAccess(ModPlayer storagePlayer)
        {
            if (_storageAccessField != null && _storageAccessField.GetValue(storagePlayer) is Point16 fieldPt)
                return fieldPt;

            if (_storageAccessProperty != null && _storageAccessProperty.GetValue(storagePlayer) is Point16 propPt)
                return propPt;

            return Point16.NegativeOne;
        }

        private static void SetStorageAccess(ModPlayer storagePlayer, Point16 value)
        {
            if (_storageAccessField != null)
                _storageAccessField.SetValue(storagePlayer, value);
            else if (_storageAccessProperty != null && _storageAccessProperty.CanWrite)
                _storageAccessProperty.SetValue(storagePlayer, value);
        }

        private static bool TryShiftPoint(Point16 pt, int dxTiles, out Point16 shifted)
        {
            shifted = pt;
            // Preserve Magic Storage sentinels: Point16.NegativeOne (-1, -1) and uninitialized (0, 0) / invalid Y
            if (pt.Y <= 0)
                return false;

            int newX = pt.X + dxTiles;
            if (newX < short.MinValue || newX > short.MaxValue)
                return false;

            shifted = new Point16((short)newX, pt.Y);
            return true;
        }

        private static void LogOnce(string message)
        {
            if (_loggedError)
                return;

            _loggedError = true;
            ModContent.GetInstance<infiniteworlds>()?.Logger.Warn(message);
        }
    }

    /// <summary>
    /// Conditional GlobalItem that attaches ONLY to Magic Storage Locator / Portable Remote Access items.
    /// Persists the linked Storage Heart's Global X so Portable Storage Access stays bound across
    /// teleports, cluster reloads, and world save/reload cycles.
    /// </summary>
    public sealed class MagicStorageLocatorGlobalItem : GlobalItem
    {
        public int LinkedWorldId = -1;
        public int GlobalHeartX = -1;
        public int LastKnownLocalX = -1;
        public short LastKnownY = -1;

        public override bool InstancePerEntity => true;

        public override bool AppliesToEntity(Item entity, bool lateInstantiation)
        {
            return lateInstantiation && MagicStorageCompat.IsLocatorItem(entity);
        }

        public override GlobalItem Clone(Item from, Item to)
        {
            var copy = (MagicStorageLocatorGlobalItem)base.Clone(from, to);
            copy.LinkedWorldId = LinkedWorldId;
            copy.GlobalHeartX = GlobalHeartX;
            copy.LastKnownLocalX = LastKnownLocalX;
            copy.LastKnownY = LastKnownY;
            return copy;
        }

        internal void NotifyShifted(Point16 shifted)
        {
            LastKnownLocalX = shifted.X;
            LastKnownY = shifted.Y;
        }

        internal void SyncWithCurrentWindow(Item item)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || Main.worldID == 0)
                return;

            if (!MagicStorageCompat.TryGetLocatorLocation(item, out Point16 loc))
                return;

            if (loc.Y <= 0)
            {
                if (LinkedWorldId == Main.worldID)
                {
                    GlobalHeartX = -1;
                    LastKnownLocalX = -1;
                    LastKnownY = -1;
                }
                return;
            }

            if (LinkedWorldId == Main.worldID && GlobalHeartX >= 0)
            {
                // Detect if the player re-linked this locator to a different Heart in-game
                if (LastKnownLocalX >= 0 && (loc.X != LastKnownLocalX || loc.Y != LastKnownY))
                {
                    CaptureFromLocal(loc);
                    return;
                }

                // Heart is currently in a loaded cluster -> ensure local X matches the cluster's current window offset
                WorldCluster cluster = InfinityWorldSystem.GetClusterForGlobalX(GlobalHeartX, margin: 5);
                if (cluster != null)
                {
                    int targetLocalX = cluster.GlobalToLocalX(GlobalHeartX);
                    if (targetLocalX >= 0 && targetLocalX < InfinityWorldSystem.WindowWidth && targetLocalX != loc.X)
                    {
                        var updated = new Point16((short)targetLocalX, loc.Y);
                        if (MagicStorageCompat.TrySetLocatorLocation(item, updated))
                            loc = updated;
                    }
                    LastKnownLocalX = loc.X;
                    LastKnownY = loc.Y;
                }
                return;
            }

            // First time seeing this linked locator in the current Infinity World
            CaptureFromLocal(loc);
        }

        private void CaptureFromLocal(Point16 loc)
        {
            if (loc.X < 0 || loc.X >= InfinityWorldSystem.WindowWidth || loc.Y <= 0)
                return;

            WorldCluster cluster = InfinityWorldSystem.GetClusterForLocalX(loc.X);
            if (cluster == null || !cluster.Active)
                return;

            LinkedWorldId = Main.worldID;
            GlobalHeartX = cluster.LocalToGlobalX(loc.X);
            LastKnownLocalX = loc.X;
            LastKnownY = loc.Y;
        }

        public override void UpdateInventory(Item item, Player player)
        {
            if (InfinityWorldSystem.IsInfinityWorld && !InfinityWorldSystem.IsShifting)
                SyncWithCurrentWindow(item);
        }

        public override void SaveData(Item item, TagCompound tag)
        {
            if (LinkedWorldId > 0 && GlobalHeartX >= 0)
            {
                tag["IW_WorldId"] = LinkedWorldId;
                tag["IW_GlobalHeartX"] = GlobalHeartX;
                tag["IW_LastLocalX"] = LastKnownLocalX;
                tag["IW_LastY"] = LastKnownY;
            }
        }

        public override void LoadData(Item item, TagCompound tag)
        {
            LinkedWorldId = tag.ContainsKey("IW_WorldId") ? tag.GetInt("IW_WorldId") : -1;
            GlobalHeartX = tag.ContainsKey("IW_GlobalHeartX") ? tag.GetInt("IW_GlobalHeartX") : -1;
            LastKnownLocalX = tag.ContainsKey("IW_LastLocalX") ? tag.GetInt("IW_LastLocalX") : -1;
            LastKnownY = tag.ContainsKey("IW_LastY") ? tag.GetShort("IW_LastY") : (short)-1;
        }
    }
}
