# Infinite Worlds

<p align="center">
  <img src="icon_workshop.png" alt="Infinite Worlds" width="256" />
</p>

Expands any Terraria world into an Infinite World.

- **Discord:** https://discord.gg/rkrbXM7ER
- **GitHub:** https://github.com/petrdavidlanca/infiniteworlds

## Features

- **Seamless Exploration** - Travel endlessly East or West with smooth, flash-free transitions.
- **Full-Size Continents** - Complete worlds connected by smooth, leveled Oceans, caves, and Underworld paths.
- **Working Oceans Everywhere** - Full Ocean music, backgrounds, enemies, fishing, Pylons, and Duke Fishron on every continent.
- **Multiplayer Exploration** - Players can split up and explore different areas independently, with safe boss fights, loot, and chests.
- **Mod Compatibility** - Works safely with modded blocks, structures, storage, and progression (see supported mods below).
- **Global Pylons & World Atlas** - Fast-travel to any Pylon from the fullscreen map or Atlas bar, name worlds with `/nameworld`, and name bases with Signs or `/namepylon`.
- **Multiplayer Travel** - Warp to teammates anywhere in the world with Wormhole Potions or `/regroup`.
- **Town NPCs & Dungeons** - Persistent Town NPC homes without duplicates and working Dungeons on every continent.
- **Beds & Travel Items** - Full support for distant Beds, Magic Conch, Demon Conch, Shellphone, and Potion of Return.
- **Full World Saving** - Saves your explored map, per-world biome backgrounds & Dryad Globe styles, Chests, Signs, Mannequins, Racks, Item Frames, and modded storage.
- **Progression-Aware Worlds** - New Hardmode and post-boss continents generate Hallow & Evil biomes, Hardmode ores, Chlorophyte, and Life Fruit.
- **Config & Variety** - Mid-game **Generate New Worlds** and **Loop World Edges** toggles, alternating Evil biomes and ore tiers, all 8 special seeds (0-100% chance), boss-fight generation pause, and idle server pre-generation.
- **9 Languages** - English, German, Spanish, French, Italian, Polish, Portuguese (Brazil), Russian, and Simplified Chinese.

## Mod Compatibility

- **Dedicated Support** - Magic Storage, Subworld Library, Thorium Mod, Fargo's Mutant Mod, Fargo's Souls Mod, and The Stars Above.
- **Compatible** - Most QoL, UI, visual, and content mods (such as Recipe Browser, Boss Checklist, Boss Cursor, Ore Excavator, AlchemistNPC Lite, Begone, Evil!, HERO's Mod, Cheat Sheet, and Secrets of the Shadows).
- **Partial / Limited** - Calamity Mod / Infernum (spawn continent works, but some world-edge biomes and Calamity-specific progression on extra continents are limited) and Remnants (worldgen overhaul conflicts with continent borders).

## Commands

| Command | Description |
| :--- | :--- |
| `/towns [pylons \| npcs \| clusters]` | List registered Pylons, Town NPC homes, and active multiplayer regions. |
| `/namepylon <label \| clear>` | Name or clear the custom label of the nearest Pylon. |
| `/nameworld <name \| clear>` | Name or clear the custom name of the world you are currently in. |
| `/regroup [playerName \| pull]` | Teleport to a teammate in multiplayer (or pull the party as host/admin). |
| `/infinity [stats]` | Show world statistics, generated worlds, and active regions. |
| `/tp <x \| spawn \| left \| right \| center> [tileY] [party]` | Teleport to any coordinate or world edge (admin/host). |
| `/gen <count \| stop> [left \| right]` | Pre-generate new worlds outward from spawn (admin/host). |

## Installation

1. Subscribe to **Infinite Worlds** on the Steam Workshop (or build from source below).
2. Enable the mod in **tModLoader**.
3. Open an existing world or create a new Small, Medium, or Large world and start exploring East or West!

## Building from Source

1. Place this repository inside your tModLoader `ModSources` directory:
   ```text
   Documents/My Games/Terraria/tModLoader/ModSources/infiniteworlds
   ```
2. Build in-game via **Workshop -> Develop Mods -> Build + Reload**, or from the command line:
   ```bash
   dotnet build infiniteworlds.csproj
   ```

## License

This project is licensed under the [MIT License](LICENSE).
