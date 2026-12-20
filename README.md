# ⛵ Sailwind Co-op

**Crew a single ship with your friends in [Sailwind](https://store.steampowered.com/app/1764530/Sailwind/).**

One hull, many hands: somebody on the helm, somebody trimming the sails, somebody hauling
ropes and dropping anchor, somebody below deck cooking or fishing while the navigator plots
the next leg. The host opens a lobby, friends join from a Steam invite, and everyone shares
the same boat, the same world, and the same voyage.

[![version](https://img.shields.io/badge/version-v0.7.3-blue)](../../releases)
[![game](https://img.shields.io/badge/Sailwind-v1.0.5-1f6feb)](https://store.steampowered.com/app/1764530/Sailwind/)
[![status](https://img.shields.io/badge/status-alpha-orange)](KNOWN-ISSUES.md)
[![license](https://img.shields.io/badge/license-MIT-green)](LICENSE)

> ### ⚠️ This is an early alpha. Back up your saves.
> The mod is under active development and has been played in real 2-5 player sessions, but
> it can still crash, freeze, or desync. Always copy your save folder before a session.
> See **[KNOWN-ISSUES.md](KNOWN-ISSUES.md)** for the honest current state.
>
> **Every crew member must run the exact same mod version.** The network format changes
> between releases, so mismatched builds will fail or desync.

---

## What this fork adds

This is a **fork** of [`Pillumz/sailwind-coop`](https://github.com/Pillumz/sailwind-coop) by **Pillumz**,
the MIT-licensed mod that built the Steam-P2P co-op networking and the full state-sync
foundation that makes a shared boat work. On top of that foundation, this fork adds:

- **A full crew, not just two.** Host plus guests share one boat: crews of **2-8** players
  are supported. Star topology: guests connect to the host, who validates and relays so
  everyone sees everyone.
- **Per-crewmate everything.** What was single-guest state is now per-player: multiple bodies,
  two people pulling different ropes at once, per-carrier held items, one-controller helm
  arbitration, and a targeted resync on each join.
- **A menu-driven UI:** Host / Invite / Join / Close Lobby in the pause menu, plus a live
  crew roster. No hotkeys to memorize.
- **Visible humanoid bodies:** crewmates render as in-game people with name tags (not capsules),
  and you see your own body in third person.
- **Independent survival:** food / water / sleep are **per-player**, with crew sleep (shared
  bunk or one tavern room) that auto-wakes the crew once everyone is rested.
- **Join from the title screen** plus **guest save-safety** (a guest never writes the host's world
  into their own slot) and warn-and-quit so a guest is never stranded.
- **Broad state sync:** items, crates, missions, trading, the economy, fishing, cooking, hull
  damage & repair, weather, ocean waves, time of day, sleep, NPC boats, and shipyard
  customization all stay in step across the crew.

See **[CHANGELOG.md](CHANGELOG.md)** for the full version history.

## Features

- **Crew co-op** over Steam friend invites: no dedicated servers, no port forwarding.
- **One shared boat:** everyone sails the same vessel; the host runs the physics and validates actions (host-authoritative, star topology).
- **Everyone actually crews:** guests can steer, push the boat & sails, haul ropes, drop anchor, trade, fish, cook, navigate, sleep, and run missions. Not spectators.
- **Menu-driven:** Host / Invite / Join / Close Lobby live right in the pause menu, with a live crew roster.
- **Join from the title screen or mid-game:** accept an invite and you're teleported straight onto the host's deck.
- **See your crew:** each player is an in-game humanoid with a name tag (and you see your own body in third person).
- **Independent survival, shared wallet:** food / water / sleep are per-player; money and the world economy are shared and **host-authoritative** (purchases are validated against the host's wallet).
- **Crew sleep:** bunk down together or rent one shared tavern room; the crew auto-wakes once *everyone* is rested.
- **Live menus:** when any crewmate trades or takes a mission, everyone's open trade/mission screen refreshes instead of going stale.
- **Save-safe for guests:** co-op progress is written to a separate co-op session save; a guest's own solo saves are never touched.

## Compatibility

### Shipyard Expansion (v0.2.31+)

Works alongside nandbrew's **Shipyard Expansion**: custom rigs (extra masts, and resized,
rotated, flipped, or retextured sails) sync to the whole crew, both when a guest joins and
live while someone is editing at a shipyard.

The requirement is the same as for the mod itself: either every player has the same Shipyard
Expansion version installed, or nobody does. A crew with mismatched Shipyard Expansion
installs is refused at join, with a message naming the mismatch.

Note that the `Coop.AllowModMismatch` config option is an escape hatch that also bypasses
this check, so turning it on lets a crew with mismatched Shipyard Expansion installs in too.

With Shipyard Expansion 0.13.0, paint on the parts it adds is shared too. A sail texture from its
SailTextures folder shows only for crewmates who have the same file; others see the default texture.

### HMS Leopard (v0.2.32+)

Full co-op support for winterspices' **HMS Leopard**: the whole crew can deploy and recover
the cutter (its rowable tender), row it, ring the bell, and open or close all three gunport
groups (lower, upper, quarter) - flooding included.

Every player needs the exact same HMS Leopard version installed, or nobody does. A
mismatched crew is refused at join, with a message naming HMS Leopard as the problem.

Note that the `Coop.AllowModMismatch` config option is an escape hatch that also bypasses
this check, so turning it on lets a crew with mismatched HMS Leopard installs in too.

### Sail Collision Fix (v0.2.32+)

Compatible with nandbrew's **Sail Collision Fix**. Its three options (ignore sail collision,
ignore obstructed, ignore angle limits) change what rig an identical shipyard edit actually
builds, so version and all three options are checked, not just whether the mod is present.

A crew with mismatched Sail Collision Fix installs or settings is refused at join.
`Coop.AllowModMismatch` is the same escape hatch as above.

### NAND Tweaks (v0.2.32+)

Compatible with nandbrew's **NAND Tweaks**. Most of it is cosmetic (outlines, camera, UI,
decals, thumbnails, keybinds) and can differ freely between players. Only its six
simulation-affecting options - bailing, drunken sleep, wheel centering, the Albacore fishing
area, save/load state restore, and door toggling - have to match across the crew. A player
without NAND Tweaks at all is treated the same as one with all six of those switched off.

A mismatch in any of the six simulation options is refused at join, with a message naming
which option differs. `Coop.AllowModMismatch` bypasses this check too. Note that NAND
Tweaks' DEFAULTS are not vanilla (four of the six options default to on), so a host running
it at defaults and a guest without the mod is a real simulation difference and will be
refused - the refusal message lists the exact options that differ.

### Deep Ports (v0.2.32+)

Compatible with winterspices' **Deep Ports**. Because it replaces the physics terrain at
Gold Rock, Fort (Aestrin) and Dragon Cliffs, presence, version, and the terrain asset bundle
itself are all checked - down to a hash of the bundle file - so a corrupted or missing
bundle is caught at join, the same as a plain version mismatch.

A crew with mismatched Deep Ports installs is refused at join. `Coop.AllowModMismatch`
bypasses this check.

### Towable Boats (v0.2.32+)

Compatible with nandbrew's **Towable Boats**: tows sync to the whole crew, creating a tow is
host-authoritative so a guest can't start one by accident, and a towed hull keeps streaming
to everyone even while nobody is standing on it. Its "Small boats can tow" option changes
which hulls get a towing cleat at all, so it's checked alongside presence and version.

A crew with mismatched Towable Boats installs, or a mismatched "Small boats can tow"
setting, is refused at join. `Coop.AllowModMismatch` bypasses this check as well.

### Postal Expansion (v0.6.0+)

Compatible with DogEggz's **Postal Expansion**. The host's mail boards are shared on every
tab, special mail (urgent, golden, registered and anonymous letters) keeps its kind on every
machine, and the host completes every delivery, so a letter only counts at its own drop-off
place within its hours.

Every player needs the same Postal Expansion version, or nobody has it. A mismatched crew is
refused at join. `Coop.AllowModMismatch` bypasses this check.

### Sail Damage (v0.6.0+)

Compatible with FluffyJesus's **Sail Damage**. Only the host's sails tear, and every crewmate
sees the same damage and patches. Mending by hand or at the shipyard reaches the whole crew,
and a joining player takes the host's sail damage in place of their own save's. A crewmate
without Sail Damage sees whole sails, so it is not checked at join.

### MusicMod and Viking Horn (v0.6.0+)

Compatible with Viking-D-Mike's **MusicMod** and **Viking Horn**. Crewmates hear each other
play the lute, nakers, flute and hurdy-gurdy, and blow the horn. Neither is checked at join.

### HooksHangMore (v0.6.0+)

Compatible with bryon82's **HooksHangMore**. Items and anchors hung on its hooks stay hung for
the whole crew, and a joining player sees them. It is not checked at join.

### FurstMate (v0.6.0+)

Compatible with Dixiecapt's **FurstMate**. The host's dog, cat and booby are the crew's pets,
in the same place for everyone. Petting, feeding, commands, calling a pet, buying the dog and
taming the cat or the booby work from any crewmate and are applied by the host. A crewmate
without FurstMate sees no pets, so it is not checked at join.

### Mod compatibility round 2 (v0.7.0+)

These have to be the same version on every machine, or on none. A mismatched crew is refused at
join. `Coop.AllowModMismatch` bypasses this check.

- Better Storm (guests take the host's storms: where they are, which are switched on and which are awake)
- Better Fishing (a sealed crate is sealed for the whole crew)
- Ship Shuffle (guests get the host's shuffled boat berths)
- Terra Incognita (guests build the host's islands, and forage is shared)
- Shattered Seas

These work in co-op and are not checked at join:

- TimeScale: guests take the host's day speed.
- Alarm Clock: alarm times are shared, and an alarm wakes a crew sleep.
- Sail Customization: sail paint is shared with the crew, custom pictures included.
- Hanging Hammocks: a hung hammock hangs in the same place and at the same height for the whole crew.
- Sailor's Keepsakes: stands, the sword rack, the lamp bracket and incense look the same for the whole crew, and Mjolnir calls the host's storm.
- Throwing Hooks: an item pulled in on a thrown hook moves for the whole crew, and a harpooned fish exists for everyone.
- Sea Life: the crew sees the host's sea animals.
- HelmVR: a VR player's wheel, winches and held item are shared with the crew.

Items added by mods are checked as a list of item slots. A player can join a crew that lacks one
of their item mods, or has one they lack, with a warning naming the mod. Its items do not appear
for the player without it. A join is refused only when the same slot means two different things
on two machines.

### Hand Over Hand (v0.7.1+)

Compatible with **Sailwind Hand Over Hand**. With it and Sailwind Player Model on both machines,
you see a crewmate hold, haul and coil a rope, the rope in their hands. A coil hung on a winch or
dropped on the deck, and rope left lying, lie the same way for the whole crew, for crewmates who
join later too. A brace or jib sheet cast off with right click is paid out for the whole crew when
its pair is hauled. It is not checked at join; a crewmate without it sees the rope's length change
as before.

## Install

Every player - host and guests - installs the mod, and **everyone needs the same version**.
Steam must be running (the mod uses Steam friend invites and Steam P2P networking).

### Quick install (recommended)

1. Download the latest **`SailwindCoop-vX.Y.Z.zip`** from the [Releases](../../releases) page.
2. Find your Sailwind folder: in Steam, right-click **Sailwind → Manage → Browse local files**.
3. **Extract the zip straight into that folder** (the one with `Sailwind.exe`), choosing **overwrite** if asked.
   You should now see `winhttp.dll` and a `BepInEx` folder sitting next to `Sailwind.exe`.
4. Launch the game. That's it. The bundle includes the BepInEx mod loader, so there's nothing else to install.

**Linux / Steam Deck:** set Sailwind's launch options (right-click Sailwind → Properties → Launch Options) to:
```
WINEDLLOVERRIDES="winhttp=n,b" %command%
```

### Manual install (if you already run other BepInEx mods)

Don't extract the bundle's `BepInEx` folder over your existing one. Just take the plugin:

1. Make sure you have [BepInEx 5.4.x (x64)](https://github.com/BepInEx/BepInEx/releases) installed and run once.
2. From the zip, copy BOTH plugin folders into your own `Sailwind/BepInEx/plugins/`:
   - **`BepInEx/plugins/SailwindCoop/`** (holds `SailwindCoop.dll` and `Facepunch.Steamworks.Win64.dll`)
   - **`BepInEx/plugins/SailwindPlayerModel/`** (holds `SailwindPlayerModel.dll`; co-op does not load
     without it, and it must be the version shipped in this zip or newer)

### Updating

**Re-extract and overwrite the old files, on every machine.** The network format changes
between releases, so a stale build on one machine will break the session for everyone.

## How to play

### Start a session

1. Everyone launches Sailwind. The **host** loads their world and boards their boat.
2. **Host:** press `Esc` → **Host Co-op** to open a lobby, then **Invite Friend** and pick someone.
   Keep inviting to fill the crew (up to the configured cap).
3. **Crew:** accept the Steam invite. You can be at the title screen (your latest save auto-loads)
   or already in your own game; either way you're teleported onto the host's deck.

### End a session

Order matters a little, but the mod is built so nobody gets stranded:

- **Host:** `Esc` → **Close Lobby** (or just quit). The host's game keeps running and saves normally.
- **Crew:** `Esc` → **Leave Lobby** or **Quit Game**. A guest is returned to a warning and the game
  closes, by design, so a guest never lingers on the host's save. **Your own solo save is left untouched.**

### Controls

It's all in the pause menu; there are no co-op hotkeys to remember.

| Key | What it does |
|-----|--------------|
| `Esc` | Open the co-op pause menu (Host / Invite / Join / Close or Leave Lobby / Recover Boat / Settings) |
| `F8` | Toggle the mod's verbose logging + a small corner indicator (see [Troubleshooting](#troubleshooting)) |
| `Shift`+`F8` | Toggle the full on-screen debug overlay (while logging is on) |

### Crew size

Crews of **2 to 8 players** (host + up to 7 guests) are supported; 8 is the bundled default.
Tune it with the `MaxPlayers` setting in `BepInEx/config/com.sailwindcoop.mod.cfg`
after running the game once.

```ini
[Coop]
## Maximum crew on one shared boat, including the host. 8 (host + 7) is the recommended default.
MaxPlayers = 8
```

## Troubleshooting & bug reports

**Capturing logs for a bug report (please do this):**
- The standard BepInEx log is `BepInEx/LogOutput.log` (always written).
- The mod's rich per-subsystem log is `BepInEx/SailwindCoop-verbose-<timestamp>.log` (one timestamped
  file per session, most recent ~10 kept), but it's **only written while debug mode is on**. Press
  **`F8`** at the start of a session on **every** machine to enable it.
  When reporting an issue, grab both files from **both** the host and the affected crewmate.

**A crewmate can't see the host / connection issues:**
- Make sure everyone is on the **exact same mod build** (re-extract the zip, overwriting).
- Check Steam shows you online (not invisible/away). Have the host re-open the lobby.

**Game crashes on startup:**
- Confirm the loader installed: `winhttp.dll` should be next to `Sailwind.exe`.
- Check `BepInEx/LogOutput.log` for the error.

**Something desynced / looks wrong mid-voyage:**
- See **[KNOWN-ISSUES.md](KNOWN-ISSUES.md)**. It lists the current limitations, so you can tell a
  known rough edge from a fresh bug. For structured testing, see
  **[PLAYTEST-GUIDE.md](PLAYTEST-GUIDE.md)**.

## Known limitations

- **One shared boat.** The crew sails the host's boat together; multiple crewed boats in one
  session are not supported yet.
- **Shared, host-authoritative wallet.** Money is one crew pool owned by the host; purchases
  by guests are validated against it.
- Everyone must run the **same mod version and the same Sailwind version** (targets v1.0.5).
- Full list: **[KNOWN-ISSUES.md](KNOWN-ISSUES.md)**.

## Building from source

<details>
<summary>For developers</summary>

### Requirements

- .NET SDK (for `dotnet build`)
- [BepInEx 5.4](https://github.com/BepInEx/BepInEx/releases) installed in your Sailwind folder
- [Facepunch.Steamworks](https://github.com/Facepunch/Facepunch.Steamworks) extracted to `src/SailwindCoop/libs/`

### Build

```bash
dotnet build src/SailwindCoop/SailwindCoop.csproj -c Release \
  -p:GameDir="C:/Program Files (x86)/Steam/steamapps/common/Sailwind"
```

Point `GameDir` at your Sailwind install. Output: `src/SailwindCoop/bin/Release/net472/SailwindCoop.dll`.

On Linux, `src/build.fish` wraps the same build (set `SAILWIND_GAME_DIR` to your install);
copy `src/deploy.fish.example` to `src/deploy.fish` for a local deploy helper.

### Project structure

```
src/SailwindCoop/
  Plugin.cs        # entry point + lifecycle
  Networking/      # Steam P2P, packet definitions/serialization, lobby/crew cap
  Sync/            # state-sync managers (boat, sleep, survival, trading, push, ...)
  Patches/         # Harmony patches for game hooks
  Player/          # remote + local player bodies
  UI/              # co-op menus + debug overlay
  Debug/           # verbose logging, profiling, debug mode (F8)
```

</details>

## Credits & license

Standing on MIT-licensed shoulders:

- **[Pillumz](https://github.com/Pillumz)** wrote the original
  [`Pillumz/sailwind-coop`](https://github.com/Pillumz/sailwind-coop) (MIT): the Steam-P2P co-op
  networking and the state-sync foundation a shared boat is built on.
- **This fork** ([DiamondMiner99](https://github.com/DiamondMiner99/sailwind-coop)) rebuilds the
  co-op UX on that foundation (menu-driven lobby, humanoid bodies, independent survival, crew
  sleep, join-from-title), scales it to a full crew (N-player), and runs the ongoing
  stability/hardening campaign on top.
- **[Raw Lion Workshop](https://store.steampowered.com/app/1764530/Sailwind/)** made Sailwind
  itself. Buy the game; it's wonderful.
- Thanks to our playtesters for braving the alpha seas.

All mod code MIT licensed; see [LICENSE](LICENSE). Not affiliated with or endorsed by the developers of Sailwind.
