using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace infiniteworlds
{
    /// <summary>
    /// Shared cached-reflection utilities used by weak-referenced mod compatibility bridges
    /// (FargosCompat, StarsAboveCompat, ThoriumCompat).
    /// </summary>
    internal static class ModCompatUtils
    {
        public static void ShiftModEntityWorldVectorsForMod(
            object modEntity,
            Mod expectedMod,
            Dictionary<Type, FieldInfo[]> cache,
            float dxPixels,
            float minPixX,
            float maxPixX)
        {
            if (modEntity == null || expectedMod == null || dxPixels == 0f)
                return;

            Mod mod = modEntity switch
            {
                ModNPC mn => mn.Mod,
                ModProjectile mp => mp.Mod,
                _ => null
            };
            if (mod != expectedMod)
                return;

            ShiftWorldVectorsOnObject(modEntity, cache, dxPixels, minPixX, maxPixX);
        }

        public static void ShiftWorldVectorsOnObject(
            object instance,
            Dictionary<Type, FieldInfo[]> cache,
            float dxPixels,
            float minPixX,
            float maxPixX)
        {
            if (instance == null || dxPixels == 0f)
                return;

            try
            {
                Type t = instance.GetType();
                if (!cache.TryGetValue(t, out FieldInfo[] fields))
                {
                    fields = DiscoverWorldVectorFields(t);
                    cache[t] = fields;
                }

                if (fields.Length == 0)
                    return;

                float maxPixY = InfinityWorldSystem.WindowHeight * 16f;
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo fi = fields[i];
                    if (fi.GetValue(instance) is Vector2 v
                        && v.X >= minPixX && v.X < maxPixX
                        && v.Y > 160f && v.Y < maxPixY)
                    {
                        fi.SetValue(instance, new Vector2(v.X + dxPixels, v.Y));
                    }
                }
            }
            catch
            {
            }
        }

        public static bool TryReadStaticWorldCoord(
            FieldInfo field,
            bool isPixelScale,
            out int tileX,
            out int tileY,
            out int extraW,
            out int extraH,
            out object rawVal)
        {
            tileX = -1;
            tileY = -1;
            extraW = 0;
            extraH = 0;
            rawVal = field.GetValue(null);
            if (rawVal == null)
                return false;

            switch (rawVal)
            {
                case Point p when p.Y > 0:
                    tileX = p.X;
                    tileY = p.Y;
                    return true;
                case Point16 p16 when p16.Y > 0:
                    tileX = p16.X;
                    tileY = p16.Y;
                    return true;
                case Rectangle r when r.Y > 0 && r.Width > 0 && r.Height > 0:
                    tileX = r.X;
                    tileY = r.Y;
                    extraW = r.Width;
                    extraH = r.Height;
                    return true;
                case Vector2 v when v.Y > 160f:
                    tileX = isPixelScale ? (int)(v.X / 16f) : (int)v.X;
                    tileY = isPixelScale ? (int)(v.Y / 16f) : (int)v.Y;
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryWriteStaticWorldCoordX(FieldInfo field, bool isPixelScale, object rawVal, int newTileX)
        {
            switch (rawVal)
            {
                case Point p:
                    field.SetValue(null, new Point(newTileX, p.Y));
                    return true;
                case Point16 p16 when newTileX >= short.MinValue && newTileX <= short.MaxValue:
                    field.SetValue(null, new Point16((short)newTileX, p16.Y));
                    return true;
                case Rectangle r:
                    field.SetValue(null, new Rectangle(newTileX, r.Y, r.Width, r.Height));
                    return true;
                case Vector2 v:
                    float newX = isPixelScale ? newTileX * 16f + (v.X % 16f) : newTileX;
                    field.SetValue(null, new Vector2(newX, v.Y));
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryWriteStaticWorldCoordFull(
            FieldInfo field,
            bool isPixelScale,
            object rawVal,
            int newTileX,
            int tileY,
            int extraW,
            int extraH)
        {
            switch (rawVal)
            {
                case Point:
                    field.SetValue(null, new Point(newTileX, tileY));
                    return true;
                case Point16 when newTileX >= short.MinValue && newTileX <= short.MaxValue && tileY >= short.MinValue && tileY <= short.MaxValue:
                    field.SetValue(null, new Point16((short)newTileX, (short)tileY));
                    return true;
                case Rectangle:
                    field.SetValue(null, new Rectangle(newTileX, tileY, extraW, extraH));
                    return true;
                case Vector2:
                    float fx = isPixelScale ? newTileX * 16f : newTileX;
                    float fy = isPixelScale ? tileY * 16f : tileY;
                    field.SetValue(null, new Vector2(fx, fy));
                    return true;
                default:
                    return false;
            }
        }

        private static FieldInfo[] DiscoverWorldVectorFields(Type type)
        {
            var result = new List<FieldInfo>();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            for (Type cur = type; cur != null && cur != typeof(ModNPC) && cur != typeof(ModProjectile) && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (FieldInfo fi in cur.GetFields(flags))
                {
                    if (fi.FieldType != typeof(Vector2) || fi.IsStatic || fi.IsInitOnly)
                        continue;

                    string name = fi.Name;
                    if (name.IndexOf("Vel", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Dir", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Size", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Scale", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Offset", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Accel", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }

                    result.Add(fi);
                }
            }

            return result.Count > 0 ? result.ToArray() : Array.Empty<FieldInfo>();
        }
    }
}
