# Marie's Wardrobe

BepInEx mod for the game Peripeteia. Change Marie's outfit in the game and wear skins made by other players.

**Download:** [Marie's Wardrobe on ModDB](https://www.moddb.com/games/peripeteia/addons/maries-wardrobe)

See [README.txt](README.txt) for the full guide, settings and changelog.

To make your own skins, see [SKINS-GUIDE.txt](SKINS-GUIDE.txt).

## Install

Requires BepInEx 6 bleeding edge build 793 (`BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip` from https://builds.bepinex.dev/projects/bepinex_be). BepInEx 5 and the Mono versions don't work: the game is IL2CPP.

Put `MariesWardrobe.dll` into `Peripeteia\BepInEx\plugins\MariesWardrobe\`.

## Building

```
dotnet build -c Release -p:GameDir="C:\path\to\Peripeteia"
```

The game folder must have BepInEx installed and started once (for the `BepInEx\interop` assemblies). The build copies the mod into `BepInEx\plugins\MariesWardrobe`.

## License

MIT
