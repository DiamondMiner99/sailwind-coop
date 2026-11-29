using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// HelmVR (Skeptic043, com.skeptic043.sailwind.helmvr) plays the game in a headset on top of UUVR. It
    /// switches the mouse crosshair pointer off and drives the game's two touch controller pointers itself,
    /// calling the stock PickUpItem and DropItem on them, so items picked up and dropped by a VR player reach
    /// the crew through the patches co-op already has. Three things did not line up:
    ///
    /// Pointers. Co-op asked for "the" pointer in several places. Those now go through LocalPointers, which
    /// knows all three. That part is in co-op itself and does not need this module.
    ///
    /// Wheel, winches and pump. HelmVR grabs them with a hand and never sets the game's click fields, which
    /// is how co-op knows the local player has hold of a control. This module answers ExternalGrabs from
    /// HelmVR's own grab table, so a winch a VR player works sends its rope, a wheel a VR host holds is not
    /// taken by a guest, and a VR guest's steering goes to the host the way a keyboard guest's does. For
    /// that last one HelmVR's own wheel patch is stood down on a guest and co-op's guest path takes the hand
    /// movement instead. The pump needs nothing: co-op reads the pump's input, which HelmVR sets.
    ///
    /// Two hands. The crew's picture of a player has one held item: one slot in the position stream, one
    /// arm pose, and a sweep that drops anything else that player is recorded as carrying. So in a session a
    /// VR player carries one item at a time, and a grab with the second hand while the first is full is
    /// refused. Passing an item from hand to hand still works, since HelmVR drops before it picks up.
    ///
    /// No join gate segment: VR is one player's way of playing and changes nothing the crew has to match.
    ///
    /// Not covered: co-op's own panels (friends, messages, join progress) are drawn on the screen, which in a
    /// headset means the desktop window and not the view. Read at 0.10.4, checked against 0.11.0.
    /// </summary>
    public sealed class HelmVRCompat : CompatModule
    {
        public override byte Id => 13;
        public override string Name => "HelmVR";
        public override string Guid => "com.skeptic043.sailwind.helmvr";
        protected override string Summary => "A VR player's wheel, winches and held item are shared with the crew. One held item at a time in a session.";

        private static HelmVRCompat _self;

        private IDictionary _sessions;          // GoPointerButton -> RotaryGrabSession
        private MethodInfo _consumeWheelDelta;  // static float ConsumeWheelDeltaDeg(RotaryGrabSession)
        private MethodInfo _wheelPrefix;        // HelmVR's own prefix on GPButtonSteeringWheel.ExtraLateUpdate
        private float _nextRefusalLog;

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var controller = ModAssembly.GetType("HelmVR.VrRotaryController");
            var patches = ModAssembly.GetType("HelmVR.VrRotaryPatches");
            if (controller != null)
            {
                _sessions = controller.GetField("ActiveByControl", Any)?.GetValue(null) as IDictionary;
                _consumeWheelDelta = controller.GetMethod("ConsumeWheelDeltaDeg", Any);
            }
            if (patches != null) _wheelPrefix = patches.GetMethod("WheelExtraLateUpdatePrefix", Any);

            if (_sessions != null)
            {
                ExternalGrabs.IsGrabbed = IsGrabbed;
                // Only when HelmVR's own wheel patch can be stood down: otherwise both would turn the wheel.
                if (_consumeWheelDelta != null && _wheelPrefix != null) ExternalGrabs.TakeWheelDelta = TakeWheelDelta;
                else Plugin.Log.LogWarning($"{Tag} Its wheel code did not resolve; a VR guest's steering will not reach the host.");
            }
            else Plugin.Log.LogWarning($"{Tag} Its grab table did not resolve; a VR player's wheel and winches will not be shared.");

            // The one-item rule does not depend on any of the above.
            return true;
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GoPointer), nameof(GoPointer.PickUpItem)),
                prefix: new HarmonyMethod(typeof(HelmVRCompat), nameof(PickUpPrefix)) { priority = Priority.First });
            if (ExternalGrabs.TakeWheelDelta != null)
                harmony.Patch(_wheelPrefix, prefix: new HarmonyMethod(typeof(HelmVRCompat), nameof(StandDownWheelPrefix)));
        }

        private bool IsGrabbed(GoPointerButton control)
        {
            return Enabled && _sessions.Contains(control);
        }

        private float TakeWheelDelta(GPButtonSteeringWheel wheel)
        {
            if (!Enabled) return 0f;
            var session = _sessions[wheel];
            if (session == null) return 0f;
            return (float)_consumeWheelDelta.Invoke(null, new[] { session });
        }

        /// <summary>
        /// On a guest in a session HelmVR's wheel patch does nothing and lets the next one run: co-op's guest
        /// wheel patch takes the hand movement, predicts locally and sends it to the host. Whichever of the
        /// two Harmony runs first, the result is the same.
        /// </summary>
        private static bool StandDownWheelPrefix(ref bool __result)
        {
            var self = _self;
            if (self == null || !self.Enabled || !Plugin.IsMultiplayer || Plugin.IsHost) return true;
            __result = true;
            return false;
        }

        /// <summary>One held item per player in a session. See the class comment.</summary>
        private static bool PickUpPrefix(GoPointer __instance, PickupableItem item)
        {
            var self = _self;
            if (self == null || !self.InSession || __instance == null || item == null) return true;
            try
            {
                if (__instance.type == GoPointer.PointerType.crosshairMouse) return true;
                var items = Sync.ItemSyncManager.Instance;
                if (items != null && items.IsApplyingRemoteState) return true;
                var other = LocalPointers.OtherHolding(__instance);
                if (other == null || ReferenceEquals(other.GetHeldItem(), item)) return true;
                if (Time.unscaledTime >= self._nextRefusalLog)
                {
                    self._nextRefusalLog = Time.unscaledTime + 30f;
                    Plugin.Log.LogInfo($"{self.Tag} A second-hand grab was refused: in a session a player carries one item at a time.");
                }
                return false;
            }
            catch { return true; }
        }
    }
}
