# Infinite Worlds

<p align="center">
  <img src="icon_workshop.png" alt="Infinite Worlds" width="256" />
</p>

Expands any Terraria world into an Infinite World.

- **Discord:** https://discord.gg/rkrbXM7ER
- **GitHub:** https://github.com/petrdavidlanca/infiniteworlds

## Features

- **Endless Exploration and Travel**
- **Working Oceans**
- **Multiplayer**
- **Mod Compatibility**
- **Working Pylons**
- **Full World Saving**
- **Progression Supported Worlds**
- **Commands** - /towns, /regroup, /namepylon, /nameworld, /infinity, /tp, /gen
- **Languages** - 9 languages (EN, DE, ES, FR, IT, PL, PT-BR, RU, ZH-Hans).

## Mod Compatibility

- **Dedicated Support** - Magic Storage, Subworld Library, Thorium Mod, Fargo's Mutant Mod, and Fargo's Souls Mod.
- **Compatible** - Most QoL, UI, visual, and content mods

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
