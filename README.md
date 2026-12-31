# SkinLocker

SkinLocker adds aircraft skins to Falcon BMS 4.38 as extra skins, so you don't have to overwrite one to install another. It can also set which skin a squadron flies, in campaigns, TEs and training missions.

![The Skins tab with the six F-15C skins](images/skins.png)

[Download the latest version](../../releases/latest)

## What it does

The Skins tab shows every skin an aircraft has. The thumbnails are pictures of the tail, because that's where you can tell squadrons apart. If you'd rather see another part of the texture, zoom in on it in the viewer and click **Set as thumbnail**. You can do that for one skin or for all skins of that aircraft.

When you add a skin, it goes after the last one in the skin rotary. SkinLocker works out which file goes where, and shows you the result before it copies anything. If the download has no file for some part of the aircraft, that part uses the texture of a skin you choose.

Removing a skin doesn't renumber the others. That matters because BMS stores a skin as a number, and a shifted number would put the wrong skin on somebody else's squadron.

Every change is backed up first and can be undone from the History tab. The stock BMS textures are never overwritten, even when you replace a stock skin. If a BMS update wipes your added skins, SkinLocker can put them back.

## Installing

You need Windows (64-bit), Falcon BMS 4.38 and the [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet), version 8 or newer (pick the x64 one).

Download `SkinLocker.exe` from [Releases](../../releases/latest), put it anywhere you like and run it. There is no installer. The exe isn't signed, so Windows may warn you the first time. The full source is here if you'd rather build it yourself.

## Adding a skin

![The Add window with two files matched to the F-15C](images/add.png)

1. Close BMS. It only counts the skins when it starts, so it can't show a new one before that.
2. Pick the aircraft on the left and click **Add…**
3. Drop in the DDS files, a folder or the zip you downloaded.
4. Check the list. Bold names are your files. The grey ones come from the skin selected under **Base skin**.
5. Click **Add**.

The new skin is now in the rotary in BMS. To swap out a skin instead of adding one, select it and use **Replace…**

## Changing skins while BMS is running

You don't have to close BMS to replace or remove a skin. Go back to 2D, change it in SkinLocker, and it shows on your next flight. SkinLocker can tell whether you are in 2D or 3D and leaves the files alone while you fly. Undo works in 2D too, for the last change.

Close BMS to add a skin to a new slot, to save squadrons, or to undo older changes. If a 3D view of the aircraft is open in 2D, the munitions window for example, close it first or it keeps showing the old skin.

## Glass roughness

BMS ignores the roughness of the canopy glass on most aircraft. Select a skin and tick **Glass uses roughness** to change that for this skin. It only makes sense for skins made for it, with a roughness and full metal in the glass texture. On other skins the canopy turns milky. The option isn't shown for aircraft without this kind of glass. It works in 2D too and stays on when you replace the skin. A new skin with its own glass roughness starts with it off.

It has been tried in the game on the F-16CM-50.

## Giving a squadron a skin

![The Squadrons tab with a campaign file open](images/squadrons.png)

1. Open the Squadrons tab and choose a file from the list. **Open…** takes a `.cam`, `.tac` or `.trn` from anywhere else.
2. Select one or more squadrons that fly the same aircraft.
3. Click a skin on the right, then **Save**.

Flights that are already planned for that squadron get the new skin too. Double-click a skin to look at its textures.

## Good to know

- If the panel lines on a skin look wrong and you installed it with a version before 1.1.1, replace it once more with all of its files. Older versions could put the normal map of one part on another.
- When you replace a skin while BMS is running, the old textures stay in the BMS folder for a while, because the game may still be using them. They go to the backup the next time you change a skin of that aircraft with BMS closed. **Clean up…** can delete them too.
- It has been tried in the game mostly with the F-16CM-50. Squadron skins have been checked in the files, but not properly in the game yet. If something looks wrong, please [open an issue](../../issues) with the aircraft and skin number.
- Aircraft in the older BMS model format aren't supported and don't show up in the list.
- Textures have to be DDS. PNG and PSD files won't work.
- A few aircraft, the MiG-29 for example, have an old-format model for long distances. You can add skins to them, but far away they keep the stock look.
- Backups take space, since skins are big. **Clean up…** on the History tab deletes the ones you don't need.
- Your backups and settings are in `%LOCALAPPDATA%\SkinLocker`. Don't delete that folder, or undo stops working.

## Shortcuts

| Key | Action |
|---|---|
| Ctrl+F | Search |
| Ctrl+O | Open a campaign file |
| Ctrl+S | Save squadrons |
| Ctrl+Z | Undo |
| Delete | Remove skin |
| Ctrl + mouse wheel | Thumbnail size |

## Building

You need Windows and the .NET 8 SDK, nothing else.

```
dotnet publish src/App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o dist
```

## License

[GPL-3.0](LICENSE). SkinLocker isn't affiliated with Benchmark Sims, and no BMS files are included. The aircraft textures in the screenshots are from Falcon BMS.
