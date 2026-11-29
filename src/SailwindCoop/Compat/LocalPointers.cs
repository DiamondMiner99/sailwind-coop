using System;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// (v0.7.0) Every GoPointer this machine's player has. The game ships three: the mouse crosshair and two
    /// touch controller pointers left over from its own VR build. On a monitor only the crosshair is active, so
    /// FindObjectOfType&lt;GoPointer&gt;() used to be a safe way to ask for "the" pointer. A VR mod (HelmVR)
    /// switches the crosshair off and drives the two touch pointers, so that call returns one hand at random
    /// and every "is this in my hand" test built on it is wrong half the time.
    ///
    /// Marker is the pointer written to ShipItem.held on an item a crewmate carries, to make the game treat
    /// it as held. It is always the mouse crosshair, active or not: HelmVR treats anything held by a touch
    /// pointer as being in the local player's hand.
    /// </summary>
    public static class LocalPointers
    {
        private static GoPointer[] _all = new GoPointer[0];
        private static float _lastSearch;
        private static bool _searched;

        private static GoPointer[] All()
        {
            // The pointers are part of the scene and all three exist from the start, so a full list is good
            // until one of them is destroyed. The search walks every loaded object: an empty or broken list is
            // retried every two seconds, a good one is only looked at again twice a minute.
            float now = Time.unscaledTime;
            bool broken = _all.Length == 0;
            if (!broken)
                foreach (var p in _all)
                    if (p == null) { broken = true; break; }
            if (_searched && now - _lastSearch < (broken ? 2f : 30f)) return _all;
            _searched = true;
            _lastSearch = now;
            try
            {
                var found = Resources.FindObjectsOfTypeAll<GoPointer>();
                int n = 0;
                foreach (var p in found)
                    if (p != null && p.gameObject.scene.IsValid()) n++;
                var kept = new GoPointer[n];
                n = 0;
                foreach (var p in found)
                    if (p != null && p.gameObject.scene.IsValid()) kept[n++] = p;
                _all = kept;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[POINTER] Could not list the player's pointers: " + e.Message);
            }
            return _all;
        }

        /// <summary>The pointer holding this item, or null.</summary>
        public static GoPointer HolderOf(PickupableItem item)
        {
            if (item == null) return null;
            foreach (var p in All())
                if (p != null && ReferenceEquals(p.GetHeldItem(), item)) return p;
            return null;
        }

        public static bool Holds(PickupableItem item) => HolderOf(item) != null;

        /// <summary>What the player holds. With two hands (VR) and something in each, the first one found.</summary>
        public static PickupableItem HeldItem()
        {
            foreach (var p in All())
            {
                if (p == null) continue;
                var held = p.GetHeldItem();
                if (held != null) return held;
            }
            return null;
        }

        /// <summary>A pointer other than <paramref name="except"/> that holds something, or null.</summary>
        public static GoPointer OtherHolding(GoPointer except)
        {
            foreach (var p in All())
                if (p != null && p != except && p.GetHeldItem() != null) return p;
            return null;
        }

        /// <summary>The pointer to stand in as the holder of an item a crewmate carries.</summary>
        public static GoPointer Marker
        {
            get
            {
                GoPointer first = null;
                foreach (var p in All())
                {
                    if (p == null) continue;
                    if (p.type == GoPointer.PointerType.crosshairMouse) return p;
                    if (first == null) first = p;
                }
                return first;
            }
        }

        /// <summary>An active pointer with an empty hand, for putting an item into the player's hand. The mouse
        /// crosshair when it is active, otherwise the right hand before the left.</summary>
        public static GoPointer Free()
        {
            GoPointer best = null;
            int bestRank = int.MaxValue;
            foreach (var p in All())
            {
                if (p == null || !p.isActiveAndEnabled || p.GetHeldItem() != null) continue;
                int rank = p.type == GoPointer.PointerType.crosshairMouse ? 0
                         : p.type == GoPointer.PointerType.rightTouch ? 1 : 2;
                if (rank < bestRank) { best = p; bestRank = rank; }
            }
            return best;
        }
    }

    /// <summary>
    /// (v0.7.0) A grab of a wheel or winch that did not go through the game's own click. Co-op reads the
    /// game's click fields (stickyClickedBy, isClicked, the rotate handle) to know that this machine's player
    /// has hold of a control. A mod that works a control its own way (HelmVR's hand grabs) sets none of them,
    /// so its compat module answers here instead.
    /// </summary>
    public static class ExternalGrabs
    {
        public static Func<GoPointerButton, bool> IsGrabbed;
        /// <summary>Degrees to add to the wheel's currentInput since the last call. Reading it takes it.</summary>
        public static Func<GPButtonSteeringWheel, float> TakeWheelDelta;

        public static bool Grabbed(GoPointerButton control)
        {
            var f = IsGrabbed;
            if (f == null || control == null) return false;
            try { return f(control); } catch { return false; }
        }

        public static float WheelDelta(GPButtonSteeringWheel wheel)
        {
            var f = TakeWheelDelta;
            if (f == null || wheel == null) return 0f;
            try
            {
                float d = f(wheel);
                return float.IsNaN(d) || float.IsInfinity(d) ? 0f : d;
            }
            catch { return 0f; }
        }
    }
}
