using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;

namespace infiniteworlds
{
    /// <summary>
    /// Interactive Continent Atlas ribbon drawn along the bottom of the fullscreen map.
    /// Displays discovered continents, Corruption/Crimson accents, your personal bed, online teammates,
    /// and clickable Pylons for one-click cross-continent navigation.
    /// </summary>
    public static class ContinentAtlasOverlay
    {
        private static int _scrollOffset;

        // Reusable scratch collections to eliminate per-frame GC allocations while the fullscreen map is open
        private static readonly HashSet<int> StripSetScratch = new();
        private static readonly List<int> SortedStripsScratch = new(32);
        private static readonly Dictionary<int, List<GlobalPylonSystem.GlobalPylonRecord>> PylonsByStripScratch = new();
        private static readonly Dictionary<int, List<Player>> PlayersByStripScratch = new();
        private static readonly Stack<List<GlobalPylonSystem.GlobalPylonRecord>> PylonListPool = new();
        private static readonly Stack<List<Player>> PlayerListPool = new();

        private static int _cachedHeaderCount = -1;
        private static GameCulture _cachedHeaderCulture;
        private static string _cachedHeaderText = string.Empty;
        private static float _cachedHeaderWidth;

        public static void ResetScroll()
        {
            _scrollOffset = 0;
        }

        internal static void ClearCaches()
        {
            _scrollOffset = 0;
            StripSetScratch.Clear();
            SortedStripsScratch.Clear();
            PylonsByStripScratch.Clear();
            PlayersByStripScratch.Clear();
            PylonListPool.Clear();
            PlayerListPool.Clear();
            _cachedHeaderCount = -1;
            _cachedHeaderCulture = null;
            _cachedHeaderText = string.Empty;
        }

        public static void Draw(ref string mouseText)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || SubworldLibraryCompat.IsSubworldActive || !Main.mapFullscreen || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            SpriteBatch sb = Main.spriteBatch;
            Texture2D pixel = TextureAssets.MagicPixel.Value;
            if (sb == null || pixel == null)
                return;

            int localGlobalX = InfinityWorldSystem.LocalToGlobalX((int)(Main.LocalPlayer.Center.X / 16f));
            int currentStripId = InfinityWorldSystem.GetStripId(localGlobalX / InfinityWorldSystem.SliceWidth);
            int spawnStripId = InfinityWorldSystem.GetStripId(InfinityWorldSystem.GlobalSpawnX / InfinityWorldSystem.SliceWidth);

            var spawnPlayer = Main.LocalPlayer.GetModPlayer<InfinitySpawnPlayer>();
            int bedStripId = spawnPlayer.HasGlobalBed
                ? InfinityWorldSystem.GetStripId(spawnPlayer.GlobalBedX / InfinityWorldSystem.SliceWidth)
                : -1;

            GatherAtlasData(currentStripId, spawnStripId, bedStripId);
            if (SortedStripsScratch.Count == 0)
                return;

            int maxBarWidth = Math.Clamp(Main.screenWidth - 260, 320, 920);
            const int cardWidth = 84;
            const int gap = 6;
            const int arrowWidth = 26;
            int innerWidth = maxBarWidth - arrowWidth * 2 - 20;
            int maxVisible = Math.Max(1, innerWidth / (cardWidth + gap));
            int visibleCount = Math.Min(SortedStripsScratch.Count, maxVisible);

            int maxScroll = Math.Max(0, SortedStripsScratch.Count - visibleCount);
            _scrollOffset = Math.Clamp(_scrollOffset, 0, maxScroll);

            int contentWidth = visibleCount * cardWidth + Math.Max(0, visibleCount - 1) * gap;
            int barWidth = contentWidth + (maxScroll > 0 ? arrowWidth * 2 + 24 : 20);
            const int barHeight = 62;
            int barX = (Main.screenWidth - barWidth) / 2;
            int barY = Main.screenHeight - 108;

            var barRect = new Rectangle(barX, barY, barWidth, barHeight);
            Point mouse = new Point(Main.mouseX, Main.mouseY);

            sb.Draw(pixel, barRect, new Color(12, 22, 38, 205));
            DrawBorder(sb, pixel, barRect, new Color(70, 130, 180, 220), 2);
            DrawHeader(sb, barX, barY, barWidth, SortedStripsScratch.Count);

            if (maxScroll > 0)
                DrawScrollButtons(sb, pixel, barX, barY, barWidth, barHeight, arrowWidth, maxScroll, mouse);

            int cardsStartX = barX + (maxScroll > 0 ? arrowWidth + 12 : 10);
            bool playerAlive = !Main.LocalPlayer.dead;
            bool isNearPylon = playerAlive && TeleportPylonsSystem.IsPlayerNearAPylon(Main.LocalPlayer);
            bool hasUnityPotion = playerAlive && Main.LocalPlayer.team > 0 && Main.LocalPlayer.HasUnityPotion();
            Texture2D pylonSheet = TextureAssets.Extra[ExtrasID.PylonMapIcons]?.Value;
            Texture2D bedTex = TextureAssets.SpawnBed?.Value;

            for (int v = 0; v < visibleCount; v++)
            {
                int stripId = SortedStripsScratch[_scrollOffset + v];
                int cx = cardsStartX + v * (cardWidth + gap);
                var cardRect = new Rectangle(cx, barY + 6, cardWidth, barHeight - 12);

                DrawContinentCard(
                    sb, pixel, pylonSheet, bedTex, cardRect, mouse, stripId,
                    currentStripId, spawnStripId, bedStripId, spawnPlayer,
                    isNearPylon, hasUnityPotion, ref mouseText);
            }
        }

        private static void GatherAtlasData(int currentStripId, int spawnStripId, int bedStripId)
        {
            StripSetScratch.Clear();
            SortedStripsScratch.Clear();

            foreach (var list in PylonsByStripScratch.Values)
            {
                list.Clear();
                PylonListPool.Push(list);
            }
            PylonsByStripScratch.Clear();

            foreach (var list in PlayersByStripScratch.Values)
            {
                list.Clear();
                PlayerListPool.Push(list);
            }
            PlayersByStripScratch.Clear();

            StripSetScratch.Add(currentStripId);
            StripSetScratch.Add(spawnStripId);
            if (bedStripId >= 0)
                StripSetScratch.Add(bedStripId);

            foreach (StripMetadata meta in StripMetadataSystem.AllStrips)
                StripSetScratch.Add(meta.StripId);

            foreach (GlobalPylonSystem.GlobalPylonRecord p in GlobalPylonSystem.RegisteredPylons)
            {
                int sid = InfinityWorldSystem.GetStripId(p.GlobalTileX / InfinityWorldSystem.SliceWidth);
                StripSetScratch.Add(sid);
                if (!PylonsByStripScratch.TryGetValue(sid, out var list))
                {
                    list = PylonListPool.Count > 0 ? PylonListPool.Pop() : new List<GlobalPylonSystem.GlobalPylonRecord>(4);
                    PylonsByStripScratch[sid] = list;
                }
                list.Add(p);
            }

            foreach (var list in PylonsByStripScratch.Values)
            {
                if (list.Count > 1)
                    list.Sort((a, b) => a.GlobalTileX.CompareTo(b.GlobalTileX));
            }

            int localTeam = Main.LocalPlayer.team;
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active || p.dead)
                    continue;

                // Respect PvP team visibility (show self + teammates on same team)
                if (i != Main.myPlayer && p.team != localTeam)
                    continue;

                int pGlobalX = InfinityWorldSystem.LocalToGlobalX((int)(p.Center.X / 16f));
                int sid = InfinityWorldSystem.GetStripId(pGlobalX / InfinityWorldSystem.SliceWidth);
                StripSetScratch.Add(sid);
                if (!PlayersByStripScratch.TryGetValue(sid, out var list))
                {
                    list = PlayerListPool.Count > 0 ? PlayerListPool.Pop() : new List<Player>(4);
                    PlayersByStripScratch[sid] = list;
                }
                list.Add(p);
            }

            foreach (int sid in StripSetScratch)
                SortedStripsScratch.Add(sid);
            SortedStripsScratch.Sort();
        }

        private static void DrawHeader(SpriteBatch sb, int barX, int barY, int barWidth, int discoveredCount)
        {
            GameCulture culture = LanguageManager.Instance.ActiveCulture;
            if (discoveredCount != _cachedHeaderCount || culture != _cachedHeaderCulture)
            {
                _cachedHeaderCount = discoveredCount;
                _cachedHeaderCulture = culture;
                string key = discoveredCount == 1 ? "Map.AtlasHeaderSingle" : "Map.AtlasHeader";
                _cachedHeaderText = ModLocalization.Format(key, discoveredCount);
                _cachedHeaderWidth = FontAssets.MouseText.Value.MeasureString(_cachedHeaderText).X * 0.72f;
            }

            Utils.DrawBorderStringFourWay(
                sb,
                FontAssets.MouseText.Value,
                _cachedHeaderText,
                barX + (barWidth - _cachedHeaderWidth) * 0.5f,
                barY - 18f,
                Color.LightSkyBlue,
                Color.Black,
                Vector2.Zero,
                0.72f);
        }

        private static void DrawScrollButtons(SpriteBatch sb, Texture2D pixel, int barX, int barY, int barWidth, int barHeight, int arrowWidth, int maxScroll, Point mouse)
        {
            var leftBtn = new Rectangle(barX + 6, barY + 12, arrowWidth, barHeight - 24);
            bool canLeft = _scrollOffset > 0;
            bool leftHover = canLeft && leftBtn.Contains(mouse);
            sb.Draw(pixel, leftBtn, leftHover ? new Color(55, 95, 145, 220) : new Color(25, 45, 70, 200));
            DrawBorder(sb, pixel, leftBtn, new Color(100, 160, 210, 200), 1);
            Utils.DrawBorderString(sb, "<", new Vector2(leftBtn.X + 7, leftBtn.Y + 8), canLeft ? Color.White : Color.Gray, 0.85f);
            if (leftHover && Main.mouseLeft && Main.mouseLeftRelease)
            {
                Main.mouseLeftRelease = false;
                _scrollOffset = Math.Max(0, _scrollOffset - 1);
            }

            var rightBtn = new Rectangle(barX + barWidth - arrowWidth - 6, barY + 12, arrowWidth, barHeight - 24);
            bool canRight = _scrollOffset < maxScroll;
            bool rightHover = canRight && rightBtn.Contains(mouse);
            sb.Draw(pixel, rightBtn, rightHover ? new Color(55, 95, 145, 220) : new Color(25, 45, 70, 200));
            DrawBorder(sb, pixel, rightBtn, new Color(100, 160, 210, 200), 1);
            Utils.DrawBorderString(sb, ">", new Vector2(rightBtn.X + 8, rightBtn.Y + 8), canRight ? Color.White : Color.Gray, 0.85f);
            if (rightHover && Main.mouseLeft && Main.mouseLeftRelease)
            {
                Main.mouseLeftRelease = false;
                _scrollOffset = Math.Min(maxScroll, _scrollOffset + 1);
            }
        }

        private static void DrawContinentCard(
            SpriteBatch sb,
            Texture2D pixel,
            Texture2D pylonSheet,
            Texture2D bedTex,
            Rectangle cardRect,
            Point mouse,
            int stripId,
            int currentStripId,
            int spawnStripId,
            int bedStripId,
            InfinitySpawnPlayer spawnPlayer,
            bool isNearPylon,
            bool hasUnityPotion,
            ref string mouseText)
        {
            bool cardHover = cardRect.Contains(mouse);
            bool isCurrent = stripId == currentStripId;
            bool isSpawn = stripId == spawnStripId;
            bool hasMeta = StripMetadataSystem.TryGet(stripId, out StripMetadata meta);

            Color cardBg = isCurrent
                ? new Color(36, 62, 92, 230)
                : (cardHover ? new Color(30, 48, 72, 225) : new Color(20, 32, 48, 215));
            Color borderCol = isCurrent
                ? Color.Gold
                : (isSpawn ? Color.MediumAquamarine : new Color(65, 100, 135, 200));

            sb.Draw(pixel, cardRect, cardBg);
            DrawBorder(sb, pixel, cardRect, borderCol, isCurrent ? 2 : 1);

            Color accent = hasMeta
                ? (meta.Flavor != StripFlavor.Normal ? Color.Gold : (meta.IsCrimson ? new Color(200, 65, 75) : new Color(145, 95, 215)))
                : new Color(90, 140, 110);
            sb.Draw(pixel, new Rectangle(cardRect.X + 2, cardRect.Y + 2, cardRect.Width - 4, 3), accent);

            bool hasCustomName = hasMeta && !string.IsNullOrWhiteSpace(meta.CustomName);
            string title;
            if (hasCustomName)
            {
                int playerDots = PlayersByStripScratch.TryGetValue(stripId, out var dotPlayers) ? Math.Min(dotPlayers.Count, 3) : 0;
                float maxTitleWidth = playerDots > 0
                    ? Math.Max(36f, cardRect.Width - 10 - playerDots * 10)
                    : cardRect.Width - 10;
                title = TruncateToWidth(meta.CustomName, 0.68f, maxTitleWidth);
            }
            else
            {
                title = isSpawn ? $"#{stripId}*" : $"#{stripId}";
            }

            Utils.DrawBorderStringFourWay(
                sb,
                FontAssets.MouseText.Value,
                title,
                cardRect.X + 5,
                cardRect.Y + 6,
                isCurrent ? Color.Gold : Color.White,
                Color.Black,
                Vector2.Zero,
                0.68f);

            bool iconHovered = false;
            int iconX = cardRect.X + 12;
            int iconY = cardRect.Y + 34;
            Vector2 mouseVec = new Vector2(mouse.X, mouse.Y);

            // Reserve space on the right if this continent also holds the player's Bed
            bool hasBed = stripId == bedStripId && bedTex != null;
            int maxPylonsToDraw = hasBed ? 2 : 3;

            if (pylonSheet != null && PylonsByStripScratch.TryGetValue(stripId, out var stripPylons))
            {
                int pylonCols = (int)TeleportPylonType.Count;
                int frameW = pylonSheet.Width / pylonCols;
                int drawn = Math.Min(stripPylons.Count, maxPylonsToDraw);
                const float pylonHoverSq = 9.5f * 9.5f;

                for (int pIdx = 0; pIdx < drawn; pIdx++)
                {
                    var rec = stripPylons[pIdx];
                    byte frameIdx = (byte)rec.PylonType < (byte)TeleportPylonType.Count
                        ? (byte)rec.PylonType
                        : (byte)TeleportPylonType.Victory;
                    var srcRect = new Rectangle(frameIdx * frameW, 0, frameW, pylonSheet.Height);
                    var iconCenter = new Vector2(iconX, iconY);
                    bool pHover = !iconHovered && Vector2.DistanceSquared(mouseVec, iconCenter) <= pylonHoverSq;

                    float scale = pHover ? 0.92f : 0.72f;
                    Color tint = isNearPylon ? Color.White : Color.LightGray * 0.75f;
                    sb.Draw(pylonSheet, iconCenter, srcRect, tint, 0f, new Vector2(frameW * 0.5f, pylonSheet.Height * 0.5f), scale, SpriteEffects.None, 0f);

                    if (pHover)
                    {
                        iconHovered = true;
                        int npcs = TownNpcRegistrySystem.CountRegisteredNpcsNear(rec.GlobalTileX, rec.TileY);
                        string clickHint = ModLocalization.Get(isNearPylon ? "Map.ClickToTeleport" : "Map.StandNearPylon");
                        mouseText = ModLocalization.Format("Map.AtlasPylonTooltip", GlobalPylonSystem.GetPylonDisplayName(rec), stripId, $"{InfinityWorldSystem.ToDisplayX(rec.GlobalTileX):N0}", npcs, clickHint);

                        if (Main.mouseLeft && Main.mouseLeftRelease)
                        {
                            Main.mouseLeftRelease = false;
                            if (isNearPylon && !Main.LocalPlayer.dead)
                                Main.mapFullscreen = false;
                            GlobalPylonSystem.RequestTeleportToGlobalPylon(rec);
                        }
                    }

                    iconX += 20;
                }

                if (stripPylons.Count > drawn)
                {
                    Utils.DrawBorderString(sb, $"+{stripPylons.Count - drawn}", new Vector2(iconX - 8, iconY - 6), Color.LightGray, 0.58f);
                }
            }

            if (hasBed)
            {
                var bedPos = new Vector2(cardRect.Right - 14, iconY);
                bool bHover = !iconHovered && Vector2.DistanceSquared(mouseVec, bedPos) <= 9.5f * 9.5f;
                sb.Draw(bedTex, bedPos, null, Color.White, 0f, bedTex.Size() * 0.5f, bHover ? 0.85f : 0.65f, SpriteEffects.None, 0f);
                if (bHover)
                {
                    iconHovered = true;
                    mouseText = ModLocalization.Format("Map.YourBedTooltip", stripId, $"{InfinityWorldSystem.ToDisplayX(spawnPlayer.GlobalBedX):N0}");
                }
            }

            if (PlayersByStripScratch.TryGetValue(stripId, out var stripPlayers))
            {
                int dotX = cardRect.Right - 10;
                int dotY = cardRect.Y + 13;
                foreach (Player other in stripPlayers)
                {
                    Color dotCol = other.whoAmI == Main.myPlayer
                        ? Color.Gold
                        : Main.teamColor[Math.Clamp(other.team, 0, Main.teamColor.Length - 1)];
                    var dotRect = new Rectangle(dotX - 4, dotY - 4, 8, 8);
                    bool dHover = !iconHovered && dotRect.Contains(mouse);
                    sb.Draw(pixel, dotRect, dotCol);
                    DrawBorder(sb, pixel, dotRect, Color.Black, 1);

                    if (dHover)
                    {
                        iconHovered = true;
                        bool canWormhole = Main.netMode == NetmodeID.MultiplayerClient
                            && other.whoAmI != Main.myPlayer
                            && hasUnityPotion
                            && Main.LocalPlayer.team > 0
                            && Main.LocalPlayer.team == other.team;
                        string hint = canWormhole ? ModLocalization.Get("Map.ClickToWormhole") : string.Empty;
                        mouseText = ModLocalization.Format("Map.AtlasPlayerTooltip", other.name, stripId, hint);

                        if (canWormhole && Main.mouseLeft && Main.mouseLeftRelease)
                        {
                            Main.mouseLeftRelease = false;
                            Main.mapFullscreen = false;
                            Main.LocalPlayer.TakeUnityPotion();
                            InfinityWorldSystem.SendCrossClusterWormholeRequest(other.whoAmI);
                        }
                    }

                    dotX -= 10;
                    if (dotX < cardRect.X + 46)
                        break;
                }
            }

            if (cardHover && !iconHovered)
            {
                int startGlobalX = stripId * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth;
                int endGlobalX = Math.Min(InfinityWorldSystem.TotalWorldWidth, (stripId + 1) * InfinityWorldSystem.StripSlices * InfinityWorldSystem.SliceWidth);
                string evilText = hasMeta ? ModLocalization.Get(meta.IsCrimson ? "Map.Crimson" : "Map.Corruption") : ModLocalization.Get("Map.Explored");
                string flavorName = hasMeta ? StripMetadataSystem.GetFlavorDisplayName(meta.Flavor) : string.Empty;
                string flavorText = !string.IsNullOrEmpty(flavorName) ? $" | {flavorName}" : string.Empty;
                string spawnTag = isSpawn ? $"{ModLocalization.Get("Map.SpawnTag")} | " : string.Empty;
                int pCount = PylonsByStripScratch.TryGetValue(stripId, out var pl) ? pl.Count : 0;

                string worldName = StripMetadataSystem.GetWorldDisplayName(stripId);
                mouseText = ModLocalization.Format("Map.ContinentTooltip", worldName, $"{spawnTag}{evilText}{flavorText}", $"{InfinityWorldSystem.ToDisplayX(startGlobalX):N0}", $"{InfinityWorldSystem.ToDisplayX(endGlobalX):N0}", pCount);
            }
        }

        private static string TruncateToWidth(string text, float scale, float maxWidth)
        {
            var font = FontAssets.MouseText.Value;
            if (font.MeasureString(text).X * scale <= maxWidth)
                return text;

            const string ellipsis = "..";
            float ellipsisWidth = font.MeasureString(ellipsis).X * scale;
            int len = text.Length - 1;
            while (len > 1 && font.MeasureString(text.Substring(0, len)).X * scale + ellipsisWidth > maxWidth)
                len--;

            return text.Substring(0, Math.Max(1, len)).TrimEnd() + ellipsis;
        }

        private static void DrawBorder(SpriteBatch sb, Texture2D pixel, Rectangle rect, Color color, int thickness)
        {
            sb.Draw(pixel, new Rectangle(rect.X, rect.Y, rect.Width, thickness), color);
            sb.Draw(pixel, new Rectangle(rect.X, rect.Bottom - thickness, rect.Width, thickness), color);
            sb.Draw(pixel, new Rectangle(rect.X, rect.Y, thickness, rect.Height), color);
            sb.Draw(pixel, new Rectangle(rect.Right - thickness, rect.Y, thickness, rect.Height), color);
        }
    }
}
