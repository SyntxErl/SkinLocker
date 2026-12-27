# SkinLocker

Adds aircraft skins to Falcon BMS 4.38 without overwriting the existing ones, and assigns them to squadrons in campaigns, TEs and training missions.

## Features

- **Skins:** see every skin of an aircraft by its tail, drawn from the 3D model. Zoom into any texture.
- **Add:** select DDS files, a folder or a zip. The textures are matched to the aircraft automatically, with a preview of the result. The new skin goes to the end of the in-game skin rotary.
- **Replace and remove:** other skins never change their number, so squadrons keep the skin they have.
- **Squadrons:** open a `.cam`, `.tac` or `.trn` file and assign a skin to squadrons and their planned flights.
- **History:** every change is backed up and can be undone. Skins can be restored after a BMS update.

## Install

1. Install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
2. Download `SkinLocker.exe` from [Releases](../../releases) and run it.

Close Falcon BMS before you change anything.

## Limits

- Falcon BMS 4.38 only, and only aircraft that use `Materials.mtl`. Older-format aircraft are not listed.
- Textures must be DDS files, with sides that are multiples of 4.
- Aircraft with an old-format far LOD (such as the MiG-29) can get new skins, but the far LOD keeps its stock look.

## Files

Backups, settings and the list of added skins are in `%LOCALAPPDATA%\BmsSkinInstaller`. The folder has the former name of the program. Keep it: undo and restoring skins depend on it. **History > Clean up** deletes old backups.

## Shortcuts

| Key | Action |
|---|---|
| Ctrl+F | Search |
| Ctrl+S | Save squadrons |
| Ctrl+O | Open a campaign file |
| Ctrl+Z | Undo |
| Delete | Remove skin |
| Ctrl + mouse wheel | Thumbnail size |

Double-click a skin on the Squadrons page to see it in the texture viewer.

## Build

Needs Windows and the .NET 8 SDK. There are no other dependencies.

```
dotnet publish src/App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o dist
```

## License

[GPL-3.0](LICENSE). Not affiliated with Benchmark Sims. Contains no Falcon BMS files.
