using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Shattered Seas (TheOriginOfAllEvil) is a set of boat mods, each its own plugin with its own asset bundle.
    /// Each one instantiates its boat prefab from the bundle under the shifting world when the world starts:
    ///
    /// - The clipper, the Veil Piercer (com.TheOriginOfAllEvil.ShatteredSeas, folder ShatteredSeasExpansion,
    ///   bundle "Veil Piercer", prefab "BOAT Shroud Large", sceneIndex 153). Moored at Fort Aestrin on two dock
    ///   moorings the mod moves there. Read at 1.3.1.
    /// - The small boat (com.TheOriginOfAllEvil.riverSloop, folder "Shattered Seas Small", bundle
    ///   "shroud small"). Two boats have shipped in this slot under the same GUID and folder, so a machine has
    ///   one of them: the Sloop (plugin 0.1.0, release bt1.1.9, prefab "BOAT Shroud Small (163)", sceneIndex 163)
    ///   or the Sh'ba (plugin 1.2.0, release sb0.2.1, prefab "BOAT Shroud Small (160)", sceneIndex 160). The
    ///   plugin version says which. Read at sb0.2.1 and bt1.1.9.
    ///
    /// The prefabs were dumped from the release bundles (2026-11-28). All three are built from stock components
    /// only: SaveableObject, PurchasableBoat, BoatRefs, BoatMooringRopes, masts, rope winches, anchor, BoatDamage,
    /// bilge, rudder, steering wheel or tiller, and on the clipper BoatCustomColors. No component of the mod's
    /// own is on any of them. So everything about the boats goes through co-op's ordinary boat sync, which finds
    /// boats by their SaveableObject. Two details that sync already handles: the Sloop's prefab has no
    /// BoatRefs.walkCol (co-op falls back to the embark collider's walk collider, as for the stock junk boat),
    /// and the Sh'ba has twenty trapdoors, which the generic trapdoor sync keys per boat. The Sh'ba's
    /// DoorColToggler only follows each door's own active state on the machine it runs on.
    ///
    /// A boat has to exist on every machine for co-op to sync it, so each plugin has a join gate segment with its
    /// version, and /noBoat when its bundle file is missing (the plugin then loads without its boat). A machine
    /// with neither plugin adds no segment. The first time a boat is seen in a session its parts are written to
    /// the log.
    /// </summary>
    public abstract class ShatteredSeasBoatCompat : CompatModule
    {
        /// <summary>Folder under BepInEx/plugins the plugin loads its bundle from.</summary>
        protected abstract string BundleFolder { get; }
        /// <summary>The bundle file the plugin loads.</summary>
        protected abstract string BundleFile { get; }
        /// <summary>Start of the boat's GameObject name.</summary>
        protected abstract string BoatPrefix { get; }
        /// <summary>The boat as players know it, for the log.</summary>
        protected abstract string BoatName { get; }

        private bool _bundlePresent;
        private bool _described;
        private float _nextLook;
        private int _looks;

        public override string Segment => SegmentKey + "=" + Version + (_bundlePresent ? "" : "/noBoat");

        protected override bool Resolve()
        {
            try
            {
                // The path the plugin itself loads from.
                _bundlePresent = File.Exists(Path.Combine(Path.Combine(BepInEx.Paths.PluginPath, BundleFolder), BundleFile));
            }
            catch { _bundlePresent = false; }
            if (!_bundlePresent)
                Plugin.Log.LogWarning($"{Tag} Its boat file was not found where the mod looks for it, so this machine has no {BoatName}.");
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
                    if (so != null && so.name.StartsWith(BoatPrefix, StringComparison.Ordinal)) { boat = so; break; }
                if (boat == null) return;
                _described = true;
                var refs = boat.GetComponent<BoatRefs>();
                var ropes = boat.GetComponent<BoatMooringRopes>();
                var purchasable = boat.GetComponent<PurchasableBoat>();
                int masts = refs != null && refs.masts != null ? refs.masts.Length : -1;
                Plugin.Log.LogInfo($"{Tag} {BoatName} found: name '{boat.name}', sceneIndex {boat.sceneIndex}, " +
                    $"BoatRefs {(refs != null)}, mast slots {masts}, mooring ropes {(ropes != null && ropes.ropes != null ? ropes.ropes.Length : -1)}, " +
                    $"purchasable {(purchasable != null)}, damage {(boat.GetComponent<BoatDamage>() != null)}, " +
                    $"walk collider {(refs != null && refs.walkCol != null ? refs.walkCol.name : "none")}, " +
                    $"components on root {boat.GetComponents<Component>().Length}.");
            }
            catch (Exception e)
            {
                _described = true;
                Plugin.Log.LogWarning($"{Tag} Could not describe the {BoatName}: {e.Message}");
            }
        }

        public override void Reset()
        {
            _described = false;
            _looks = 0;
        }
    }

    /// <summary>The clipper. See <see cref="ShatteredSeasBoatCompat"/>.</summary>
    public sealed class ShatteredSeasCompat : ShatteredSeasBoatCompat
    {
        public override byte Id => 10;
        public override string Name => "Shattered Seas";
        public override string Guid => "com.TheOriginOfAllEvil.ShatteredSeas";
        protected override string Summary => "Both ends need the Veil Piercer for it to be shared.";
        public override string SegmentKey => "SSE";
        protected override string BundleFolder => "ShatteredSeasExpansion";
        protected override string BundleFile => "Veil Piercer";
        protected override string BoatPrefix => "BOAT Shroud Large";
        protected override string BoatName => "Veil Piercer";
    }

    /// <summary>The small boat, the Sloop or the Sh'ba. See <see cref="ShatteredSeasBoatCompat"/>.</summary>
    public sealed class ShatteredSeasSmallCompat : ShatteredSeasBoatCompat
    {
        public override byte Id => 14;
        public override string Name => "Shattered Seas Small";
        public override string Guid => "com.TheOriginOfAllEvil.riverSloop";
        protected override string Summary => "Both ends need the same Shattered Seas small boat for it to be shared.";
        public override string SegmentKey => "SSS";
        protected override string BundleFolder => "Shattered Seas Small";
        protected override string BundleFile => "shroud small";
        protected override string BoatPrefix => "BOAT Shroud Small";
        // 0.1.x is the Sloop; the Sh'ba took over the slot from 1.0.
        protected override string BoatName => Version.StartsWith("0.", StringComparison.Ordinal) ? "Sloop" : "Sh'ba";
    }
}
