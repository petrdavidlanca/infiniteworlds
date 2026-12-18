using System;
using System.Reflection;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Weak-referenced compatibility bridge for SubworldLibrary (no hard mod dependency).
    /// Ensures Infinite Worlds stays completely dormant while inside or generating any subworld
    /// so main-world slices, maps, and registries are never touched or deleted.
    /// </summary>
    internal static class SubworldLibraryCompat
    {
        private static bool _initialized;
        private static Mod _subworldLib;
        private static PropertyInfo _currentProperty;
        private static FieldInfo _currentField;
        private static MethodInfo _anyActiveMethod;

        public static void Load()
        {
            _initialized = false;
            _subworldLib = null;
            _currentProperty = null;
            _currentField = null;
            _anyActiveMethod = null;
        }

        public static void Unload()
        {
            _initialized = false;
            _subworldLib = null;
            _currentProperty = null;
            _currentField = null;
            _anyActiveMethod = null;
        }

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            if (!ModLoader.TryGetMod("SubworldLibrary", out Mod mod) || mod == null)
                return;

            _subworldLib = mod;
            try
            {
                Type sysType = mod.Code?.GetType("SubworldLibrary.SubworldSystem");
                if (sysType != null)
                {
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    _currentProperty = sysType.GetProperty("Current", flags);
                    _currentField = sysType.GetField("Current", flags);
                    _anyActiveMethod = sysType.GetMethod("AnyActive", flags, Type.EmptyTypes);
                }
            }
            catch
            {
                _currentProperty = null;
                _currentField = null;
                _anyActiveMethod = null;
            }
        }

        public static bool IsSubworldActive
        {
            get
            {
                EnsureInitialized();
                if (_subworldLib == null)
                    return false;

                try
                {
                    if (_currentProperty != null)
                        return _currentProperty.GetValue(null) != null;

                    if (_currentField != null)
                        return _currentField.GetValue(null) != null;

                    if (_anyActiveMethod != null && _anyActiveMethod.Invoke(null, null) is bool active)
                        return active;

                    return _subworldLib.Call("Current") != null;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
}
