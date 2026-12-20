using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static class BoatUtility
    {
        // Cache boats. (v0.2.32) Boats CAN change during gameplay - modded boats (HMS Leopard's
        // cutter) are spawned/activated at runtime - so the cache is invalidated on every lobby
        // create/join/leave (Plugin lobby handlers) and whenever a compat module spawns or toggles
        // a boat (LeopardSyncManager.ApplyCutterState).
        private static Dictionary<string, SaveableObject> _cachedBoats;

        // Cache rope controllers per boat - must be invalidated when sails change (via LoadData)
        private static Dictionary<SaveableObject, RopeController[]> _cachedRopes =
            new Dictionary<SaveableObject, RopeController[]>();

        // Build 27539301 put a RigidbodySafetyMonitor on the stock boats: after each physics step, a moving hull
        // that went more than 5 m since the last one is put back where it was, with its old velocity. Co-op moves
        // a guest's hull by writing its position (join placement, catch-up snaps), and the monitor would undo each
        // of those, and the next snap after it, and so on. Looked up by name so a game without the class still
        // loads this one.
        private static System.Type _safetyMonitorType;
        private static System.Reflection.MethodInfo _safetyOnWorldShift;
        private static bool _safetyResolved, _safetyFailed;

        /// <summary>
        /// Call after moving a boat by writing its transform. Moves the boat's safety monitor's last safe pose by
        /// the same amount, as the game does for its own floating-origin shift, so the monitor does not take the
        /// move for a physics glitch and put the boat back. No-op for a boat without one (modded hulls, older
        /// games). Never throws.
        /// </summary>
        public static void NoteBoatTeleport(Component boat, Vector3 delta)
        {
            if (boat == null || _safetyFailed || delta.sqrMagnitude < 1e-6f) return;
            try
            {
                if (!_safetyResolved)
                {
                    _safetyResolved = true;
                    _safetyMonitorType = AccessTools.TypeByName("RigidbodySafetyMonitor");
                    if (_safetyMonitorType != null)
                        _safetyOnWorldShift = AccessTools.Method(_safetyMonitorType, "OnWorldShift", new[] { typeof(Vector3) });
                    if (_safetyMonitorType != null && _safetyOnWorldShift == null)
                        Plugin.Log.LogWarning("[Boat] RigidbodySafetyMonitor.OnWorldShift not found; a boat teleport may be undone by the game");
                }
                if (_safetyOnWorldShift == null) return;
                var monitor = boat.GetComponent(_safetyMonitorType);
                if (monitor != null) _safetyOnWorldShift.Invoke(monitor, new object[] { delta });
            }
            catch (System.Exception e)
            {
                _safetyFailed = true;
                Plugin.Log.LogWarning("[Boat] Could not tell the boat's safety monitor about a teleport: " + e.GetBaseException().Message);
            }
        }

        /// <summary>
        /// Find all boats in the scene (cached until ClearCaches is called - lobby lifecycle events
        /// and boat spawn/activation invalidate it; see the field comment above).
        /// </summary>
        public static Dictionary<string, SaveableObject> FindAllBoats()
        {
            if (_cachedBoats != null)
            {
                return _cachedBoats;
            }

            // EMPTY-CACHE GUARD: an early packet during scene load (SaveLoadManager not ready / no boats
            // registered yet) must NOT cache an empty dict forever - that would silently re-enable every
            // wrong-frame fallback for the rest of the session. Only cache when we actually found boats.
            var boats = new Dictionary<string, SaveableObject>();
            var allObjects = SaveLoadManager.instance?.GetCurrentObjects();
            if (allObjects == null) return boats;

            foreach (var obj in allObjects)
            {
                if (obj != null && obj.GetComponent<BoatRefs>() != null)
                {
                    boats[obj.gameObject.name] = obj;
                }
            }

            if (boats.Count > 0)
            {
                _cachedBoats = boats;
            }

            return boats;
        }

        /// <summary>
        /// Find a boat by name.
        /// </summary>
        /// <summary>
        /// Re-measure every boat's distance to the player as a join ends. A far boat only re-checks every 10 to
        /// 20 seconds, so a hull that was out of range at the joiner's saved position can still read as out of
        /// range after the joiner has been moved onto it. The first frame after the join would then pack its
        /// items away.
        /// </summary>
        public static void RefreshHorizonsAfterJoin()
        {
            if (Plugin.IsHost || !Plugin.IsMultiplayer) return;

            try
            {
                if (Refs.observerMirror == null) return;
                foreach (var horizon in Object.FindObjectsOfType<BoatHorizon>())
                    HarmonyLib.Traverse.Create(horizon).Method("DistanceCheck").GetValue();
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[JOIN] Could not refresh boat distances: {e.Message}");
            }
        }

        public static SaveableObject FindBoatByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var boats = FindAllBoats();
            boats.TryGetValue(name, out var boat);
            return boat;
        }

        /// <summary>
        /// Resolve any PURCHASABLE object by name - boats and, since Sailwind 0.39, houses. Houses are sold
        /// through the same PurchasableBoat component but carry no BoatRefs (they are BoatHorizon +
        /// BoatLocalItems + PurchasableBoat + SaveableObject), so FindAllBoats cannot see them and every
        /// ownership path that went through it silently dropped them. Deliberately NOT cached into
        /// _cachedBoats: that dictionary feeds the whole boat sync, and a house must never enter it.
        /// </summary>
        public static SaveableObject FindPurchasableByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            var boat = FindBoatByName(name);
            if (boat != null) return boat;

            var allObjects = SaveLoadManager.instance?.GetCurrentObjects();
            if (allObjects == null) return null;

            foreach (var obj in allObjects)
            {
                if (obj != null && obj.gameObject.name == name && obj.GetComponent<PurchasableBoat>() != null)
                {
                    return obj;
                }
            }

            return null;
        }

        /// <summary>
        /// Every purchasable object that is NOT a boat - i.e. Sailwind 0.39 houses. Used to replay house
        /// ownership to a joiner, since the join snapshot is built from the BoatRefs-keyed set.
        /// </summary>
        public static List<SaveableObject> FindNonBoatPurchasables()
        {
            var result = new List<SaveableObject>();

            var allObjects = SaveLoadManager.instance?.GetCurrentObjects();
            if (allObjects == null) return result;

            foreach (var obj in allObjects)
            {
                if (obj == null) continue;
                if (obj.GetComponent<BoatRefs>() != null) continue;
                if (obj.GetComponent<PurchasableBoat>() == null) continue;
                result.Add(obj);
            }

            return result;
        }

        /// <summary>
        /// The house whose SaveableObject has this sceneIndex, or null when the index belongs to a boat,
        /// to nothing, or is one of vanilla's negative sentinels. This is how an item's
        /// SaveablePrefab.parentObject is told apart: a house index means "filed under that house".
        /// </summary>
        public static SaveableObject FindHouseBySceneIndex(int sceneIndex)
        {
            if (sceneIndex < 0) return null;

            var allObjects = SaveLoadManager.instance?.GetCurrentObjects();
            if (allObjects == null || sceneIndex >= allObjects.Length) return null;

            var obj = allObjects[sceneIndex];
            if (obj == null) return null;
            if (obj.GetComponent<BoatRefs>() != null) return null;
            if (obj.GetComponent<PurchasableBoat>() == null) return null;
            return obj;
        }

        /// <summary>
        /// The house whose trigger volume contains this world position, or null. Vanilla files an item
        /// under a house from the item's own trigger entering the house's "House" collider; a remote drop
        /// cannot rely on that event having fired here, so the drop apply asks by position instead.
        /// </summary>
        public static SaveableObject FindHouseContaining(Vector3 worldPos)
        {
            foreach (var house in FindNonBoatPurchasables())
            {
                foreach (var col in house.GetComponents<Collider>())
                {
                    if (col == null || !col.enabled || !col.isTrigger) continue;

                    var box = col as BoxCollider;
                    if (box != null)
                    {
                        // Exact for a rotated or scaled box (house 205 is scaled, five of the six are yawed).
                        Vector3 local = box.transform.InverseTransformPoint(worldPos) - box.center;
                        Vector3 half = box.size * 0.5f;
                        if (Mathf.Abs(local.x) <= half.x && Mathf.Abs(local.y) <= half.y && Mathf.Abs(local.z) <= half.z)
                            return house;
                    }
                    else if ((col.ClosestPoint(worldPos) - worldPos).sqrMagnitude < 0.0001f)
                    {
                        return house;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Get the boat the player is currently on.
        /// </summary>
        public static SaveableObject GetCurrentBoat()
        {
            if (GameState.currentBoat == null) return null;

            // GameState.currentBoat is the boatModel, parent is the actual boat
            var boatTransform = GameState.currentBoat.parent;
            if (boatTransform == null) return null;

            return boatTransform.GetComponent<SaveableObject>();
        }

        /// <summary>
        /// Get the Rigidbody for a boat.
        /// </summary>
        public static Rigidbody GetBoatRigidbody(SaveableObject boat)
        {
            return boat?.GetComponent<Rigidbody>();
        }

        /// <summary>
        /// Resolve a boat's Anchor WITHOUT a child search. Vanilla Anchor.Awake reparents the anchor
        /// OUT of the boat hierarchy (transform.parent = transform.parent.parent.parent), so
        /// boat.GetComponentInChildren&lt;Anchor&gt;() is ALWAYS null after Awake - the reason anchor
        /// set/release sync was silently dead. Resolve through the boat root's serialized references
        /// instead: BoatMooringRopes.anchor (public serialized field on the boat root, vanilla uses it
        /// in AnyRopeMoored), falling back to the registered RopeControllerAnchor's joint object (the
        /// joint sits on the anchor itself; RopeControllerAnchor.RegisterToBoat wires it at Start),
        /// then a child search as a last resort (covers pre-Awake calls during load).
        /// </summary>
        public static Anchor GetAnchor(SaveableObject boat)
        {
            if (boat == null) return null;

            var mooring = boat.GetComponent<BoatMooringRopes>();
            if (mooring != null)
            {
                if (mooring.anchor != null) return mooring.anchor;

                var anchorCtrl = mooring.GetAnchorController();
                var joint = anchorCtrl != null ? anchorCtrl.joint : null;
                if (joint != null)
                {
                    var viaJoint = joint.GetComponent<Anchor>();
                    if (viaJoint != null) return viaJoint;
                }
            }

            // Pre-Awake (anchor still parented under the boat) or unusual hierarchies.
            return boat.GetComponentInChildren<Anchor>(true);
        }

        /// <summary>
        /// Check if a boat is currently anchored.
        /// </summary>
        public static bool IsBoatAnchored(SaveableObject boat)
        {
            var anchor = GetAnchor(boat);
            if (anchor == null) return false;

            // IsSet() is the authoritative vanilla flag. (The old isKinematic read was both unreachable -
            // the child search always returned null - and wrong: ExtraFixedUpdate also sets
            // isKinematic=true while the anchor item is merely HELD.)
            return anchor.IsSet();
        }

        /// <summary>
        /// Get all RopeController components on a boat (cached until InvalidateRopeCache is called).
        /// Call InvalidateRopeCache after sail customization changes.
        ///
        /// Q1 (reef/rope index-swap fix): the RAW GetComponentsInChildren&lt;RopeController&gt;() order is NOT stable
        /// across machines. The guest rebuilds the sail hierarchy via SaveableBoatCustomization.LoadData, which
        /// re-instantiates and reparent-APPENDS sails in a DIFFERENT order than the host's original build, so the
        /// same flat index points at a DIFFERENT mast on the guest (main &lt;-&gt; mizzen reef swap). The rope sync packet
        /// carries an int index keyed to THIS array, and the join snapshot RopeLengths array is matched positionally,
        /// so a non-deterministic order corrupts BOTH. Fix: sort the array by a STABLE per-rope key (mast orderIndex
        /// + sail mast-order + rope role/side) that both host and guest compute IDENTICALLY from local scene data.
        /// Because every send/apply path resolves its index through THIS method, the deterministic order makes index
        /// i refer to the same logical rope on every client - with zero wire-format change.
        /// </summary>
        public static RopeController[] GetRopeControllers(SaveableObject boat)
        {
            if (boat == null) return new RopeController[0];

            if (_cachedRopes.TryGetValue(boat, out var ropes) && IsRopeCacheUsable(ropes))
            {
                return ropes;
            }

            var raw = boat.GetComponentsInChildren<RopeController>() ?? new RopeController[0];
            // Stable, deterministic ordering by the cross-machine rope key. OrderBy is a STABLE sort, so any
            // ropes that map to the same key (should not happen for distinct controllers, but defensive) keep
            // their original relative order rather than reshuffling non-deterministically.
            ropes = raw.Where(r => r != null).OrderBy(GetStableRopeKey, System.StringComparer.Ordinal).ToArray();
            // EMPTY-RESULT GUARD, same reasoning as FindAllBoats: an empty scan is "we looked at a bad moment",
            // never "this boat has no ropes" - every boat has at least the anchor and steering-wheel singletons.
            // Caching it would make the miss permanent (see IsRopeCacheUsable).
            if (ropes.Length > 0) _cachedRopes[boat] = ropes;
            return ropes;
        }

        /// <summary>
        /// (v0.3.0) A cached rope array is only usable while every controller in it is still ALIVE.
        ///
        /// The explicit InvalidateRopeCache calls are necessary but NOT sufficient, because invalidating only
        /// schedules a re-derive - it does not control WHEN that re-derive happens. A sail rebuild (shipyard
        /// edit) destroys the old RopeControllers and builds the new ones over the following frames, so any
        /// GetRopeControllers call that lands inside that window re-caches either the DOOMED set (old
        /// controllers, Destroy()-marked but not yet reading null) or an EMPTY scan (new hierarchy not active
        /// yet). ControlSyncManager polls at 10 Hz, so it lands there routinely. Once that bad array is cached
        /// nothing dislodges it: the invalidate already fired, and ControlSyncManager's own two rebuild
        /// triggers (rope COUNT change, array IDENTITY change) both compare against the cached array itself,
        /// so a stable-length cached array is self-confirming.
        ///
        /// Field report (Andriy, 2026-07-29 logs): after the HOST used the shipyard, its rope array went dead
        /// and stayed dead - it broadcast none of its own sail changes and answered every one of the client's
        /// with "RopeState FAILED: rope not found" - so sails desynced in BOTH directions until relaunch. The
        /// guest survived the same rebuild only because its receive path happens to re-invalidate a frame later
        /// (RestoreRopeTrim); the editor's own machine had no such second chance.
        ///
        /// Checking liveness on read makes the cache self-healing on every path at once, instead of requiring
        /// each rebuild trigger to guess the settling frame. Cost is one native alive-check per rope per call
        /// (~50 at 10 Hz), and it is self-limiting: the re-derived array is filtered non-null, so a healthy
        /// cache passes and stays cached.
        ///
        /// NOTE this deliberately does NOT try to detect DEACTIVATED ropes (SE's jib flip SetActive(false)s a
        /// RopeEffect). An inactive component is still alive, so it reads non-null here; that case stays the
        /// job of the explicit InvalidateRopeCache calls on the flip paths.
        /// </summary>
        private static bool IsRopeCacheUsable(RopeController[] ropes)
        {
            if (ropes == null || ropes.Length == 0) return false;
            for (int i = 0; i < ropes.Length; i++)
            {
                if (ropes[i] == null) return false; // destroyed by a sail rebuild - re-derive
            }
            return true;
        }

        /// <summary>
        /// Q1: derive a STABLE, machine-independent key for a RopeController so the host and a guest (which
        /// rebuilds the sail hierarchy in a different child order) agree on which logical rope an index refers to.
        /// The key is built only from data that is identical on both sides: the rope's role (concrete type), the
        /// owning mast's authored orderIndex, the sail's deterministic on-mast order (Mast.UpdateSailOrder sorts by
        /// world Y, same on both clients), and the winch side for paired angle ropes. Zero-padded numeric segments
        /// keep the ordinal string sort numerically correct. Anchor and steering-wheel ropes are singletons per
        /// boat and get fixed top/bottom keys so they always sort to a stable position regardless of hierarchy.
        /// </summary>
        public static string GetStableRopeKey(RopeController rope)
        {
            if (rope == null) return "9~null";

            // Singletons: exactly one per boat. Fixed keys so they never move relative to the sail ropes.
            if (rope is RopeControllerAnchor) return "0~anchor";
            if (rope is RopeControllerSteeringWheel) return "0~helm";

            // Resolve the owning Sail through the public link field on each angle/reef controller type.
            Sail sail = null;
            string role = "z";   // role tag within a (mast,sail) group; keeps ordering deterministic
            string side = "0";   // left/right winch disambiguation for paired controllers

            switch (rope)
            {
                case RopeControllerSailReef reef:
                    sail = reef.sail;
                    role = "1reef";
                    break;
                case RopeControllerSailAngleJib jib:
                    sail = jib.jibAngleMaster != null && jib.jibAngleMaster.sailHinge != null
                        ? jib.jibAngleMaster.sailHinge.GetComponent<Sail>() : null;
                    role = "2jib";
                    side = ((int)jib.side).ToString();
                    break;
                case RopeControllerSailAngleSquare sq:
                    sail = sq.squareAngleMaster != null && sq.squareAngleMaster.GetHinge() != null
                        ? sq.squareAngleMaster.GetHinge().GetComponent<Sail>() : null;
                    role = "3square";
                    side = ((int)sq.side).ToString();
                    break;
                case RopeControllerSailAngle ang:
                    sail = ang.sailHinge != null ? ang.sailHinge.GetComponent<Sail>() : null;
                    role = "4angle";
                    // A fore-and-aft sail has THREE base RopeControllerSailAngle ropes (mid/left/right) that share
                    // this type AND sail, so role alone would collide and let the sort swap left<->right
                    // non-deterministically (the very class of bug Q1 fixes). The base type carries no side flag,
                    // so disambiguate by which SailConnections slot holds this exact controller - identical wiring
                    // on host and guest (Mast.UpdateControllerAttachments assigns from the same SailConnections).
                    var conn = sail != null ? sail.GetComponent<SailConnections>() : null;
                    if (conn != null)
                    {
                        if (conn.angleControllerMid == ang) side = "0mid";
                        else if (conn.angleControllerLeft == ang) side = "1left";
                        else if (conn.angleControllerRight == ang) side = "2right";
                    }
                    break;
            }

            int mastOrder = 99;
            int sailOrder = 99;
            if (sail != null)
            {
                sailOrder = sail.mastOrder;
                var mast = sail.GetComponentInParent<Mast>();
                if (mast != null) mastOrder = mast.orderIndex;
            }

            // mast > sail-on-mast > role > side. All segments identical on host and guest.
            return $"1~m{mastOrder:D2}~s{sailOrder:D2}~{role}~{side}";
        }

        /// <summary>
        /// Invalidate rope cache for a specific boat.
        /// Must be called after sail customization changes (LoadData destroys old RopeControllers and creates new ones).
        /// </summary>
        public static void InvalidateRopeCache(SaveableObject boat)
        {
            if (boat != null)
            {
                _cachedRopes.Remove(boat);
            }
        }

        /// <summary>
        /// Clear all caches. Call when leaving multiplayer.
        /// </summary>
        public static void ClearCaches()
        {
            _cachedBoats = null;
            _cachedRopes.Clear();
        }

        // (v0.2.32) Tow-pin rescan: mooring state changes on FOUR host-side paths (local attach
        // patch, local detach patch, relayed-moor apply, relayed-unmoor apply), and per-rope
        // bookkeeping cannot know whether OTHER ropes still hold a tow (a boat can be towed by two
        // ropes) or whether the boat's pin is owned elsewhere (the deployed cutter's pin belongs to
        // LeopardSyncManager). Rescan the boat's ropes instead: pinned iff ANY rope is currently
        // moored to a TowingCleat; the active cutter is never unpinned here.
        // (final review) LAZY, not a static initializer: a FieldRefAccess throw in the static ctor
        // would be a TypeInitializationException that kills EVERY BoatUtility caller (FindAllBoats,
        // GetAnchor, the rope sort key - the whole mod) for the session. Lazy + try means a vanilla
        // rename degrades exactly one feature (tow pinning) with a log line.
        private static HarmonyLib.AccessTools.FieldRef<PickupableBoatMooringRope, UnityEngine.SpringJoint> _towPinSpringRef;
        private static bool _towPinSpringRefFailed;

        private static UnityEngine.SpringJoint GetMooredSpring(PickupableBoatMooringRope rope)
        {
            if (_towPinSpringRefFailed) return null;
            if (_towPinSpringRef == null)
            {
                try { _towPinSpringRef = HarmonyLib.AccessTools.FieldRefAccess<PickupableBoatMooringRope, UnityEngine.SpringJoint>("mooredToSpring"); }
                catch (System.Exception e)
                {
                    _towPinSpringRefFailed = true;
                    Plugin.Log.LogWarning("[BoatUtility] mooredToSpring did not resolve (vanilla changed?); tow stream pinning disabled. " + e.Message);
                    return null;
                }
            }
            return _towPinSpringRef(rope);
        }

        /// <summary>
        /// Host-only: re-derive whether a boat should be pinned into the always-stream set because
        /// it is under tow. Call after ANY moor/unmoor that could involve a towing cleat.
        /// </summary>
        public static void UpdateTowStreamPin(SaveableObject boat)
        {
            if (!Plugin.IsHost || boat == null) return;
            // Tows only exist with TB; the cutter's pin is owned by LeopardSyncManager. Without TB
            // HasTowingCleat is always false, so this helper could only ever UNPIN sets it does not own.
            if (!Compat.TowableBoatsCompat.IsInstalled) return;

            var mooringRopes = boat.GetComponent<BoatMooringRopes>();
            if (mooringRopes?.ropes == null) return;

            bool towed = false;
            foreach (var rope in mooringRopes.ropes)
            {
                if (rope == null || !rope.IsMoored()) continue;
                var spring = GetMooredSpring(rope);
                if (spring != null && Compat.TowableBoatsCompat.HasTowingCleat(spring.gameObject))
                {
                    towed = true;
                    break;
                }
            }

            if (towed)
            {
                BoatSyncManager.RegisterAlwaysStream(boat.gameObject.name);
            }
            else
            {
                // The deployed cutter's pin is OWNED by LeopardSyncManager (deploy/stow events);
                // a mere rope detach must not strip it.
                if (boat.gameObject.name == Compat.LeopardCompat.CutterRootName
                    && Compat.LeopardCompat.GetCutterActive()) return;
                BoatSyncManager.UnregisterAlwaysStream(boat.gameObject.name);
            }
        }
    }
}
