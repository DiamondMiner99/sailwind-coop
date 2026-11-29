using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Better Fishing (bryon82, com.raddude.betterfishing) adds sealing nails, empty crates and lures, takes whole
    /// fish out of the shops, lets a crate of preserved fish be sealed into a goods crate with a hammer, and makes
    /// a hooked fish pull.
    ///
    /// Crate sealing. The mod destroys the fish and the crate with Object.Destroy and makes the sealed crate a
    /// frame later, none of it through calls co-op watches, so for the rest of the crew the old crate stayed full
    /// and the new one never appeared. The sealing machine now tells the crew: each fish and the old crate
    /// destroyed, the nails used, the new crate spawned.
    ///
    /// Fish movement. Its FishMovement component pushes the bobber with random forces on every machine that has
    /// the rod loaded. Only the rod's holder runs the fish; everyone else gets the bobber from the fishing
    /// stream, so the component is skipped for a rod someone else holds.
    ///
    /// Catch choice, hook loss, line break and tension are patches on the base game's own rod code, which co-op
    /// already runs only for the holder. Prices take effect where the sale runs. The shop changes are scene edits
    /// each machine makes for itself, so both ends need the mod: join gate segment BF=version. Its new items are
    /// covered by the item list segment. Read at 1.7.0.
    /// </summary>
    public sealed class BetterFishingCompat : CompatModule
    {
        public override byte Id => 9;
        public override string Name => "Better Fishing";
        public override string Guid => "com.raddude.betterfishing";
        protected override string Summary => "A sealed crate is sealed for the whole crew, and a hooked fish is run by the rod's holder only.";
        public override string SegmentKey => "BF";
        public override string Segment => "BF=" + Version;

        private static BetterFishingCompat _self;

        private MethodInfo _seal, _movementUpdate;
        private FieldInfo _nails;
        private PropertyInfo _movementFish;
        private static readonly AccessTools.FieldRef<FishingRodFish, ShipItemFishingRod> RodOf =
            AccessTools.FieldRefAccess<FishingRodFish, ShipItemFishingRod>("rod");

        // A sealed crate appears a frame after the seal, where the old one stood.
        private struct Expected { public Vector3 Position; public Transform Parent; public float Until; public int OldId; }
        private readonly List<Expected> _expected = new List<Expected>();

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var hammer = ModAssembly.GetType("BetterFishing.HammerCrateSealer");
            var movement = ModAssembly.GetType("BetterFishing.FishMovement");
            if (hammer == null) return false;
            _seal = hammer.GetMethod("SealCrate", Any, null, new[] { typeof(ShipItemCrate) }, null);
            _nails = hammer.GetField("closestNailsInRange", Any);
            if (movement != null)
            {
                _movementUpdate = movement.GetMethod("Update", Any, null, Type.EmptyTypes, null);
                _movementFish = movement.GetProperty("Fish", Any);
            }
            return _seal != null && _nails != null;
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(_seal,
                prefix: new HarmonyMethod(typeof(BetterFishingCompat), nameof(SealPrefix)),
                postfix: new HarmonyMethod(typeof(BetterFishingCompat), nameof(SealPostfix)));
            if (_movementUpdate != null && _movementFish != null)
                harmony.Patch(_movementUpdate, prefix: new HarmonyMethod(typeof(BetterFishingCompat), nameof(MovementPrefix)));
            else Plugin.Log.LogWarning($"{Tag} The fish movement code did not resolve; a hooked fish may tug the bobber on every machine.");
        }

        // === Fish movement ===

        private static bool MovementPrefix(Component __instance)
        {
            var self = _self;
            if (self == null || !self.Enabled || !Plugin.IsMultiplayer) return true;
            try
            {
                var fish = self._movementFish.GetValue(__instance, null) as FishingRodFish;
                var rod = fish != null ? RodOf(fish) : null;
                var saveable = rod != null ? rod.GetComponent<SaveablePrefab>() : null;
                var fishing = FishingSyncManager.Instance;
                if (saveable == null || fishing == null) return true;
                return fishing.GetRodOwner(saveable.instanceId) == 0 || fishing.IsLocalPlayerOwner(saveable.instanceId);
            }
            catch { return true; }
        }

        // === Crate sealing ===

        private sealed class Sealing
        {
            public int CrateId;
            public List<int> Contents = new List<int>();
            public ShipItem Nails;
            public Vector3 Position;
            public Transform Parent;
        }

        private static void SealPrefix(Component __instance, ShipItemCrate crate, out Sealing __state)
        {
            __state = null;
            var self = _self;
            if (self == null || !self.InSession || crate == null) return;
            if (ItemSyncManager.Instance == null || ItemSyncManager.Instance.IsApplyingRemoteState) return;
            try
            {
                var s = new Sealing { Position = crate.transform.position, Parent = crate.transform.parent };
                var saveable = crate.GetComponent<SaveablePrefab>();
                s.CrateId = saveable != null ? saveable.instanceId : 0;
                var inventory = crate.GetComponent<CrateInventory>();
                if (inventory != null && inventory.containedItems != null)
                    foreach (var item in inventory.containedItems)
                    {
                        var sp = item != null ? item.GetComponent<SaveablePrefab>() : null;
                        if (sp != null && sp.instanceId > 0) s.Contents.Add(sp.instanceId);
                    }
                s.Nails = self._nails.GetValue(__instance) as ShipItem;
                __state = s;
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not read a crate before sealing: {e.Message}"); }
        }

        private static void SealPostfix(Sealing __state)
        {
            var self = _self;
            var items = ItemSyncManager.Instance;
            if (self == null || __state == null || items == null) return;
            try
            {
                foreach (int id in __state.Contents) items.OnLocalItemDestroyed(id);
                if (__state.CrateId > 0) items.OnLocalItemDestroyed(__state.CrateId);
                if (__state.Nails != null) items.OnLocalItemAmountChanged(__state.Nails);
                self._expected.Add(new Expected
                {
                    // Kept in the parent's frame: on a boat under way the world position is stale a frame later.
                    Position = __state.Parent != null ? __state.Parent.InverseTransformPoint(__state.Position) : __state.Position,
                    Parent = __state.Parent, Until = Time.unscaledTime + 3f, OldId = __state.CrateId,
                });
                self.Verbose("SEND", $"crate {__state.CrateId} sealed with {__state.Contents.Count} item(s)");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not tell the crew about a sealed crate: {e.Message}"); }
        }

        public override void Tick()
        {
            if (_expected.Count == 0) return;
            if (!InSession) { _expected.Clear(); return; }
            float now = Time.unscaledTime;
            for (int i = _expected.Count - 1; i >= 0; i--)
            {
                var e = _expected[i];
                ShipItem found = null;
                foreach (var crate in UnityEngine.Object.FindObjectsOfType<ShipItemCrate>())
                {
                    if (crate == null || !crate.sold || crate.transform.parent != e.Parent) continue;
                    Vector3 at = e.Parent != null ? crate.transform.localPosition : crate.transform.position;
                    if ((at - e.Position).sqrMagnitude > 0.04f) continue;
                    var sp = crate.GetComponent<SaveablePrefab>();
                    if (sp == null || sp.instanceId <= 0 || sp.instanceId == e.OldId) continue;
                    found = crate;
                    break;
                }
                if (found != null)
                {
                    ItemSyncManager.Instance?.OnLocalItemSpawned(found);
                    Verbose("SEND", $"sealed crate {found.name} announced");
                    _expected.RemoveAt(i);
                }
                else if (now > e.Until)
                {
                    Plugin.Log.LogWarning($"{Tag} The sealed crate did not appear where the old one stood; the crew was not told about it.");
                    _expected.RemoveAt(i);
                }
            }
        }

        public override void Reset()
        {
            _expected.Clear();
        }
    }
}
