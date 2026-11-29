# Co-op v0.7.0 plan: mod compatibility, round 2

Written 2026-11-18. Status lives in `docs/ROADMAP.md`; this file holds the design. Nothing here is built.

Scope, decided by the user 2026-11-18: compat for seventeen mods, plus the fixes already waiting. One release.
TimeScale, BetterStorm, Alarm Clock, Dizzy Clothesline, Sail Customization, Hanging Hammocks, Sailor's Keepsakes,
Throwing Hooks, Ship Shuffle, Better Fishing, Shattered Seas Expansion, Terra Incognita, Sea Life, Sailwind Radio
(audio streamed from the host), Tent and Plank, Shipwright and Transport, Economy Overhaul.

All findings come from reading source in `~/source/repos/sailwind-modrefs`. None of the seventeen was run in a session.

## Build order

Small first, so the shared plumbing is settled before the three large ones.

0. Plumbing: the shared `ModCompat` packet (see Packet ids) and the item-slot parity check (below).
1. TimeScale
2. BetterStorm
3. Alarm Clock
4. Dizzy Clothesline (it already links to co-op; this is a check and a promise, not a module)
5. Sail Customization
6. Hanging Hammocks
7. Sailor's Keepsakes
8. Throwing Hooks
9. Ship Shuffle
10. Better Fishing
11. Shattered Seas Expansion
12. Terra Incognita
13. Sea Life
14. Radio: items and controls, then the audio stream
15. Tent and Plank
16. Shipwright and Transport
17. Economy Overhaul, stages 1 to 6 (stage 4 reuses the Tent and Plank module; its fleet features meet Shipwright)
18. Fixes: pander33 on-screen message, the anchor report if a cause turns up, the crewmate sleep bar report (below).
    The save guard (`8e82d62`) is already in.
19. Review, one pass for always-on code and one per mod, then release.

The numbered sections below keep the order they were written in, not this one.

### Item-slot parity

Seven of these mods add items to `PrefabsDirectory` at fixed slots (Radio 43040 to 43055, Keepsakes 20460 on and
23530 on, Throwing Hooks, Hanging Hammocks, Better Fishing, Tent and Plank, Economy Overhaul). An item whose slot is
empty on the receiving machine cannot be spawned there. Instead of one parity segment per item mod, build one generic
check: after every mod has registered, hash the list of non-vanilla slots (index and prefab name) into a segment
`ITEMS=<hash>`, and on a mismatch name the slots that differ and the plugin that owns them where that can be found.
First see what `ModManifest` (report-only today) already gathers. Per-mod segments stay only where settings change
gameplay.

Every compat module follows the existing pattern: found by plugin GUID, members resolved by reflection at init, a
miss disables the module with one warning, a config kill switch per module.

### Packet ids

The packet type is one byte and the next free id is 239. Thirteen modules with an id each would not fit, and Dizzy
Clothesline takes the first id in 241 to 248 that co-op's `PacketType` enum does not define (it checks with
`Enum.IsDefined`). So:

- **239 `ModCompat`**: one packet for every compat module in this round, with a module byte and a kind byte in front
  of the payload. Reliable, host relays. Each section below says "its channel" for this.
- **240 `RadioAudio`**: its own id, because it is unreliable and sent 50 times a second.
- **241 to 248 are never defined by co-op.** They belong to Dizzy Clothesline. Comment this in `PacketType.cs`.
- 249 went to `BoatExtraDirt` in v0.6.1. Next free after this round: 250.

Earlier modules (MusicMod 236, Sail Damage 237, FurstMate 238) keep their ids.

Parity gate segments: `ITEMS` (generic, above), `BS`, `TI`, `EO`, `SSE`, `TP`, `SS`, `BF`, `SWT`. Sea Life, Alarm
Clock, Sail Customization, Dizzy Clothesline and TimeScale are not gated; Radio, Keepsakes, Throwing Hooks and Hanging
Hammocks are covered by `ITEMS`.

## 1. BetterStorm (DogEggz.BetterStorm, read at 1.2.4)

What already works: its 9 storms are appended to `WeatherStorms.storms`, and `WeatherState` sends every storm's
position and active bit by index. Wind runs on the host only, so its wind, gust and bonus-cap changes arrive with the
host's wind. The storm chance (awake or dormant) ends up in `active`, which is sent.

To build:

- **Guest movement.** Both mods prefix `WanderingStorm.Update`. On a guest, `ModStormController.CustomUpdate` must not
  translate, relocate or reroll. Patch `CustomUpdate` itself with a guest prefix that skips it, and run the same
  emission toggle co-op already runs for vanilla storms. Do not rely on prefix order.
- **Parity segment** `BS=<version>/<enabled storm bits>`. The enabled set decides the array, and the array is the wire
  format. Also check the total storm count stays under 32, the width of the active mask; widen the mask if not.
- **Magnetic Mist follow.** The follow, cooldown and totem-push state is static and saved per machine, and it follows
  `Camera.main`. Position is the host's already. Check what on a guest reads `MagneticMistFollow.IsFollowing` or the
  cooldown outside movement; if anything visible does, send that state (its channel).
- **Hurricane eye and per-storm visuals.** Driven from position and distance on each machine. Read `StormEye` for any
  timer or random state that would make two machines disagree about where the eye wall is.
- **Per-machine gameplay to check against co-op's own sync:** sandstorm dirt (`SandstormDirt.Tick`, every 20 s on
  `GameState.lastBoat`) against cleaning sync, and rain water (`RainEffects.ApplyRainGameplay` in a
  `BoatDamage.UpdateWaterAndDrag` prefix) against damage sync. If the host is authoritative for both, guests skip them.
- Lightning strike positions are rolled per machine. Vanilla is the same; left alone.
- The storm music player is local by design; left alone.

## 2. Terra Incognita (FluffyJesus, GUID in its Plugin.cs)

How it works: a seed per save in `modData["TerraIncognita.seed"]`. Prefixes on `StartMenu.StartNewGame` and
`StartMenu.LoadGame` hold the menu, build every island from the seed, then let the game load. `Plugin.Spawned` makes it
once per process. Islands get an `IslandHorizon` with index 0, so no scene streaming.

To build:

- **Seed and settings from the host.** Host writes lobby data `ti` = seed plus the generation settings
  (ScatterPerRegion, RouteIslandCount, SpawnIslands, wreck, camp, pond, forage toggles, WreckChance, CaveLootChance).
  Title join reads it before the phantom load and sets `Plugin.Seed` and the config values for the session, so Terra's
  own `LoadGame` prefix builds the host's layout. Restore the guest's config values on leave.
- **Already built with another layout.** A guest joining from the pause menu, or after a solo session in the same
  process, has islands from another seed. First check whether a return to the title screen tears them down. If there is
  no clean teardown, refuse the join with a plain message that says to restart the game and join from the title screen.
- **Layout checksum.** After the build, hash the placements (type, position, rotation) and compare in the handshake.
  Placement keeps clear of every island and port present at load, so another island mod on one side changes it. A
  mismatch refuses with a message naming Terra Incognita. This also catches any non-determinism between machines, which
  was not verified.
- **Forage and loot.** `Forage.Update` spawns unregistered `ShipItem`s within range of `Camera.main` and tracks each
  spot in `modData`. Guests skip the spawn and the bookkeeping. The host spawns for any crewmate in range (widen the
  camera test to crew positions), and item sync carries the items. A guest pickup already reaches the host through item
  sync, which is what marks the spot taken there. Once-per-game loot stays the host save's.
- **Ponds.** `WaterSource` stock is per machine. A guest's fill sends the amount to the host (its channel); the host applies it
  and sends stock back. Crater lakes and the oasis never run dry and need nothing.
- **Wreck masts.** `SnapMast` uses `UnityEngine.Random.onUnitSphere` for the break axis, so mast angles differ per
  machine. Cosmetic, but they have colliders. Seed `UnityEngine.Random` from the island seed around `Wrecks.Place`.
- Rumors are local text about islands that exist on both machines. Gulls are cosmetic. Left alone.
- Known limit to state: the host only keeps islands near itself, as with vanilla islands.

## 3. Sailwind Radio (Skeptic043, read at 1.5.13)

How it works: 16 devices (4 families x radio, small speaker, speaker, woofer) are real `ShipItem`s at prefab slots
43040 to 43055. State per device (`RadioState`: power, pause, volumes, bass, shuffle, collections, track, position,
stacked device) is keyed by instance id in `modData`. One radio plays at a time (`GlobalRadioArbiter`). Controls are
`GoPointerButton`s. Stacking removes the top device's native item. Four stalls sell them through the native sale path.

### Items and controls

- **Parity segment** `RAD=<version>`: the prefab slots must exist on both ends.
- **Host owns every `RadioState`.** Guests' button presses, knob changes and collection picks go to the host as
  commands (its channel); the host applies them through the mod's own methods and broadcasts the resulting state. Guests apply
  state without running their own playback set.
- **Stacking and unstacking.** The top device's item is destroyed and recreated. Route through the host: the guest sends
  the stack request, the host performs it, item sync removes or spawns the native item, and the channel carries the chain.
- **Join.** Host sends all radio records; a joiner clears its own save's records first.
- **Stalls.** Confirm co-op's `Shopkeeper` patches cover the Radio merchants (copies of native NPCs) and that stall
  stock is not sold twice. Restock runs on the host only.
- **Hooks, hammering down, carrying in inventory.** Check each against item sync; the Aestrin radio refuses hooks.

### Audio, streamed from the host

The host's machine is the only source: its music folders, or the app it captures. Guests' own libraries are not used
in a session.

- **Capture.** Tap the host's decoded stereo PCM before the speaker outputs and their spatialization. First task: find
  that point in `RadioPlayback` / `StreamedAudio` for file playback and in `ApplicationRing` for app capture, and
  confirm the host keeps decoding when it stands out of earshot of the radio.
- **Encode.** Opus through Concentus (pure C#, shipped as one more DLL in the zip with its license notice). 48 kHz
  stereo, 20 ms frames, about 64 to 96 kbit/s, on a worker thread.
- **Send.** Packet 240, unreliable, sequence number and sample clock per frame, to every guest while a radio is powered
  and not paused. About 8 to 12 KB/s of host uplink per guest.
- **Play.** On a guest the active radio is switched to an application-style input whose `ApplicationRing` is written by
  the network decoder instead of process loopback. The mod's own speaker outputs, falloff, bass filter, limiter and
  stacked speakers then work unchanged. A jitter buffer of about 120 ms sits in front of the ring, with Opus loss
  concealment for missing frames and a resync when the buffer drifts.
- **Display.** Title, artist and album go on the channel when the track changes, into the guest's `ITrackDisplay`.
- **Sleep and time warp.** Follow the host's `ContinueWhileSleeping`; when the host's radio goes quiet, so does the
  stream.
- **Switches.** `Coop.RadioAudioStream` (default on). Off, or Concentus missing: controls still sync and guests hear
  nothing from the radio.
- Not planned: a guest as the source, or more than one radio playing at once.

## 4. Sea Life (BryanP-JP19, read at 0.1.20, installed here)

Ambience only: kinematic animals with trigger colliders, spawned by a coroutine around the local player every 5 to 15
minutes, up to 35, with pods, wake riding and random surfacing.

- Guests skip `SpawnSeaLife` and each animal's AI update.
- Host: on spawn, send species, pod id, size, sex and position (its channel). Then a pose stream at about 4 Hz per animal
  (position in real coordinates, heading, speed) and animation triggers as events. Despawn as an event.
- Guests build the same prefab from their own bundle, interpolate the pose, and follow their own wave height so an
  animal sits in the guest's water.
- The host widens "the player" to the crew for spawn origin and wake interest, so animals appear near a guest who is on
  another boat.
- Joiner gets the current animals in one message.
- A crewmate without the mod sees nothing; no gate.
- Random Encounters drives pooled whales through this mod's classes. Leave that path alone and check that the guest
  skip does not catch it.

## 5. Economy Overhaul (DogEggz, read as outline only)

30k lines, 221 Harmony patches. The whole state is one object (`SaveState`, about 1 MB through BinaryFormatter) kept in
`modData[Guid]`. It registers new items in `PrefabsDirectory` (planks, tarps, poles, pallets, a pack, a manual) and
patches many methods co-op also patches (`EconomyUI`, `Shopkeeper`, `Mission.DeliverGood`,
`PlayerMissions.AcceptMission`, `Shipyard.ConfirmOrder`, `TraderBoat`, `MissionListUI`).

Before stage 2 is designed, the source needs a full read. The stages below are the shape, not the detail.

1. **Gate and ownership.** Parity segment `EO=<version>`. Guests do not run `World.Tick`, the day advance, port
   production or `Fleet.Tick`, and never write the state to their own save. On join the host sends the encoded state in
   chunks (its channel) and the guest decodes it with the mod's own `StateCodec`. Patch-order review against every method both
   mods touch.
2. **Markets and the trade book.** Host sends changed market records. A guest's buy, sell, bulk trade and cart service
   go to the host, which runs the mod's own code and answers. Price reports, demand events and exchange rates come
   from the host's state.
3. **Missions.** The four categories, modifiers and port capacity rewards on top of co-op's mission sync, the way
   Postal Expansion was done: the host builds the lists, accepts and completes.
4. **Cargo condition and the new items.** Water damage and fragile state per cargo item owned by the host; tarps,
   poles, pallets and planks as synced items with their placed state.
5. **Loans, rentals, bottomry, the trade office.** Every guest action routed to the host's wallet and state; rented
   and loaned ships through co-op's ownership sync.
6. **Visible traders.** Host simulates; guests get them as streamed boats the way NPC boats are.

Soft dependencies to keep in view: Postal Expansion (already has compat), Shipyard Expansion, Better Ports.

## 6. Alarm Clock (Skeptic043, com.skeptic043.sailwind.alarmclock, read at 0.3.0)

A daily alarm per chronometer, kept in `modData` by the chronometer's instance id. At the time on the clock's face it
rings for anyone within range (default 25 m) and calls `Sleep.instance.WakeUp()` for a sleeper. Set by holding Z and
scrolling; R switches it on, off, or stops a ring.

- **Alarm state.** Setting, switching and stopping go out on its channel, keyed by co-op's item id for the chronometer, and the
  host relays. Joiners get the host's alarms and drop their own save's.
- **Ringing** is decided on each machine from synced state and synced time, with that player's own range. No packet.
- **Waking.** A crew sleep is driven by the host's time skip. A local `WakeUp` on one machine must go through co-op's
  own wake path so the whole crew's sleep ends the way a thirst or storm wake does. Read `AlarmRinger` against
  `SleepSyncManager` before choosing where to hook; the alarm is skipped for inn rest, and house sleep needs the same
  answer.
- Check that the alarm time survives the sleep warp without ringing twice or being skipped, since time jumps in steps.
- A crewmate without the mod hears nothing and is woken by the crew wake. No gate.

## 7. Shattered Seas Expansion (TheOriginOfAllEvil, com.TheOriginOfAllEvil.ShatteredSeas, 0.1.3)

One file of code, last changed 2025-02-16. On `FloatingOriginManager.Start` it instantiates a boat prefab
(`BOAT Shroud Large`, the Veil Piercer clipper) from an asset bundle under the shifting world, re-parents its embark
collider and two dock moorings to Fort Aestrin, and borrows materials from a stock boat. Everything else about the
boat is in the bundle, which is not in the repo.

- **First: does it still load on Sailwind 0.40.1.** It was built before 0.39 changed boat purchase and inactive-boat
  physics. Get the release zip, dump the prefab's components, and check it against the current game before any co-op
  work. If it is broken in solo, co-op cannot fix that.
- **Parity segment** `SSE=<version>`: the boat must exist on both ends, as with HMS Leopard.
- **Boat registry.** Confirm co-op finds the clipper the way it finds stock boats: `BoatRefs`, `SaveableObject` scene
  index, purchase state, masts and sails, mooring ropes, embark collider, damage and bilge. `LeopardCompat` is the
  model for a mod boat. If the prefab uses only stock components, this may need a registry entry and nothing more.
- Its two extra dock moorings are scene objects on both machines; check they resolve by the same path for rope sync.
- The mod sets `GameState.currentBoat` and `lastBoat` to null in `FloatingOriginManager.Start` when its save cleaner is
  present or the manager is not the main one. Check that this does not run on a guest mid-join.

## 8. Tent and Plank (DogEggz.TentandPlank, read at 1.1.6)

Economy Overhaul's item and cargo code as a separate mod: the same classes as its `Item.cs` and `Waterdamage.cs`
(tarps, wood poles, pallets, planks, cargo water damage, fragile goods), with damage and tarp wear off by default.
State is one slot in `modData[Guid]`. 7.4k lines, 78 Harmony patches.

- **Parity segment** `TP=<version>/<damage toggles>`: new prefab slots, and the damage switches change gameplay.
- **Items.** Planks, poles, pallets and tarps are registered in `PrefabsDirectory`, so item sync carries the objects.
  What it does not carry is their placed state: a tarp tied to its four spots, a pole set as a fender or tent post, a
  pallet's stack. Those go on its channel from whoever placed them, through the host.
- **Cargo condition.** Water damage, drying and fragile damage per cargo item are simulated near the local player.
  The host simulates and sends each item's condition on change; guests skip the accrual and show the host's value in
  the look text and the stain.
- **Plank repairs** change hull damage, which the host owns already; route the guest's use to the host.
- **Price and reputation effects** of damaged cargo apply where the sale and the delivery run, which is the host.
- Build this as one module written against an interface both mods satisfy, so Economy Overhaul's stage 4 binds the same
  code to its own copies of the classes. A crew runs one of the two, not both; confirm how the mods treat each other.

## 9. Sail Customization (FluffyJesus, namespace SailEmblems, release 1.2.1)

Emblems and patterns painted on sails at the shipyard. One small record per sail (`EmblemState`: id, color, size,
stretch, offsets, mirror, along the foot, front only), encoded as a short string. Saved in `modData` under the mod's
GUID, keyed `boat sceneIndex : mast orderIndex : sail prefab : n-th of that prefab on the mast`, the same key scheme as
the author's Sail Damage. The paint also rides on each `SaveSailData` record so shipyard rebuilds keep it. The price is
added in a `Sail.GetSailPrice` postfix. The repo's source is one day older than the 1.2.1 release; check names against
the release DLL.

- **Model: `SailDamageCompat`.** Same author, same key, same shipyard rebuild behavior. Each machine diffs every sail's
  encoded state against the last synced one; a change goes to the host and the host relays (its channel). A sail object seen for
  the first time takes the synced value for its key instead of counting as a change, because the machine that did not
  place the order rebuilds its sails plain.
- **Shipyard orders.** Co-op already syncs the order (`ShipyardSyncManager`). Confirm the paint price reaches the
  host's wallet through `GetSailPrice` on the paying machine, and that Cancel restores the paint on every machine.
  Live preview while the window is open stays local; state goes out on confirm.
- **Joiners** get a replace-all from the host and drop their own save's paint, including the host's entries for boats
  not loaded yet.
- **Custom PNGs** (`e:custom/<name>`, files in `BepInEx/config/SailEmblems`). A crewmate without the file cannot draw
  it. The owner sends the PNG once per session on first use (reliable, chunked, with a size cap); receivers register it
  in memory for the session and do not write it to disk. Over the cap or refused: that sail shows plain there.
- **Known limit carried over from Sail Damage:** removing a sail can shift the keys of later sails of the same kind on
  that mast.
- A crewmate without the mod sees plain sails. No gate.
- Sail Damage's torn canvas and this mod's painted canvas both replace sail cloth materials; the mod has a `Compat.cs`
  for that. Check the two compat modules do not fight over a rebuilt sail.

## 10. Dizzy Clothesline (foxyv, com.dizzy.sailwind.clothesline, read at 0.3.23)

Ropes tied between two lamp hooks, with items hung along them. It already shares lines in co-op by itself:
`CoopLink.cs` finds `com.sailwindcoop.mod`, reflects into co-op's networking, registers a handler on a free packet
byte, and makes the host the owner of the lines.

Nothing to build. What co-op owes it:

- **Leave 241 to 248 undefined** (Packet ids above).
- **Keep the names it reflects.** All of these exist today and must not be renamed or change signature without telling
  the author: `Plugin.IsMultiplayer`, `IsHost`, `NetworkManager`; `P2PNetworkManager._handlers`, `RegisterHandler`,
  `SendToAllReliable(PacketType, Action<BinaryWriter>)`, `SendReliable(SteamId, PacketType, Action<BinaryWriter>)`,
  `SendToAllExcept(SteamId, PacketType, Action<BinaryWriter>, bool)`; `ItemSyncManager.Instance`,
  `OnLocalItemHung(ShipItem, ShipItem)`, `IsApplyingRemoteState` (with its setter), `ResyncHungStateTo(SteamId)`;
  `BoatSyncManager.IsJoinInProgress`, `SendBoatWorldStateTo(SteamId)`, `SendBoatWorldState()`;
  `CoopSave.ContextActive`; phantom slot 99. Add a comment at each naming Dizzy Clothesline, and a small test or
  startup self-check that resolves the same list so a rename fails loudly here first.
- Check `HooksHangMoreCompat` against it: it soft-depends on HooksHangMore and announces a hang through co-op's own
  `ItemHung` naming one of the line's hooks.
- Later, not this round: a small public message API so other mods stop reflecting into private members.

## 11. Ship Shuffle (Skeptic043, read at 1.0.3)

A new game shuffles which port each for-sale boat is moored at, from a seed and the config. The assignment is a text
record in `modData`, and loading a save restores it (`BoatRelocator`, `PlacementCoordinator`). A boat with no free
berth waits offshore, held in place until bought. It patches `PurchasableBoat.PurchaseBoat`, which co-op also patches
with a finalizer, plus a winch and a shipyard sail check, and has a special case for the HMS Leopard sale rig.

- **Parity segment** `SS=<version>`.
- **Host's assignment to guests.** A guest joins on a phantom save with no assignment, so its for-sale boats sit at the
  stock berths. Send the host's assignment text before or during the join and run the mod's own restore on the guest
  with it. First check what co-op already does for unowned boats: if their transforms and moorings stream from the
  host, the restore only has to cover dock moorings and the offshore hold.
- **Offshore hold.** Host only; guests take the position.
- **Purchase.** Check patch order with co-op's `PurchaseBoat` finalizer, and that the release from the hold happens on
  every machine when a guest buys.
- A relocated boat's home port matters to recovery and to the shipyard; check both read the same thing on a guest.

## 12. Better Fishing (bryon82, read at 1.7.0, hard-depends on HooksHangMore)

New items (sealing nails, empty crates, three lures) added in `PrefabsDirectory.PopulateShipItems` and placed in four
shops; whole fish removed from shops; crate sealing with a hammer; fish that pull and wiggle on the hook with a
tension per species; lure catch chances by latitude; configurable hook loss and line break; price changes for fish,
slices and salt; faster stoves and smokers.

- **Parity segment** `BF=<version>/<gameplay config>`: new prefab slots, changed shop stock and prices, and the catch
  and loss settings.
- **Catching.** Catch choice, lure bonus, hook loss and line break are rolled on the machine holding the rod
  (`FishingRodFish` patches). Check each against `FishingSyncManager`, which already has an open "two fish from one
  catch" bug in this area. The rod holder should stay the one that rolls.
- **Fish movement.** `FishMovement` pushes the bobber with random forces. It must run only for the rod's holder; other
  machines already get the bobber from the fishing stream. Wiggle is cosmetic and can run everywhere from the same
  species data.
- **Crate sealing.** `CrateSealer` and `HammerCrateSealer` turn a crate of one fish species into a sealed goods crate:
  items destroyed and one created. Route through the host like other crate operations, and check the sealing nails'
  amount change goes out.
- **Shops and prices.** Scene edits (`AddShopItems`, `RemoveWholeFish`) run on every machine with the mod. Price
  patches on `IslandMarket` and `Shopkeeper` take effect where the sale runs, which is the host.
- **Cooking speed.** Check against cooking sync, which gates on the host.

## 13. Shipwright and Transport (DogEggz.ShipwrightTransport, read at 0.2.1, outline only)

24k lines, 27 Harmony patches, state in one `modData` slot. Four features:

- **Shipwright:** order a copy of a vanilla ship at a shipyard, deliver materials, collect it from storage. Built ships
  can be sold.
- **Storage:** put a ship away at a shipyard for a fee; it leaves the world until retrieved.
- **Transport:** move a stored ship to another shipyard on paper, or have a ship really sail there with an NPC at the
  helm (`Sailing.cs`, 14k lines), or be towed.
- **Ship names** on nameplates.

What makes it large: co-op's boat sync assumes the game's fixed set of boats. This mod creates boats at runtime,
removes boats from the world, and sails boats with no player aboard.

1. **Read the whole source first**, with co-op's boat registry beside it: how a built copy gets its `SaveableObject`
   index, where a stored boat goes, and what drives a sailing transport.
2. **Gate and ownership.** Parity segment `SWT=<version>`. The host owns the mod's state; guests do not run orders,
   storage fees, voyages or the save. State goes to joiners on its channel.
3. **Runtime boats.** A built copy must come into existence on every machine with the same identity, at join and
   mid-session, and be covered by every per-boat system (state, sails, ropes, damage, items, ownership, shipyard).
   This is the core of the work and may need changes in always-on boat code, not only a compat module.
4. **Storage.** Storing and retrieving on every machine, with the boat's items. The refusal rules (crate with items,
   boat aboard, loaned ship, towed ship) are checked on the host.
5. **Transport.** Paper transports are host state. A sailing transport is a boat the host simulates and streams, with
   its helmsman as a visual; guests never run the voyage.
6. **UI actions from guests** (order, deliver materials, store, retrieve, transport, sell, rename) go to the host and
   are paid from the host wallet.
7. **Names.** Text per boat, sent on change and to joiners.

It knows about Economy Overhaul (loaned ships, the player trade fleet), Towable Boats, Dinghies and Virtual Crew by
GUID. The fleet side meets Economy Overhaul stage 5 and 6; design those two together.

## 14. TimeScale (NANDbrew, read at 1.0.2)

76 lines. A postfix on `Sun.Start` sets `Sun.sun.initialTimescale` from the player's config, which changes day
length, needs and spoilage.

- The host sends its `initialTimescale` in the handshake and on change; guests set theirs to match for the session and
  put their own back on leave. No gate, and it works for a guest without the mod.
- Check co-op for places that assume the vanilla 0.008: the sleep warp reads `initialTimescale` (`SleepSyncManager`
  near line 1129), and time sync, needs and spoilage should be read once with a non-standard scale in mind.
- Economy Overhaul divides by `.008` in its own tick; not ours to fix, but note it when both are installed.

## 15. Hanging Hammocks (FluffyJesus, release 1.1)

A hammock item that hangs from ceilings, nearby surfaces or Tent and Plank's wood poles, swings with the boat, has an
adjustable height, and is a vanilla bed for sleeping. Hung state is `modData[prefix + instanceId]` = rope length plus a
mode tag (pole, posts, free hooks with their positions), valid only while the item is nailed.

- **Item:** covered by `ITEMS` and item sync, including the rolled bundle.
- **Hung state.** Hanging, taking down and height changes go out on its channel keyed by co-op's item id: rope length,
  mode, and the hook points in the boat's frame. The receiver applies them through the mod's own hang path instead of
  searching for its own hooks, so both machines use the same anchor points. Joiners get every hung hammock.
- **Instance ids.** The mod keys on `SaveablePrefab.instanceId`. Check that co-op's item ids map to it on a guest, or
  key the sync on co-op's id and leave the mod's save alone on guests.
- **Swing** is a local visual driven by the boat's motion. Left alone; a sleeper's body may sit a little off.
- **Sleep.** It is a vanilla bed, so the crew sleep rules apply. Confirm the bed class is one co-op's sleep code
  recognizes, and that its Virtual Crew hooks do nothing without that mod.
- Player Model's planned hammock sitting (ROADMAP) is separate.

## 16. Sailor's Keepsakes (Viking-D-Mike, com.vikingdmike.adornosmod, read at 1.0.2)

About 45 decoration items (shields, helmets, swords, bonsai, incense burners, stands, a lamp bracket, a hidden
Mjolnir) sold in taverns, at slots 20460 on and 23530 on. One 4.5k-line file. Classes: `AdornoItem : ShipItem`,
`SoporteItem` (katana and helmet stands), `SoporteLamparaItem`, `EspaderoItem` (sword rack), `IncensoItem`,
`MjolnirItem`. Hanging on hooks goes through HooksHangMore, which already has compat.

- **Items:** covered by `ITEMS` and item sync. Version 1.0.0 used slots that clashed with Sail Damage; the hash catches
  a crew split across that change.
- **Stands and racks.** A sword on a rack or a helmet on a stand is an attachment the mod tracks itself. Send attach
  and detach on its channel (stand id, item id, slot), replayed to joiners, the way `HooksHangMoreCompat` does hooks.
- **Incense.** Lit state is a local particle system with a burn timer on `Time.time`. Send lit and out; each machine
  runs its own timer from the lit event.
- **Lamp bracket.** Read how a lantern sits on it; likely the same attachment case.
- **Shops.** Stock respawns a while after a purchase. Check that only the host respawns, or the crew gets duplicates.
- **Mjolnir** is found in the world, once. Its found state is in the mod's config or save; the host's copy decides, and
  the item itself travels by item sync. Read that part before building.

## 17. Throwing Hooks (Viking-D-Mike, read at 1.0.0)

Four thrown tools on a rope (axe, harpoon, two grapnels). R throws at a floating item up to about 35 m away; the tool
bites, a rope pulls the item in with physics, F grabs it. A harpoon thrown into open water has a 3% chance to come
back with a fish, spawned from `OceanFishes.GetFish`.

- **Items:** covered by `ITEMS` and item sync.
- **The throw.** The flying tool is a separate visual copy, not the item. Send throw, bite (target item id), release
  and return as events on its channel; other machines show the flight and the rope from the thrower's body.
- **The pull.** The rope moves a free-floating item with physics on the thrower's machine. Co-op has to treat the
  thrower as that item's authority for the length of the pull, the way a carry is, and hand it back on release. Read
  how free-floating items are owned today before choosing; this is the part that can fight item sync.
- **Grab.** F puts the tool in the inventory and the item in the hands; that is an ordinary pickup once the pull ends.
- **Harpoon fish.** The roll stays on the thrower; the fish is spawned through the host like other new items.
- **Shops.** Same restock check as Keepsakes.
- It refuses shop items, fixed items and items inside a boat; check those tests read synced state on a guest.

## Fix: crewmate sleep bar (SkyHorse, 2026-11-18, v0.6.0)

Report: "friend's sleep bar doesnt seem to be increasing when we sleep". No log. The reporter's plugin folder was
attached; it has Dizzy Clothesline, Tent and Plank, Sea Life, Shattered Seas Expansion and Sailor's Keepsakes from
this plan, plus about thirty others.

Read 2026-11-18, no cause confirmed:

- The guest fill path is intact: `TransitionToSleeping` sets `GameState.sleeping`, the guest's own
  `PlayerNeeds.LateUpdate` runs, `Sun.Update` gives it the local timescale (times 9 when `SleepApproved.IsTimeskip`),
  and the host's `SleepCycleState` sets `Time.timeScale` 16.
- No mod in the reporter's list that is installed here patches sleep or the sleep need. RadRefinements touches only
  movement, rowing and pump costs. TowableBoats makes vanilla's moored check false while towed, which co-op does not
  read. Not checked (no source or DLL here): PlayerHome, Rain Collector, SimpleTides, NANDFixes, PerformanceTweaks,
  RadFixes, BetterNPCBoats.
- The decompile read is 0.39. `PlayerNeeds` and `Sleep` in the installed game (the reporter is on the latest version)
  decompile to the same code; `Sun` differs only in fog and shadow lines.

Three ways the bar can look stuck with the code as it is:

1. Sleep debt. Vanilla pays debt first and gives the bar a fifth of the rate until debt is full. An underway nap is
   capped at 4.5 game hours on the host's clock, worth 36 points, so a crewmate in debt gains about 7.
2. Bed rest. A crewmate lying in bed before the crew sleep starts regains only up to 60.
3. The guest never receives or applies the 16x `SleepCycleState`. Then a nap is worth about 2 points. This would be a
   co-op defect; nothing in the code shows how it would happen.

The crewmate's `LogOutput.log` settles it without verbose logging: the `[NEEDS]` line every 30 seconds prints sleep,
sleepDebt, timeScale, sunTimescale and role, and `[SLEEP] Crew sleep started` prints moored and timeskip.

If it is 1, the question is design, not a bug: whether an underway crew nap should run until the crew is rested or
keep vanilla's 4.5 hour cap.

## Risks to say once

- This is by far the largest co-op release planned. Economy Overhaul, Shipwright and Transport and the Radio audio
  stream are each bigger than any earlier compat module, and Shipwright may reach into always-on boat code.
- All seventeen are read from source only. Economy Overhaul, Shipwright and Transport and Tent and Plank are read in
  outline; the first two need a full read (54k lines together) before their stages can be designed in detail.
- Terra Incognita's cross-machine determinism is unproven; the checksum turns a silent mismatch into a refusal.
- Shattered Seas Expansion is 21 months old and its boat prefab was not inspected. SkyHorse's crew runs it on the
  latest game version (2026-11-18), so it loads; whether its boat behaves under 0.39's purchase and physics changes is
  still unchecked.
- The audio stream is new ground for this mod: an encoder dependency, a second real-time path over Steam P2P, and a
  hook into another mod's audio threads.
- Throwing Hooks moves items with physics from a guest's machine, which is where item sync has been most fragile.
- DogEggz's and Viking-D-Mike's mods update often (five of them changed in the last three days); a reflected-member
  miss disables the module, and the parity segments keep mixed versions apart.
