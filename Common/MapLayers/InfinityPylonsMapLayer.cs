using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.UI;

namespace infiniteworlds
{
    public class InfinityPylonsMapLayer : ModMapLayer
    {
        private static readonly List<GlobalPylonSystem.GlobalPylonRecord> WestPylonsScratch = new(16);
        private static readonly List<GlobalPylonSystem.GlobalPylonRecord> EastPylonsScratch = new(16);
        private static readonly List<(Player Player, int GlobalX)> WestTeammatesScratch = new(8);
        private static readonly List<(Player Player, int GlobalX)> EastTeammatesScratch = new(8);

        internal static void ClearCaches()
        {
            WestPylonsScratch.Clear();
            EastPylonsScratch.Clear();
            WestTeammatesScratch.Clear();
            EastTeammatesScratch.Clear();
        }

        public override Position GetDefaultPosition() => AfterLastVanillaLayer;

        public override void Draw(ref MapOverlayDrawContext context, ref string text)
        {
            if (!InfinityWorldSystem.IsInfinityWorld || SubworldLibraryCompat.IsSubworldActive || !Main.mapFullscreen || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            WorldCluster localCluster = InfinityWorldSystem.GetClusterForPlayer(Main.LocalPlayer);
            if (localCluster == null || !localCluster.Active)
                return;

            int playerGlobalX = localCluster.LocalToGlobalX((int)(Main.LocalPlayer.Center.X / 16f));

            WestPylonsScratch.Clear();
            EastPylonsScratch.Clear();

            foreach (GlobalPylonSystem.GlobalPylonRecord rec in GlobalPylonSystem.RegisteredPylons)
            {
                // Pylons inside the local player's own cluster are drawn natively by vanilla TeleportPylonsMapLayer
                if (localCluster.ContainsGlobalX(rec.GlobalTileX))
                    continue;

                if (rec.GlobalTileX < playerGlobalX)
                    WestPylonsScratch.Add(rec);
                else
                    EastPylonsScratch.Add(rec);
            }

            if (WestPylonsScratch.Count == 0 && EastPylonsScratch.Count == 0)
                return;

            WestPylonsScratch.Sort((a, b) => a.TileY.CompareTo(b.TileY));
            EastPylonsScratch.Sort((a, b) => a.TileY.CompareTo(b.TileY));

            bool isNearPylon = !Main.LocalPlayer.dead && TeleportPylonsSystem.IsPlayerNearAPylon(Main.LocalPlayer);

            float scale = Math.Max(0.25f, context.MapScale);
            float visibleMinTileX = (56f - context.MapOffset.X) / scale + context.MapPosition.X;
            float visibleMaxTileX = (Main.screenWidth - 56f - context.MapOffset.X) / scale + context.MapPosition.X;
            float visibleMinTileY = (120f - context.MapOffset.Y) / scale + context.MapPosition.Y;
            float visibleMaxTileY = Math.Max(visibleMinTileY, (Main.screenHeight - 110f - context.MapOffset.Y) / scale + context.MapPosition.Y);

            float westPinTileX = Math.Clamp(visibleMinTileX, localCluster.LocalStartX + 20f, localCluster.LocalEndX - 20f);
            float eastPinTileX = Math.Clamp(visibleMaxTileX, localCluster.LocalStartX + 20f, localCluster.LocalEndX - 20f);
            float minSpacingTiles = 40f / scale;

            DrawEdgePylonGroup(ref context, ref text, WestPylonsScratch, westPinTileX, visibleMinTileY, visibleMaxTileY, minSpacingTiles, isNearPylon, playerGlobalX, isWest: true);
            DrawEdgePylonGroup(ref context, ref text, EastPylonsScratch, eastPinTileX, visibleMinTileY, visibleMaxTileY, minSpacingTiles, isNearPylon, playerGlobalX, isWest: false);
        }

        private static void DrawEdgePylonGroup(
            ref MapOverlayDrawContext context,
            ref string text,
            List<GlobalPylonSystem.GlobalPylonRecord> pylons,
            float pinTileX,
            float minTileY,
            float maxTileY,
            float minSpacingTiles,
            bool isNearPylon,
            int playerGlobalX,
            bool isWest)
        {
            if (pylons.Count == 0)
                return;

            Asset<Texture2D> iconSheet = TextureAssets.Extra[ExtrasID.PylonMapIcons];
            if (iconSheet?.Value == null)
                return;

            Color drawColor = isNearPylon ? Color.White : Color.Gray * 0.65f;
            float deselectedScale = isNearPylon ? 1f : 0.85f;
            float selectedScale = isNearPylon ? 1.5f : 1.05f;
            byte pylonColumns = (byte)TeleportPylonType.Count;

            int colIndex = 0;
            float lastPlacedY = float.NegativeInfinity;

            for (int i = 0; i < pylons.Count; i++)
            {
                GlobalPylonSystem.GlobalPylonRecord rec = pylons[i];

                float drawY = Math.Clamp(rec.TileY, minTileY, maxTileY);
                if (drawY < lastPlacedY + minSpacingTiles)
                    drawY = lastPlacedY + minSpacingTiles;

                if (drawY > maxTileY)
                {
                    colIndex++;
                    drawY = minTileY;
                }

                float drawX = isWest
                    ? pinTileX + colIndex * minSpacingTiles
                    : pinTileX - colIndex * minSpacingTiles;
                lastPlacedY = drawY;

                byte frameIndex = (byte)rec.PylonType < pylonColumns
                    ? (byte)rec.PylonType
                    : (byte)TeleportPylonType.Victory;

                var frame = new SpriteFrame(pylonColumns, 1, frameIndex, 0);
                var drawResult = context.Draw(
                    iconSheet.Value,
                    new Vector2(drawX, drawY),
                    drawColor,
                    frame,
                    deselectedScale,
                    selectedScale,
                    Alignment.Center);

                if (drawResult.IsMouseOver)
                {
                    int stripId = InfinityWorldSystem.GetStripId(rec.GlobalTileX / InfinityWorldSystem.SliceWidth);
                    int distance = Math.Abs(rec.GlobalTileX - playerGlobalX);
                    int nearbyNpcs = TownNpcRegistrySystem.CountRegisteredNpcsNear(rec.GlobalTileX, rec.TileY);
                    string dir = ModLocalization.Get(isWest ? "Map.West" : "Map.East");
                    string name = GlobalPylonSystem.GetPylonDisplayName(rec);

                    text = ModLocalization.Format("Map.EdgePylonTooltip", name, stripId, $"{InfinityWorldSystem.ToDisplayX(rec.GlobalTileX):N0}", $"{distance:N0}", dir, nearbyNpcs);

                    if (Main.mouseLeft && Main.mouseLeftRelease)
                    {
                        Main.mouseLeftRelease = false;
                        if (isNearPylon && !Main.LocalPlayer.dead)
                            Main.mapFullscreen = false;
                        GlobalPylonSystem.RequestTeleportToGlobalPylon(rec);
                    }
                }
            }
        }

        /// <summary>
        /// Draws teammates currently in other clusters on the fullscreen map's West/East edges
        /// and enables cross-cluster Wormhole Potion teleportation on click.
        /// </summary>
        public static void DrawDistantTeammatesOnFullscreenMap(ref string mouseText)
        {
            if (Main.netMode != NetmodeID.MultiplayerClient || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                return;

            WorldCluster localCluster = InfinityWorldSystem.GetClusterForPlayer(Main.LocalPlayer);
            if (localCluster == null || !localCluster.Active)
                return;

            int localGlobalX = localCluster.LocalToGlobalX((int)(Main.LocalPlayer.Center.X / 16f));
            int localTeam = Main.LocalPlayer.team;

            WestTeammatesScratch.Clear();
            EastTeammatesScratch.Clear();

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (i == Main.myPlayer)
                    continue;

                Player other = Main.player[i];
                if (other == null || !other.active || other.dead)
                    continue;

                // Respect PvP team visibility (matching vanilla fullscreen map rules)
                if (other.team != localTeam)
                    continue;

                WorldCluster otherCluster = InfinityWorldSystem.GetClusterForPlayer(other);
                if (otherCluster == null || !otherCluster.Active || otherCluster == localCluster)
                    continue;

                int otherGlobalX = otherCluster.LocalToGlobalX((int)(other.Center.X / 16f));
                if (otherGlobalX < localGlobalX)
                    WestTeammatesScratch.Add((other, otherGlobalX));
                else
                    EastTeammatesScratch.Add((other, otherGlobalX));
            }

            if (WestTeammatesScratch.Count == 0 && EastTeammatesScratch.Count == 0)
                return;

            bool hasUnityPotion = !Main.LocalPlayer.dead && localTeam > 0 && Main.LocalPlayer.HasUnityPotion();
            bool anyHovered = false;

            // MapPlayerRenderer.DrawPlayerHead applies dye pixel shaders and requires SpriteSortMode.Immediate
            Main.spriteBatch.End();
            Main.spriteBatch.Begin(
                SpriteSortMode.Immediate,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullCounterClockwise,
                null,
                Main.UIScaleMatrix);
            try
            {
                DrawDistantTeammateEdge(WestTeammatesScratch, screenX: 108f, localGlobalX, hasUnityPotion, isWest: true, ref anyHovered, ref mouseText);
                DrawDistantTeammateEdge(EastTeammatesScratch, screenX: Main.screenWidth - 108f, localGlobalX, hasUnityPotion, isWest: false, ref anyHovered, ref mouseText);
            }
            finally
            {
                Main.spriteBatch.End();
                Main.spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    BlendState.AlphaBlend,
                    SamplerState.PointClamp,
                    DepthStencilState.None,
                    RasterizerState.CullCounterClockwise,
                    null,
                    Main.UIScaleMatrix);
            }
        }

        private static void DrawDistantTeammateEdge(
            List<(Player Player, int GlobalX)> list,
            float screenX,
            int localGlobalX,
            bool hasUnityPotion,
            bool isWest,
            ref bool anyHovered,
            ref string mouseText)
        {
            if (list.Count == 0)
                return;

            Vector2 mousePos = new Vector2(Main.mouseX, Main.mouseY);
            const float hoverRadiusSq = 22f * 22f;
            float startY = 140f;
            float spacing = 46f;

            for (int i = 0; i < list.Count; i++)
            {
                Player other = list[i].Player;
                int otherGlobalX = list[i].GlobalX;
                Vector2 drawPos = new Vector2(screenX, Math.Min(Main.screenHeight - 120f, startY + i * spacing));

                bool hovered = !anyHovered && Vector2.DistanceSquared(mousePos, drawPos) <= hoverRadiusSq;
                bool canWormhole = hasUnityPotion && Main.LocalPlayer.team > 0 && Main.LocalPlayer.team == other.team;
                float scale = hovered ? 1.25f : 0.95f;
                Color border = Main.teamColor[Math.Clamp(other.team, 0, Main.teamColor.Length - 1)];

                Main.MapPlayerRenderer.DrawPlayerHead(Main.Camera, other, drawPos, alpha: 1f, scale: scale, borderColor: border);

                if (hovered)
                {
                    anyHovered = true;
                    int stripId = InfinityWorldSystem.GetStripId(otherGlobalX / InfinityWorldSystem.SliceWidth);
                    int dist = Math.Abs(otherGlobalX - localGlobalX);
                    string dir = ModLocalization.Get(isWest ? "Map.West" : "Map.East");
                    string wormholeHint = canWormhole ? ModLocalization.Get("Map.ClickToWormhole") : string.Empty;

                    mouseText = ModLocalization.Format("Map.DistantPlayerTooltip", other.name, stripId, $"{InfinityWorldSystem.ToDisplayX(otherGlobalX):N0}", $"{dist:N0}", dir, wormholeHint);

                    if (canWormhole && Main.mouseLeft && Main.mouseLeftRelease)
                    {
                        Main.mouseLeftRelease = false;
                        Main.mapFullscreen = false;
                        Main.LocalPlayer.TakeUnityPotion();
                        InfinityWorldSystem.SendCrossClusterWormholeRequest(other.whoAmI);
                    }
                }
            }
        }
    }
}
