using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Shattered Seas Expansion (TheOriginOfAllEvil, com.TheOriginOfAllEvil.ShatteredSeas) adds one boat, the Veil
    /// Piercer clipper ("BOAT Shroud Large"), instantiated from an asset bundle under the shifting world when the
    /// world starts, moored at Fort Aestrin on two dock moorings the mod moves there.
    ///
    /// A boat has to exist on every machine for co-op to sync it, so both ends need the mod and its bundle: join
    /// gate segment SSE=version, with /noBoat when the bundle file is missing (the mod then loads without its
    /// boat). Everything else about the boat goes through co-op's ordinary boat sync, which finds boats by their
    /// SaveableObject and does not care where a boat came from.
    ///
    /// Not verified: the boat's prefab lives in the bundle, which was not available when this was written, so
    /// whether it has anything the ordinary boat sync does not cover is unknown. The first time the boat is seen
    /// in a session its parts are written to the log, so a report from a crew that runs it says what it is made
    /// of. Read at 0.1.3.
    /// </summary>
    public sealed class ShatteredSeasCompat : CompatModule
    {
        public override byte Id => 10;
        public override string Name => "Shattered Seas";
        public override string Guid => "com.TheOriginOfAllEvil.ShatteredSeas";
        protected override string Summary => "Both ends need the Veil Piercer for it to be shared.";
        public override string SegmentKey => "SSE";

        private bool _bundlePresent;
        private bool _described;
        private float _nextLook;
        private int _looks;

        public override string Segment => "SSE=" + Version + (_bundlePresent ? "" : "/noBoat");

        protected override bool Resolve()
        {
            try
            {
                // The path the mod itself loads from.
                _bundlePresent = File.Exists(Path.Combine(Path.Combine(BepInEx.Paths.PluginPath, "ShatteredSeasExpansion"), "Veil Piercer"));
            }
            catch { _bundlePresent = false; }
            if (!_bundlePresent)
                Plugin.Log.LogWarning($"{Tag} Its boat file was not found where the mod looks for it, so this machine has no Veil Piercer.");
            return true;
        }

        public override void Tick()
        {
            if (_described || !InSession || !GameState.playing) return;
            float now = Time.unscaledTime;
            if (now < _nextLook) return;
            _nextLook = now + 10f;
            // The search walks every saveable object. A world without the boat gets a few tries, not one every
            // ten seconds for the whole session.
            if (++_looks > 6) { _described = true; return; }
            try
            {
                SaveableObject boat = null;
                foreach (var so in UnityEngine.Object.FindObjectsOfType<SaveableObject>())
                    if (so != null && so.name.StartsWith("BOAT Shroud Large", StringComparison.Ordinal)) { boat = so; break; }
                if (boat == null) return;
                _described = true;
                var refs = boat.GetComponent<BoatRefs>();
                var ropes = boat.GetComponent<BoatMooringRopes>();
                var purchasable = boat.GetComponent<PurchasableBoat>();
                int masts = refs != null && refs.masts != null ? refs.masts.Length : -1;
                Plugin.Log.LogInfo($"{Tag} Veil Piercer found: name '{boat.name}', sceneIndex {boat.sceneIndex}, " +
                    $"BoatRefs {(refs != null)}, mast slots {masts}, mooring ropes {(ropes != null && ropes.ropes != null ? ropes.ropes.Length : -1)}, " +
                    $"purchasable {(purchasable != null)}, damage {(boat.GetComponent<BoatDamage>() != null)}, " +
                    $"walk collider {(refs != null && refs.walkCol != null ? refs.walkCol.name : "none")}, " +
                    $"components on root {boat.GetComponents<Component>().Length}.");
            }
            catch (Exception e)
            {
                _described = true;
                Plugin.Log.LogWarning($"{Tag} Could not describe the Veil Piercer: {e.Message}");
            }
        }

        public override void Reset()
        {
            _described = false;
            _looks = 0;
        }
    }
}
