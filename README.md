# Claymores (SPT 5.0)

Adds a placeable **MON-50 directional mine**, the Russian Claymore, built from the MON-50 model the game already uses on Ground Zero.

- A 1x2 item with its own inventory icon. Prapor sells it (LL2) and it is on the flea market.
- In first person you hold the MON-50 itself, and placing it uses the tripwire planting animation.
- Once placed, the mine settles onto its legs and its trip lines run out to their pegs. The lines are nearly see-through lasers, or the tripwire kit's wire if you set `Mode` to `"Wire"`.
- When something trips a line, the mine explodes like a grenade. The blast hurts more in front than behind, and real ballistic shrapnel flies out in a cone in front of the mine.
- The inspect screen shows the blast radius, blast damage, shrapnel count, shrapnel damage and penetration, cone size, trigger range, trip lines, arming delay, detonation delay and how long the mine stays armed.

## Install

Copy the contents of `Claymores-1.0.0.zip` (or `dist\`) into the SPT folder:

```
SPT_Runtime\user\mods\Claymores\          server mod, bundle (config.json is created on first start)
BepInEx\plugins\Claymores\Claymores.Client.dll
```

This version is for SPT 5.0 (EFT 1.3.5). The SPT 4.1 version is on the `master` branch; the two can't be swapped, since both the plugin and the bundle are built for one game version.

Both parts are required. With Fika, every player needs the client plugin, and so does the headless client if you use one: the host checks and carries out every placement.

With Fika, every game in the raid must run the same Claymores version: the host, the headless client and every player. The host checks placements, decides what sets a claymore off and syncs it to everyone else. A game that is missing the plugin, or runs another version, falls out of step with the others: a player's hands get stuck when drawing or placing a claymore, its lines don't show or don't match, and pick-ups and disarms don't sync. Update all of them together.

## Using it

1. Take the claymore in hand. It goes straight into placement mode, and you don't need a planting kit.
2. Aim at the ground. A ghost of the mine follows your aim and faces away from you, with its trip lines drawn. The preview is green when the spot is valid. A spot right in front of a wall is allowed here, since you can turn the mine away from the wall in the next step. The ground the lines run to may be higher or lower than the mine, unless the server's `HeightCheck` is on.
3. **Fire** to lock the mine in place. Then aim to swing the trip lines around it. **Alt-fire** unlocks the mine so you can move it.
4. **Fire** again to place it. Your character kneels and places the mine. If the mine still faces something closer than 0.8 m, or a line is blocked, it is refused and says why.

With the client option **Placement > Hold to place** on, steps 3 and 4 are one move: press and hold **Fire** to lock the mine, aim to turn it while holding, and release **Fire** to place it.
5. The mine settles, then its wires run out (or its lasers fade in). It arms the moment they are fully out: about a second after placing it, or after the server's `ArmingDelaySeconds` if that is longer, with the lines staying hidden until shortly before. Once armed, the mine goes off when someone walks into a line (or, in laser mode, stands between the beams), shoots the mine itself, or sets off an explosion close to it. Shooting a line does nothing. Before it fires, look at the mine to disarm it (it drops as loot, unless `CanBeDisarmed` is false); that takes as long as disarming a tripwire, and less with a multitool. If you placed it, you can instead pick it straight back into your inventory, instantly (unless `CanBePickedUp` is false).

The grenade hotkey never draws a claymore.

## Server config (`SPT_Runtime\user\mods\Claymores\config.json`)

The mod does not ship this file. The server creates it with the defaults below the first time it starts, and after that only adds settings introduced by later versions (with their defaults, listed in the server log). Values already in the file are never changed, so updating the mod keeps your settings. Delete the file to have it recreated with the defaults.

The server sends these settings to the client plugin when the game starts, so every player uses the same values. Restart the server and the game after changing it.

- **First person**: where the mine sits in your hands during the draw and placement animations (position offset, rotation offset, scale).
- **Two-handed carry**: while the mine is in your hands, it is carried in front of you with one hand on each side. It bobs as you walk and trails a little behind fast turns. It rises into view when drawn and drops out of view when put away. Placing it raises it to the centre of the screen and then lowers it out of view; the placed mine appears as it leaves the screen. None of the F-1's pin or tripwire-kit handling is visible. The kit props (peg, wire, ring) are hidden for every player.
  - `Enabled`: turns the carry on or off.
  - `Position`: where the mine sits relative to the camera.
  - `Rotation`: the tilt of the mine.
  - `Wrist offset`: where each wrist sits relative to the side of the mine.
  - `Hand rotation`: an extra rotation for the hands, mirrored for the left hand.
  - `Placement position`: where the mine is held up to while you place it.
  - `View bob`: strength of the walking bob and look sway (0 turns it off).
- **Placement**: `Hold to place` (off by default) locks the mine while fire is held and places it on release, instead of fire to lock and fire again to place.

## How it works

- **Item**: a clone of the F-1 grenade, made 1x2 and pointed at the claymore bundle. Its explosion values come from the config. Its shrapnel is a custom fragment ammo (`675f1c3a9b2e4d7f8a6c0b02`) whose damage, penetration and speed come from the config.
- **Bundle** (`bundles\claymores\claymore_mon50_container.bundle`): `tools\bundle-build\build_claymore_bundle.py` builds it from the game's own files. It starts from the F-1 container and swaps in the MON-50 mesh, textures and material for:
  - the first-person model,
  - the world item,
  - the planted visual.
  
  The planted visual stands upright with its front toward the trip line, and the wire attaches at the fuse. The bundle depends on the same vanilla bundles as the F-1.
- **Placement and sync**: a placed claymore is a vanilla tripwire object, so planting, network sync (Fika), bot awareness, disarming and pick-up all use the game's own systems. The object stores the main line's anchor and the mine's position. Each client rebuilds the other lines from those two points and the config, so all clients see the same lines.
- **Explosion**: the vanilla grenade explosion handles the blast, using the game's directional damage. A custom routine fires the steel balls as real ballistic fragments.
- **Icon**: rendered from the MON-50 mesh by `tools\icon\render_icon.py`, embedded in the client DLL and used in place of the auto-generated icon.

## Building

Requirements: .NET SDK 10, and Python 3 with `UnityPy`, `Pillow` and `numpy` for the bundle and icon steps. The client compiles against the SPT 5 install (`BepInEx\interop`, `BepInEx\core`, `BepInEx\plugins\sptushonka`) and uses SPT's IL2CPP analyzer from the NuGet cache (`sptushonka.analyzers.il2cpp`). The bundle step reads the game files of the install it builds for; its asset IDs per game build are in `GAME_BUILDS` in `tools\bundle-build\build_claymore_bundle.py`.

From the repository root (`Claymores.csproj` drives the bundle, server and client builds):

```powershell
dotnet build                          # bundle + server + client -> dist\ and Claymores-1.0.0.zip
dotnet build -p:Deploy=true           # also copies into the SPT install
dotnet build -p:SkipBundle=true       # reuse bundles\ as is
dotnet build -p:SPTPath="D:\SPT"      # use another SPT install
dotnet build -t:Rebuild               # clean and rebuild everything, bundle included
```

The bundle is only rebuilt when it is missing or its build scripts changed. Other properties:
`-p:Version=1.0.1` (zip name), `-p:Python=py` (Python launcher), `-p:Configuration=Debug`.

To re-render the icon:

```powershell
python -P tools\bundle-build\verify_bundle.py bundles\claymores\claymore_mon50_container.bundle <export dir>
python -P tools\icon\render_icon.py <export dir>\claymore_mon50_LOD0.obj <export dir>\claymore_mon50_D.png Client\Resources\claymore_icon.png
```

## Compatibility notes

- Ordinary tripwires (grenade plus planting kit) work exactly as before. The claymore logic only runs for the claymore item.
- InfiniteTripwire changes the vanilla tripwire timeout. That doesn't affect the claymore, because its lifetime is set by `LifetimeSeconds`.
- A bot that picks up a claymore may throw it like a grenade. It then explodes in the direction it was flying.
