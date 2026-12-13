using HarmonyLib;
using SailwindCoop.Debug;
using SailwindCoop.Networking.Packets;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Patches
{
    /// <summary>
    /// Harmony patches for item synchronization.
    /// </summary>
    [HarmonyPatch]
    public static class ItemPatches
    {
        /// <summary>
        /// Patch GoPointer.PickUpItem to sync pickup events.
        /// </summary>
        [HarmonyPatch(typeof(GoPointer), "PickUpItem")]
        [HarmonyPostfix]
        public static void OnPickUpItem(GoPointer __instance, PickupableItem item, bool __runOriginal)
        {
            if (!__runOriginal) return;
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var shipItem = item as ShipItem;
            if (shipItem != null)
            {
                var prefab = shipItem.GetComponent<SaveablePrefab>();
                VerboseLogger.Log("TRADING", "LOCAL", $"PickUpItem called, item={shipItem.name}, instanceId={prefab?.instanceId}");

                // LAZY ID CORRELATION: send ItemPickedUp - it establishes shared identity. Do not skip
                // SOLD shop items here; the pickup packet is what drives ID correlation for them.
                // (UNSOLD shop items are a vanilla-local INSPECTION and are gated inside OnLocalPickup -
                // broadcasting them made receivers Sell() the item for free.)
                ItemSyncManager.Instance?.OnLocalPickup(shipItem, -1);
            }
        }

        /// <summary>
        /// Patch GPButtonInventorySlot.InsertItem to sync when item enters player inventory.
        /// Without this, items appear "dropped" to other player when put in inventory.
        /// </summary>
        [HarmonyPatch(typeof(GPButtonInventorySlot), "InsertItem")]
        [HarmonyPostfix]
        public static void OnInventoryInsertItem(GPButtonInventorySlot __instance, ShipItem item)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var prefab = item?.GetComponent<SaveablePrefab>();
            VerboseLogger.Log("ITEM", "LOCAL", $"InsertItem called, item={item?.name}, instanceId={prefab?.instanceId}, slot={__instance.slotIndex}");

            // Send pickup with inventory slot index (0-4) instead of -1 (hand)
            ItemSyncManager.Instance?.OnLocalPickup(item, __instance.slotIndex);
        }

        /// <summary>
        /// Patch GoPointer.DropItem to sync drop events.
        /// </summary>
        [HarmonyPatch(typeof(GoPointer), "DropItem")]
        [HarmonyPrefix]
        public static void OnDropItemPrefix(GoPointer __instance)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            // Get the item before it's dropped
            var item = __instance.GetHeldItem();
            var shipItem = item as ShipItem;
            if (shipItem != null)
            {
                ItemSyncManager.Instance?.OnLocalDrop(shipItem);
            }
        }

        /// <summary>
        /// Patch ShipItem.DestroyItem to sync destruction.
        /// No blocking needed - both players are on same boat, items are never "out of range".
        /// </summary>
        [HarmonyPatch(typeof(ShipItem), "DestroyItem")]
        [HarmonyPrefix]
        public static bool OnDestroyItem(ShipItem __instance)
        {
            if (!Plugin.IsMultiplayer) return true;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return true;

            // Vanilla ItemRigidbody.FixedUpdate auto-destroys a SOLD, off-boat item once
            // it drifts >600m from THIS client's camera (a purely LOCAL level-of-detail cull, decomp
            // ItemRigidbody.cs:342-352: sold && currentWalkCol==null && outOfRange && layer!=26 && !recovering).
            // In co-op that local destroy goes through OnLocalItemDestroyed -> broadcast ItemDestroyed, which
            // deletes the SHARED crate for EVERYONE - so a mission crate set down on a dock vanishes for the
            // whole crew the moment one player sails >600m away (exactly the "a crate I placed disappeared for
            // the host" report). Range-culling must NOT propagate: suppress it locally and never broadcast, so
            // the crate persists (the host stays the source of truth for world crates). Matched to vanilla's
            // exact cull signature + a generous distance gate (no player-initiated destroy - eat/use/unseal/
            // deliver - ever happens hundreds of metres from the camera, so this can't swallow a real destroy).
            if (__instance != null && __instance.sold && __instance.currentWalkCol == null
                && !GameState.recovering && __instance.gameObject.layer != 26
                && !MissionPatches.AbandoningMission   // an abandon's cargo-good destroys are intentional, not a LOD cull
                // STOVE-FUEL exemption (2026-07-02 "-17300/3" stove counter): the comment below claims no
                // real destroy happens far from the camera, but fuel BURNOUT is a SIM-initiated destroy -
                // StoveFuel.Update runs `UnregisterBurntFuel(); DestroyItem();` EVERY FRAME until the object
                // dies. Suppressing it leaves an immortal burnt fuel whose per-frame UnregisterBurntFuel
                // decrements the stove's fuel count without floor (~60/s into deep negatives). A burnt
                // fuel's destroy is legitimate at ANY distance - never eat it.
                && !(__instance.GetComponent<StoveFuel>()?.inserted == true)
                // STREAM-OUT exemption (0.39 houses): a house's stored furniture is sold, has no walkCol
                // (it is parented to the house, not a boat) and streams out past this 300m gate, so this
                // guard used to eat vanilla's cache-out teardown entirely. BoatLocalItems had already
                // cached the items, so walking back to the house spawned a second copy on top of the
                // first, every time. parentObject==-2 is the cache-out sentinel; let those fall through to
                // the stream-out branch below, which destroys locally without broadcasting.
                && __instance.GetComponent<SaveablePrefab>()?.GetParentObject() != -2
                && Camera.main != null
                && Vector3.Distance(Camera.main.transform.position, __instance.transform.position) > 300f)
            {
                // 0.41 floating items found at sea are passing scenery to vanilla: culled once left behind. Kept
                // alive here, vanilla would log and retry the cull every physics step for the rest of the
                // session. An unsent one, a crewmate's own roll, or a crewmate's copy of one the host shared is
                // culled locally, the vanilla way, since the host owns the shared ones' lifetime. The host's
                // shared ones skip the guard so the destroy reaches the crew and their copies go too; since the
                // 2026-11-27 game update that includes ones from the save or rolled before hosting, which a
                // joiner gets with the world. One someone is holding or carrying keeps the guard.
                var lootPrefab = RandomFloatingItemSpawnerPatch.IsLoot(__instance) ? __instance.GetComponent<SaveablePrefab>() : null;
                bool lootHeld = lootPrefab != null && (__instance.held != null
                    || (lootPrefab.instanceId != 0 && ItemSyncManager.Instance?.IsItemHeld(lootPrefab.instanceId) == true));
                if (lootPrefab != null && !lootHeld)
                {
                    bool localOnly = !Plugin.IsHost || lootPrefab.instanceId == 0
                        || RandomFloatingItemSpawnerPatch.IsUnsent(__instance);
                    // Host, while a crewmate joins: the joiner's snapshot already holds this item and the joiner
                    // spawns its world items seconds later, so a destroy sent now would miss it and leave a
                    // phantom there for the session. Vanilla retries the cull every physics step, so it goes
                    // through, broadcast and all, once the join window closes.
                    if (!localOnly && ItemSyncManager.Instance?.IgnoreRemoteItemDestruction == true)
                        return false;
                    RandomFloatingItemSpawnerPatch.Forget(__instance);
                    if (localOnly)
                    {
                        ItemSyncManager.Instance?.NoteFloatingItemCulled(lootPrefab.instanceId);
                        VerboseLogger.Log("ITEM", "LOCAL", $"Out-of-range cull of floating item {__instance.name}, local only");
                        return true; // vanilla destroy, no ItemDestroyed broadcast
                    }
                    // Host, shared with the crew: fall through to the broadcast below.
                }
                else
                {
                    VerboseLogger.Log("ITEM", "LOCAL",
                        $"Suppressed out-of-range auto-destroy of {__instance.name} (co-op: a local range-cull must not delete the shared crate for everyone)");
                    return false; // skip vanilla DestroyItem -> item persists locally, no ItemDestroyed broadcast
                }
            }

            // During a RECOVERY, vanilla's sink-teardown (BoatLocalItems.CacheItemsOnSinking
            // -> SetItemsLoaded(false)) destroys every boat-parented furniture item and then RE-SPAWNS them locally
            // on each client. Broadcasting that destroy would wipe the furniture on guests.
            // Suppress only the BROADCAST for boat-parented
            // items mid-recovery; still destroy locally so vanilla's own respawn runs, and the authoritative
            // recovery snapshot (ClearBoatItems+SpawnItems) reconciles aboard guests. World items are untouched.
            if (Plugin.IsMultiplayer && GameState.recovering
                && __instance != null && __instance.GetComponentInParent<BoatRefs>() != null)
            {
                VerboseLogger.Log("ITEM", "LOCAL",
                    $"Suppressed recovery-teardown ItemDestroyed broadcast for boat item {__instance.name} (vanilla respawns it locally; snapshot reconciles)");
                return true; // destroy locally (vanilla respawns), do NOT broadcast
            }

            var prefab = __instance.GetComponent<SaveablePrefab>();

            // BOAT STREAM-OUT teardown (v0.2.29): when a boat drifts past the horizon, vanilla
            // BoatLocalItems.CacheItemsOnOutOfRange caches every item aboard and flags it
            // parentObject=-2; ShipItem.ProcessSaveable then DestroyItem()s each one. That is a purely
            // LOCAL LOD event (vanilla respawns from cache on stream-in), but it slips past both guards
            // above: boat items have currentWalkCol set, crate-contained items are layer 26, and
            // GameState.recovering is false. Broadcasting it deletes the boat's deck items AND crate
            // contents for every peer still in range - including the host, whose save then loses them
            // permanently (the "guest opens crate, items destroyed even for host" report). parentObject
            // is only ever set to -2 by CacheItemsOnOutOfRange, so this cannot swallow a real destroy.
            if (Plugin.IsMultiplayer && prefab != null && prefab.GetParentObject() == -2)
            {
                VerboseLogger.Log("ITEM", "LOCAL",
                    $"Suppressed stream-out ItemDestroyed broadcast for boat item {__instance.name} (local LOD cache; vanilla respawns on stream-in)");
                return true; // destroy locally (vanilla caches + respawns), do NOT broadcast
            }

            if (prefab != null)
            {
                ItemSyncManager.Instance?.OnLocalItemDestroyed(prefab.instanceId);
            }
            return true; // Let original run
        }

        /// <summary>
        /// Patch CrateInventory.InsertItem to sync crate insertions.
        /// The PREFIX captures the item's PRE-insert crate latch: vanilla InsertItem writes
        /// currentCrateId inside itself, so only a prefix can distinguish a mechanical RE-insert
        /// (stream-in/load reconstruction, where the item's SAVED currentCrateId already equals this
        /// crate) from a genuine player action that merely coincides with a load window.
        /// </summary>
        [HarmonyPatch(typeof(CrateInventory), "InsertItem")]
        [HarmonyPrefix]
        public static void OnCrateInsertItemPrefix(ShipItem item, ref int __state)
        {
            __state = item != null ? (item.GetComponent<SaveablePrefab>()?.currentCrateId ?? 0) : 0;
        }

        [HarmonyPatch(typeof(CrateInventory), "InsertItem")]
        [HarmonyPostfix]
        public static void OnCrateInsertItem(CrateInventory __instance, ShipItem item, int __state)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            // During a crate UNSEAL, the bulk CrateUnsealed packet is the single source of truth;
            // suppress the redundant per-item insert broadcast (it would flood guests with "item or crate not
            // found" because inserts arrive before the bulk spawn, and be double-emitted). Scoped to the crate unsealing.
            var crateId = __instance.GetComponent<SaveablePrefab>()?.instanceId ?? 0;
            if (crateId != 0 && ItemSyncManager.Instance?.IsCrateUnsealing(crateId) == true) return;

            // BOAT STREAM-IN respawn (v0.2.29, NARROWED v0.2.34): when ANY boat streams back into range
            // (or a save/join is loading), vanilla reconstructs cached items and each item's load
            // coroutine re-inserts itself by its SAVED currentCrateId. Those mechanical re-inserts must
            // not broadcast (peers rebuild from their own caches; the stream-out destroy broadcast is
            // suppressed to match). But GameState.loadingBoatLocalItems is a PROCESS-WIDE flag raised by
            // any boat crossing the horizon on THIS client (multi-frame window, frequent near NPC
            // traffic) and by the whole join-apply - so the old bare-flag guard also silently ate a
            // genuine PLAYER insert that merely coincided with an unrelated stream-in: permanent
            // contents divergence, the reported "crates sometimes appear empty for either host or crew,
            // and might appear fine on next load". Discriminator: a mechanical re-insert acts on an item
            // whose PRE-insert currentCrateId (prefix __state) already equals this crate; a player
            // insert arrives latched to 0 or a different crate. Suppress only the former.
            if (GameState.loadingBoatLocalItems || GameState.currentlyLoading)
            {
                if (crateId != 0 && __state == crateId)
                {
                    VerboseLogger.Log("ITEM", "CRATE", $"suppressed mechanical crate re-insert broadcast (load window, item pre-latched to crate {crateId})");
                    return;
                }
                VerboseLogger.Log("ITEM", "CRATE", $"load window active but insert is a player action (preCrateId={__state}, crate={crateId}); broadcasting");
            }

            ItemSyncManager.Instance?.OnLocalItemInsertedInCrate(item, __instance);
        }

        /// <summary>
        /// (2026-09-11, invisible-firewood report) Backstop for RefreshOpenCrateUI. CrateInventoryButton.PutItemBack,
        /// run for every button when the crate window closes, moves the button's item to layer 26 (ItemInCrate,
        /// not drawn by the main camera) and teleports it onto the crate. It only belongs to items still in the
        /// crate. A button holding anything else, a stale reference to an item that has since been withdrawn,
        /// would hide a live item lying out in the world or sitting in someone's hands. Drop the stale reference
        /// and skip. Traverse rather than a FieldRef so a renamed vanilla field fails open to vanilla behavior.
        /// </summary>
        [HarmonyPatch(typeof(CrateInventoryButton), "PutItemBack")]
        [HarmonyPrefix]
        public static bool OnCrateButtonPutItemBack(CrateInventoryButton __instance, CrateInventory crate)
        {
            if (!Plugin.IsMultiplayer) return true;

            var field = Traverse.Create(__instance).Field("currentItem");
            var item = field.GetValue<ShipItem>();
            if (item == null) return true;
            if (crate != null && crate.containedItems != null && crate.containedItems.Contains(item)) return true;

            field.SetValue(null);
            VerboseLogger.Log("ITEM", "CRATE", $"crate window close: skipped hiding {item.gameObject.name}, it is no longer in the crate");
            return false;
        }

        /// <summary>
        /// Patch CrateInventory.WithdrawItem to sync crate withdrawals.
        /// </summary>
        [HarmonyPatch(typeof(CrateInventory), "WithdrawItem")]
        [HarmonyPostfix]
        public static void OnCrateWithdrawItem(CrateInventory __instance, ShipItem item)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            ItemSyncManager.Instance?.OnLocalItemRemovedFromCrate(item, __instance);
        }

        /// <summary>
        /// (v0.2.29) Cargo transport hire: vanilla InsertItem is purely local (local wallet deduct +
        /// local cargo list + scale-zero the item), which desynced everything a guest transported.
        /// Guest: run vanilla's own pre-checks for instant UX, then route the transaction to the host
        /// and cancel. Host: let vanilla run; the postfix broadcasts the applied insert.
        /// </summary>
        [HarmonyPatch(typeof(CargoCarrier), "InsertItem")]
        [HarmonyPrefix]
        public static bool OnCargoInsertPrefix(CargoCarrier __instance, ShipItem item)
        {
            if (!Plugin.IsMultiplayer) return true;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return true;
            if (Plugin.IsHost) return true; // vanilla runs; postfix broadcasts

            // Mirror vanilla's rejects locally so the guest gets the same notifications without a round trip
            if (item is ShipItemCrate && item.amount <= 0f)
            {
                NotificationUi.instance.ShowNotification("Cannot transport\nunsealed crates.");
                return false;
            }
            if (PlayerGold.currency[(int)__instance.currency] < __instance.GetTransportPrice(item))
            {
                NotificationUi.instance.ShowNotification("Not enough money.");
                return false;
            }

            ItemSyncManager.Instance?.RequestCargoInsert(__instance, item);
            return false; // host applies + broadcasts; we apply on CargoInserted
        }

        [HarmonyPatch(typeof(CargoCarrier), "InsertItem")]
        [HarmonyPostfix]
        public static void OnCargoInsertPostfix(CargoCarrier __instance, ShipItem item)
        {
            if (!Plugin.IsMultiplayer || !Plugin.IsHost) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            // Vanilla early-outs (unsealed crate / not enough money) never reach cargo.Add,
            // so list membership is the "insert actually happened" signal.
            if (item != null && __instance.cargo != null && __instance.cargo.Contains(item))
                ItemSyncManager.Instance?.BroadcastCargoInserted(__instance, item);
        }

        /// <summary>
        /// (v0.2.29) Cargo withdraw: guest routes to host (by item id - list order isn't guaranteed);
        /// host runs vanilla and the postfix broadcasts. __state carries (itemId, price) captured
        /// before vanilla mutates the list.
        /// </summary>
        [HarmonyPatch(typeof(CargoCarrier), "WithdrawItem")]
        [HarmonyPrefix]
        public static bool OnCargoWithdrawPrefix(CargoCarrier __instance, GoPointer activatingPointer, int index, ref int __state)
        {
            __state = 0;
            if (!Plugin.IsMultiplayer) return true;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return true;
            if (index < 0 || index >= __instance.cargo.Count) return true; // let vanilla handle/no-op
            // An item destroyed while the cart list is open stays as a null entry, which the game shows as
            // "--missing--" since its December 2026 update. There is nothing to withdraw, and vanilla would throw on
            // it before charging anything, so the click does nothing.
            if (__instance.cargo[index] == null) return false;

            if (Plugin.IsHost)
            {
                __state = __instance.cargo[index].GetComponent<SaveablePrefab>()?.instanceId ?? 0;
                _hostWithdrawPrice = Mathf.RoundToInt(__instance.GetWithdrawPrice(index));
                return true;
            }

            // (v0.2.34) Mirror vanilla's own hands-full precondition (decomp CargoCarrier.WithdrawItem
            // no-ops with an error log while holding an item). Without this the guest routed the
            // withdraw anyway; the CargoWithdrawn apply's hand-guard then left the item lying at the
            // cart instead of in hand - one of the "cart service sketchy for a crewman" shapes.
            if (activatingPointer != null && activatingPointer.GetHeldItem() != null)
                return false;

            // Guest: mirror vanilla's money reject locally, then route
            if (PlayerGold.currency[(int)__instance.currency] < Mathf.RoundToInt(__instance.GetWithdrawPrice(index)))
            {
                NotificationUi.instance.ShowNotification("Not enough money.");
                return false;
            }
            ItemSyncManager.Instance?.RequestCargoWithdraw(__instance, index);
            return false;
        }

        [HarmonyPatch(typeof(CargoCarrier), "WithdrawItem")]
        [HarmonyPostfix]
        public static void OnCargoWithdrawPostfix(CargoCarrier __instance, int index, int __state)
        {
            if (!Plugin.IsMultiplayer || !Plugin.IsHost || __state == 0) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            // Vanilla removes the entry on success (held-item reject leaves it in place)
            bool stillThere = false;
            foreach (var c in __instance.cargo)
                if (c != null && c.GetComponent<SaveablePrefab>()?.instanceId == __state) { stillThere = true; break; }
            if (!stillThere)
                ItemSyncManager.Instance?.BroadcastCargoWithdrawn(__instance, __state, _hostWithdrawPrice, Steamworks.SteamClient.SteamId);
        }

        // Withdraw price captured in the prefix (main-thread only; vanilla mutates the list before the
        // postfix so it cannot be recomputed there). __state carries the item id.
        private static int _hostWithdrawPrice;

        /// <summary>
        /// Verbose trading trace: logs when a shop item is clicked (OnAltActivate).
        /// </summary>
        [HarmonyPatch(typeof(ShipItem), "OnAltActivate")]
        public static class ShipItemOnAltActivateDiagnosticPatch
        {
            [HarmonyPrefix]
            public static void Prefix(ShipItem __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                var prefab = __instance.GetComponent<SaveablePrefab>();
                var shopArea = Traverse.Create(__instance).Field("shopArea").GetValue<ShopArea>();
                VerboseLogger.Log("TRADING", "DIAG", $"OnAltActivate, item={__instance.name}, id={prefab?.instanceId}, sold={__instance.sold}, hasShopArea={(shopArea != null)}");
            }
        }

        /// <summary>
        /// Verbose trading trace: logs the full purchase flow at TryToSellItem (player BUYING from shop).
        /// </summary>
        [HarmonyPatch(typeof(Shopkeeper), nameof(Shopkeeper.TryToSellItem))]
        public static class TryToSellItemDiagnosticPatch
        {
            [HarmonyPrefix]
            public static void Prefix(ShipItem item)
            {
                if (!Plugin.IsMultiplayer) return;
                var prefab = item?.GetComponent<SaveablePrefab>();
                VerboseLogger.Log("TRADING", "DIAG", $"TryToSellItem ENTER, item={item?.name}, id={prefab?.instanceId}, sold={item?.sold}");
            }

            [HarmonyPostfix]
            public static void Postfix(ShipItem item)
            {
                if (!Plugin.IsMultiplayer) return;
                var prefab = item?.GetComponent<SaveablePrefab>();
                VerboseLogger.Log("TRADING", "DIAG", $"TryToSellItem EXIT, item={item?.name}, id={prefab?.instanceId}, sold={item?.sold}");
            }
        }

        /// <summary>
        /// Patch ShipItem.Sell to sync when item is bought (becomes owned by player).
        /// Captures the original position in Prefix for shop item removal sync, and
        /// marks the item as purchased in Prefix to prevent a pickup race condition.
        /// </summary>
        [HarmonyPatch(typeof(ShipItem), "Sell")]
        public static class ShipItemSellPatch
        {
            // Capture data from Prefix to pass to Postfix
            [System.ThreadStatic]
            private static Vector3 _originalPosition;
            [System.ThreadStatic]
            private static int _prefabIndex;
            // Whether the buyer ALREADY held the item when Sell() started. Discriminates the two purchase
            // flows: point-at-buy (held==null at ENTER; Sell's own pointedAtBy.PickUpItem fires the pickup
            // broadcast) vs inspect-then-buy-in-hand (held!=null at ENTER; NO pickup ever fires after the
            // purchase, so Postfix must retro-send one). Checking held in Postfix alone can't tell them
            // apart - it is non-null in BOTH by then, and retro-sending on the point-at-buy flow would
            // double-broadcast the pickup.
            [System.ThreadStatic]
            private static bool _heldAtSellEnter;

            [HarmonyPrefix]
            public static void Prefix(ShipItem __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                var prefab = __instance.GetComponent<SaveablePrefab>();

                // Capture original position BEFORE item moves to player's hands
                _originalPosition = __instance.transform.position;
                _prefabIndex = prefab?.prefabIndex ?? 0;
                _heldAtSellEnter = __instance.held != null;

                // Mark as just purchased EARLY to prevent pickup race
                // This ensures OnPickUpItem skips sync even if it runs before Postfix
                ItemSyncManager.Instance?.MarkItemAsJustPurchased(prefab?.instanceId ?? 0);

                var pointedAtBy = Traverse.Create(__instance).Field("pointedAtBy").GetValue<GoPointer>();
                VerboseLogger.Log("TRADING", "DIAG", $"ShipItem.Sell ENTER, item={__instance.name}, id={prefab?.instanceId}, pointedAtBy={(pointedAtBy != null ? "valid" : "NULL")}, pos={_originalPosition}");
            }

            [HarmonyPostfix]
            public static void Postfix(ShipItem __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var prefab = __instance.GetComponent<SaveablePrefab>();
                var held = __instance.held;
                VerboseLogger.Log("TRADING", "DIAG", $"ShipItem.Sell EXIT, item={__instance.name}, id={prefab?.instanceId}, sold={__instance.sold}, held={(held != null ? "picked up" : "NOT picked up")}, parent={__instance.transform.parent?.name}, pos={__instance.transform.position}");

                // LAZY ID CORRELATION: Don't spawn shop items - both players already have them
                // ID sync happens via ItemPickedUp packet with position correlation
                // Only spawn truly new items (mission rewards, etc. - not from vendor stalls)
                if (_prefabIndex <= 0)
                {
                    // Not a shop item - spawn for other player
                    ItemSyncManager.Instance?.OnLocalItemSpawned(__instance);
                }
                else
                {
                    VerboseLogger.Log("TRADING", "DIAG", $"Skipping ItemSpawned for shop item - using lazy ID correlation");
                }

                // ShopItemBought is now disabled (receiver is a deliberate no-op; the ItemPickedUp-driven
                // Sell() in OnRemoteItemPickedUp is the purchase propagation)
                // Keeping the send for backwards compatibility but receiver ignores it
                if (_prefabIndex > 0)
                {
                    ItemSyncManager.Instance?.OnLocalShopItemBought(_prefabIndex, _originalPosition);
                }

                // INSPECT-THEN-BUY-IN-HAND retro-send (2026-07-02 free-item fix, step 4): with unsold-item
                // inspection pickups now suppressed (ItemSyncManager.OnLocalPickup gate), the ONE purchase
                // flow left with no pickup broadcast is buying an item you are ALREADY holding - vanilla
                // Sell() skips pointedAtBy.PickUpItem when held (ShipItem.cs:514-517), so no pickup event
                // fires after the purchase and the other machines would never learn the sale. Retro-send
                // the pickup NOW, carrying the Prefix-captured TABLE position instead of the in-hand pose:
                // receivers' prefab+position correlation (maxDist=3) must hit their copy, which still sits
                // on the shop table at dist~0 - the hand pose would correlate to nothing (or the wrong
                // item). Receivers then Sell() their copy via the normal ItemPickedUp purchase propagation.
                // Effectively host-buy-only: a guest's purchases route via ShopTradeRequest, whose Sell runs
                // under IsApplyingRemoteState (already excluded above).
                if (_heldAtSellEnter && __instance.held != null)
                {
                    ItemSyncManager.Instance?.OnLocalPickup(__instance, -1, _originalPosition);
                }
            }
        }

        // NOTE: ItemRigidbody.FixedUpdate patch removed - both players on same boat,
        // items are never 600m out of range. No need to disable cleanup every frame.

        /// <summary>
        /// Patch HangableItem.ConnectJoint to sync when item is hung.
        /// </summary>
        [HarmonyPatch(typeof(HangableItem), "ConnectJoint")]
        [HarmonyPostfix]
        public static void OnConnectJoint(HangableItem __instance, Collider hook)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var item = __instance.GetComponent<ShipItem>();
            var hookItem = hook?.GetComponent<ShipItem>();

            if (item != null && hookItem != null)
            {
                ItemSyncManager.Instance?.OnLocalItemHung(item, hookItem);
            }
        }

        /// <summary>
        /// Patch HangableItem.DisconnectJoint to sync when item is unhung.
        /// Skip if item is held - pickup handles that, and game calls DisconnectJoint defensively.
        /// </summary>
        [HarmonyPatch(typeof(HangableItem), "DisconnectJoint")]
        [HarmonyPostfix]
        public static void OnDisconnectJoint(HangableItem __instance)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var item = __instance.GetComponent<ShipItem>();
            if (item == null) return;

            // Skip if item is held locally
            if (item.held != null) return;

            // Skip if item is held by any player (including remote) - prevents echo
            var prefab = item.GetComponent<SaveablePrefab>();
            if (prefab != null && ItemSyncManager.Instance?.IsItemHeld(prefab.instanceId) == true) return;

            ItemSyncManager.Instance?.OnLocalItemUnhung(item);
        }

        /// <summary>
        /// Patch CrateSealUI.Activate to intercept unseal requests.
        /// When player clicks "unseal" on sealed crate, route through sync system.
        /// </summary>
        [HarmonyPatch(typeof(CrateSealUI), "Activate")]
        [HarmonyPrefix]
        public static bool OnCrateUnseal(CrateSealUI __instance)
        {
            if (!Plugin.IsMultiplayer) return true; // Let original run

            var crate = __instance.currentCrate;
            if (crate != null)
            {
                // Route through sync - host unseals, broadcasts result
                ItemSyncManager.Instance?.OnLocalCrateUnsealRequest(crate);
                __instance.HideUI(true);
                return false; // Skip original
            }

            return true;
        }

        /// <summary>
        /// Patch CrateInventory.OpenCrate to suppress UI on host during remote unseal.
        /// When guest unseals, host calls UnsealCrate() which internally opens UI after 2 frames.
        /// We must block this UI on host - only guest should see it.
        /// </summary>
        [HarmonyPatch(typeof(CrateInventory), "OpenCrate")]
        [HarmonyPrefix]
        public static bool OnCrateOpen(CrateInventory __instance)
        {
            if (!Plugin.IsMultiplayer) return true;
            if (!Plugin.IsHost) return true; // Only affects host

            // Check if this specific crate is being remotely unsealed
            var prefab = __instance.GetComponent<SaveablePrefab>();
            if (prefab != null && ItemSyncManager.Instance?.IsRemoteUnsealing(prefab.instanceId) == true)
            {
                return false; // Block UI for this crate on host
            }

            return true;
        }

        #region Pipe Sync

        /// <summary>
        /// Patch ShipItemPipe.LoadTobacco to sync pipe filling.
        /// Called when player clicks pipe with tobacco to fill it.
        /// </summary>
        [HarmonyPatch(typeof(ShipItemPipe), "LoadTobacco")]
        [HarmonyPostfix]
        public static void OnLoadTobacco(ShipItemPipe __instance, ShipItemTobacco tobacco)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var prefab = __instance.GetComponent<SaveablePrefab>();
            if (prefab == null || prefab.instanceId == 0) return;

            // tobacco.tobaccoType is already stored in pipe.amount by LoadTobacco
            var packet = new PipeFilledPacket
            {
                PipeInstanceId = prefab.instanceId,
                TobaccoType = tobacco.tobaccoType
            };

            VerboseLogger.Log("ITEM", "SEND", $"PipeFilled, pipeId={prefab.instanceId}, tobaccoType={tobacco.tobaccoType}");

            Plugin.NetworkManager.SendToAllReliable(PacketType.PipeFilled, w =>
            {
                PacketSerializer.WritePipeFilled(w, packet);
            });
        }

        #endregion

        #region Nail Sync

        /// <summary>
        /// Patch ShipItemHammer.NailItem to sync nailing. NailItem has early-return failure paths
        /// (not on floor, still moving), so only send when the flag actually flipped to true.
        /// </summary>
        [HarmonyPatch(typeof(ShipItemHammer), "NailItem")]
        [HarmonyPostfix]
        public static void OnNailItem(ShipItem item)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;
            if (item == null || !item.nailed) return;

            var prefab = item.GetComponent<SaveablePrefab>();
            if (prefab == null || prefab.instanceId == 0) return;

            SendNailState(prefab.instanceId, true);
        }

        /// <summary>
        /// Patch ShipItemHammer.OnAltActivate to sync un-nailing. The instant un-nail path flips
        /// pointedAtItem.nailed true->false inside the original, so capture the pointed-at item
        /// in a prefix and compare after.
        /// </summary>
        [HarmonyPatch(typeof(ShipItemHammer), "OnAltActivate")]
        [HarmonyPrefix]
        public static void OnHammerAltActivatePrefix(ShipItemHammer __instance, out ShipItem __state)
        {
            __state = null;
            if (!Plugin.IsMultiplayer) return;
            if (__instance.held == null) return;

            var pointedAt = __instance.held.GetPointedAtItem();
            if (pointedAt != null && pointedAt.nailed)
                __state = pointedAt;
        }

        [HarmonyPatch(typeof(ShipItemHammer), "OnAltActivate")]
        [HarmonyPostfix]
        public static void OnHammerAltActivatePostfix(ShipItem __state)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;
            if (__state == null || __state.nailed) return; // was nailed before, still nailed => no un-nail happened

            var prefab = __state.GetComponent<SaveablePrefab>();
            if (prefab == null || prefab.instanceId == 0) return;

            SendNailState(prefab.instanceId, false);
        }

        private static void SendNailState(int instanceId, bool nailed)
        {
            var packet = new NailStatePacket
            {
                ItemInstanceId = instanceId,
                Nailed = nailed
            };

            VerboseLogger.Log("ITEM", "SEND", $"NailState, itemId={instanceId}, nailed={nailed}");

            Plugin.NetworkManager.SendToAllReliable(PacketType.NailState, w =>
            {
                PacketSerializer.WriteNailState(w, packet);
            });
        }

        #endregion

        #region Light Sync

        /// <summary>
        /// Patch ShipItemLight.SetLight to sync lantern on/off state.
        /// Called when player clicks lantern to toggle light.
        /// </summary>
        [HarmonyPatch(typeof(ShipItemLight), "SetLight")]
        [HarmonyPostfix]
        public static void OnSetLight(ShipItemLight __instance, bool state)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            var prefab = __instance.GetComponent<SaveablePrefab>();
            if (prefab == null || prefab.instanceId == 0) return;

            var packet = new LightStatePacket
            {
                ItemInstanceId = prefab.instanceId,
                IsOn = state
            };

            VerboseLogger.Log("ITEM", "SEND", $"LightState, id={prefab.instanceId}, on={state}");

            Plugin.NetworkManager.SendToAllReliable(PacketType.LightState, w =>
            {
                PacketSerializer.WriteLightState(w, packet);
            });
        }

        /// <summary>
        /// Patch ShipItemLight.LoadFuel to sync the lamp's fuel (ShipItem.health) after a refill.
        /// Vanilla LoadFuel writes health directly (candle: health = initialHealth; oil: health += amount)
        /// with no other hookable side effect, and the receive path for LightState calls the REAL
        /// SetLight, whose "if (health <= 0) state = false" gate forces a remote lamp back off unless
        /// its health was also synced. Without this, a crewman's refill consumed the candle everywhere
        /// (DestroyItem broadcasts) while every OTHER machine kept a dead lamp.
        /// Mirrors ShipItemBottleOnItemClickPatch's container-health sync (SurvivalPatches).
        /// </summary>
        [HarmonyPatch(typeof(ShipItemLight), "LoadFuel")]
        [HarmonyPostfix]
        public static void OnLoadFuel(ShipItemLight __instance, ShipItemLanternFuel fuel)
        {
            if (!Plugin.IsMultiplayer) return;
            if (ItemSyncManager.Instance?.IsApplyingRemoteState == true) return;

            Plugin.ItemSyncManager?.OnLocalItemHealthChanged(__instance, forceSync: true);

            // The oil branch drains the held oil bottle rather than destroying it (the candle
            // branch's RequestCandle -> DestroyItem already broadcasts on its own).
            if (__instance.usesOil && fuel != null)
            {
                Plugin.ItemSyncManager?.OnLocalItemHealthChanged(fuel, forceSync: true);
            }
        }

        #endregion

        #region Placement preview

        /// <summary>
        /// (v0.3.0) Keep the green wall-placement ghost LOCAL.
        ///
        /// Reported from the playtest: a crewmate holding a placeable item (a map, say) painted a bright
        /// green translucent copy of it on EVERY other player's screen, as though they were placing it. The
        /// preview is an aiming affordance for whoever is holding the thing - nobody else has a use for it,
        /// and it hangs in the world where the item is not.
        ///
        /// Vanilla gates the preview on `held != null` (ShipItem.Update) and paints it through
        /// `held.GetTargeter()` (ShipItem.SetUpTargeter). "Held" is the only ownership notion it has, and it
        /// is not really one: DisarmRemoteHeldItemPhysics has to put SOMETHING in `held` to stop the item
        /// behaving like a loose physics object while a remote player carries it, and what it puts there is
        /// a GoPointer found on THIS machine. So a remotely carried wall item drives a local targeter, and a
        /// targeter is a plain world GameObject, so the local camera renders it.
        ///
        /// The honest ownership test is on the pointer side. GoPointer.PickUpItem assigns `heldItem = item`
        /// and `item.held = this` together, and DropItem clears both, so the round trip only closes for an
        /// item this machine's player actually picked up. The disarm sets one side and never the other.
        ///
        /// Skipping SetUpTargeter suppresses the ghost and nothing else: it has a single call site, and its
        /// entire body is four local computations plus the DisplayTargeter call. `inRangeOfWall`,
        /// `attachPos` and `attachRot` are still computed by Update, which the drop path needs. Stateless,
        /// so nothing is left broken if an item is destroyed or a peer drops mid-carry - the next frame
        /// simply answers correctly again.
        /// </summary>
        [HarmonyPatch(typeof(ShipItem), "SetUpTargeter")]
        [HarmonyPrefix]
        public static bool SuppressRemotePlacementTargeter(ShipItem __instance)
        {
            if (!Plugin.IsMultiplayer) return true;
            var pointer = __instance.held;
            return pointer != null && (object)pointer.GetHeldItem() == __instance;
        }

        #endregion
    }
}
