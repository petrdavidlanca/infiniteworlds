using System;

namespace infiniteworlds
{
    public sealed class WorldCluster
    {
        public int Id;
        public bool Active;
        public int LocalStartSlice;
        public int SliceCount;
        public int GlobalOriginSlice;
        public int EmptyTicks;

        public int LocalStartX => LocalStartSlice * InfinityWorldSystem.SliceWidth;
        public int LocalEndX => (LocalStartSlice + SliceCount) * InfinityWorldSystem.SliceWidth;
        public int LocalWidth => SliceCount * InfinityWorldSystem.SliceWidth;
        public int LocalCenterX => LocalStartX + LocalWidth / 2;

        public int GlobalStartSlice => GlobalOriginSlice;
        public int GlobalEndSlice => GlobalOriginSlice + SliceCount;
        public int GlobalStartX => GlobalOriginSlice * InfinityWorldSystem.SliceWidth;
        public int GlobalEndX => (GlobalOriginSlice + SliceCount) * InfinityWorldSystem.SliceWidth;

        public int GetGlobalSliceAtOffset(int offset)
        {
            return InfinityWorldSystem.WrapGlobalSlice(GlobalOriginSlice + offset);
        }

        public bool ContainsLocalX(int localX, int margin = 0)
        {
            return Active && localX >= LocalStartX + margin && localX < LocalEndX - margin;
        }

        public bool ContainsGlobalX(int globalX, int margin = 0)
        {
            if (!Active)
                return false;

            if (InfinityWorldSystem.LoopSliceCount <= 0)
                return globalX >= GlobalStartX + margin && globalX < GlobalEndX - margin;

            int loopWidth = InfinityWorldSystem.LoopSliceCount * InfinityWorldSystem.SliceWidth;
            int wrappedX = InfinityWorldSystem.WrapGlobalX(globalX);
            int originX = InfinityWorldSystem.WrapGlobalSlice(GlobalOriginSlice) * InfinityWorldSystem.SliceWidth;
            int delta = wrappedX - originX;
            if (delta < 0)
                delta += loopWidth;
            return delta >= margin && delta < LocalWidth - margin;
        }

        public bool ContainsGlobalSlice(int globalSlice)
        {
            if (!Active)
                return false;

            if (InfinityWorldSystem.LoopSliceCount <= 0)
                return globalSlice >= GlobalStartSlice && globalSlice < GlobalEndSlice;

            int loopCount = InfinityWorldSystem.LoopSliceCount;
            int wrapped = InfinityWorldSystem.WrapGlobalSlice(globalSlice);
            int origin = InfinityWorldSystem.WrapGlobalSlice(GlobalOriginSlice);
            int delta = wrapped - origin;
            if (delta < 0)
                delta += loopCount;
            return delta >= 0 && delta < SliceCount;
        }

        public int LocalToGlobalX(int localX)
        {
            return InfinityWorldSystem.WrapGlobalX(GlobalStartX + (localX - LocalStartX));
        }

        public int GlobalToLocalX(int globalX)
        {
            if (InfinityWorldSystem.LoopSliceCount <= 0)
                return LocalStartX + (globalX - GlobalStartX);

            int loopWidth = InfinityWorldSystem.LoopSliceCount * InfinityWorldSystem.SliceWidth;
            int wrappedX = InfinityWorldSystem.WrapGlobalX(globalX);
            int originX = InfinityWorldSystem.WrapGlobalSlice(GlobalOriginSlice) * InfinityWorldSystem.SliceWidth;
            int delta = wrappedX - originX;
            if (delta < 0)
                delta += loopWidth;
            if (delta >= LocalWidth && delta > loopWidth / 2)
                delta -= loopWidth;
            return LocalStartX + delta;
        }

        public float LocalToGlobalPixelX(float localPixelX)
        {
            float raw = GlobalStartX * 16f + (localPixelX - LocalStartX * 16f);
            if (InfinityWorldSystem.LoopSliceCount <= 0)
                return raw;

            float startPix = InfinityWorldSystem.LoopStartSlice * InfinityWorldSystem.SliceWidth * 16f;
            float loopPix = InfinityWorldSystem.LoopSliceCount * InfinityWorldSystem.SliceWidth * 16f;
            float rel = (raw - startPix) % loopPix;
            if (rel < 0f)
                rel += loopPix;
            return startPix + rel;
        }

        public float GlobalToLocalPixelX(float globalPixelX)
        {
            if (InfinityWorldSystem.LoopSliceCount <= 0)
                return LocalStartX * 16f + (globalPixelX - GlobalStartX * 16f);

            float startPix = InfinityWorldSystem.LoopStartSlice * InfinityWorldSystem.SliceWidth * 16f;
            float loopPix = InfinityWorldSystem.LoopSliceCount * InfinityWorldSystem.SliceWidth * 16f;
            float relTarget = (globalPixelX - startPix) % loopPix;
            if (relTarget < 0f)
                relTarget += loopPix;

            float originPix = InfinityWorldSystem.WrapGlobalSlice(GlobalOriginSlice) * InfinityWorldSystem.SliceWidth * 16f;
            float delta = (startPix + relTarget) - originPix;
            if (delta < 0f)
                delta += loopPix;
            return LocalStartX * 16f + delta;
        }

        public static (int StartSlice, int SliceCount)[] GetSplitSlotLayout(int windowSlices, bool denseLarge = false)
        {
            return windowSlices switch
            {
                21 => new[] { (0, 10), (11, 10) },                                          // Small (4200): 2 slots + 1 divider (slice 10)
                32 => new[] { (0, 10), (11, 10), (22, 10) },                                // Medium (6400): 3 slots + 2 dividers (10, 21)
                42 when denseLarge => new[] { (0, 8), (9, 7), (17, 8), (26, 7), (34, 8) },  // Large Dense (8400): 5 slots + 4 dividers (8, 16, 25, 33)
                42 => new[] { (0, 10), (11, 10), (22, 9), (32, 10) },                       // Large Standard (8400): 4 slots + 3 dividers (10, 21, 31)
                _ => new[] { (0, windowSlices) }
            };
        }

        public static int[] GetDividerSlices(int windowSlices, bool denseLarge = false)
        {
            return windowSlices switch
            {
                21 => new[] { 10 },
                32 => new[] { 10, 21 },
                42 when denseLarge => new[] { 8, 16, 25, 33 },
                42 => new[] { 10, 21, 31 },
                _ => Array.Empty<int>()
            };
        }
    }
}
