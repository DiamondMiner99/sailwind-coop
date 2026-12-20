using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using SailwindCoop.Debug;
using SailwindCoop.Sync;

namespace SailwindCoop.Patches
{
    /// <summary>
    /// Harmony patches for boat control synchronization.
    /// Patches base class GoPointerButton.OnActivate/OnUnactivate since derived classes don't override.
    /// Active controls are polled by ControlSyncManager at 10Hz.
    /// </summary>
    public static class ControlPatches
    {
        // Track currently active (being interacted with) controls
        public static readonly HashSet<GPButtonRopeWinch> ActiveRopeWinches = new HashSet<GPButtonRopeWinch>();
        public static readonly HashSet<GPButtonSteeringWheel> ActiveSteeringWheels = new HashSet<GPButtonSteeringWheel>();

        // Cache boat references to avoid GetComponentInParent calls during polling
        public static readonly Dictionary<GPButtonRopeWinch, SaveableObject> RopeWinchBoats =
            new Dictionary<GPButtonRopeWinch, SaveableObject>();
        public static readonly Dictionary<GPButtonSteeringWheel, SaveableObject> SteeringWheelBoats =
            new Dictionary<GPButtonSteeringWheel, SaveableObject>();

        /// <summary>
        /// Clear all tracked controls. Call when leaving multiplayer.
        /// </summary>
        public static void ClearTrackedControls()
        {
            ActiveRopeWinches.Clear();
            ActiveSteeringWheels.Clear();
            RopeWinchBoats.Clear();
            SteeringWheelBoats.Clear();
            ActiveBoatPush.Clear();
            ActiveSailPush.Clear();
            ActiveDockPush.Clear();
            // Also wipe the per-instance lean-in start distances. ClearTrackedControls is the canonical
            // full-reset hook (last-peer-leave); without this the dicts retain Unity-destroyed push-col keys
            // across scene reloads, accumulating one stale entry per push-col per rejoined co-op session.
            BoatPushStartDist.Clear();
            DockPushStartDist.Clear();
            _anchorLastHeldTime.Clear();
        }

        // === BOAT PUSH / SAIL PUSH (guest -> host input) ===
        // The shared boat is host-authoritative, so a GUEST's local AddForce is just streamed back to the
        // host's state ("pushes on his end, drifts right back"). PushSyncManager already has the full
        // send/apply path; it was simply never triggered - the old patches targeted OnActivate, which these
        // buttons don't override. They DO override ExtraFixedUpdate (where the force is applied). We use a
        // void prefix so the guest's ORIGINAL still runs (it manages the push collider's enable/disable), and
        // on click edges we forward the push to the host as INPUT; the host applies it to the authoritative
        // boat and the motion streams back to everyone.
        static readonly HashSet<GPButtonBoatPushCol> ActiveBoatPush = new HashSet<GPButtonBoatPushCol>();
        static readonly HashSet<GPButtonSailPusher> ActiveSailPush = new HashSet<GPButtonSailPusher>();
        // On-deck dock push. DockPushCol.ExtraFixedUpdate is a SEPARATE vanilla push collider; without its
        // own patch an on-deck push isn't relayed and BoatSyncManager nudges the boat back. Mirrors
        // BoatPushGuestPatch with a DOCK push type.
        static readonly HashSet<DockPushCol> ActiveDockPush = new HashSet<DockPushCol>();
        // Per-instance lean-in start distance for the boat-push gate (mirrors vanilla pushStartDistance).
        static readonly Dictionary<GPButtonBoatPushCol, float> BoatPushStartDist = new Dictionary<GPButtonBoatPushCol, float>();
        // Same lean-in gate for the dock push (vanilla DockPushCol also has a pushStartDistance + 0.25m gate).
        static readonly Dictionary<DockPushCol, float> DockPushStartDist = new Dictionary<DockPushCol, float>();
        static readonly AccessTools.FieldRef<GoPointerButton, bool> PushIsClickedRef =
            AccessTools.FieldRefAccess<GoPointerButton, bool>("isClicked");
        static readonly AccessTools.FieldRef<GoPointerButton, GoPointerMovement> PushIsClickedByRef =
            AccessTools.FieldRefAccess<GoPointerButton, GoPointerMovement>("isClickedBy");
        static readonly AccessTools.FieldRef<GPButtonBoatPushCol, float> BoatPushForceMultRef =
            AccessTools.FieldRefAccess<GPButtonBoatPushCol, float>("pushForceMult");
        static readonly AccessTools.FieldRef<GPButtonSailPusher, float> SailPushForceMultRef =
            AccessTools.FieldRefAccess<GPButtonSailPusher, float>("pushForceMult");
        // DockPushCol.pushForceMult is a private (non-serialized) constant (~ -0.55f); read it reflectively so
        // the host applies the matching force without an extra packet field.
        static readonly AccessTools.FieldRef<DockPushCol, float> DockPushForceMultRef =
            AccessTools.FieldRefAccess<DockPushCol, float>("pushForceMult");

        [HarmonyPatch(typeof(GPButtonBoatPushCol), "ExtraFixedUpdate")]
        public static class BoatPushGuestPatch
        {
            [HarmonyPrefix]
            public static void Prefix(GPButtonBoatPushCol __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return; // host runs vanilla push physics
                bool clicked = PushIsClickedRef(__instance);
                var clickedBy = PushIsClickedByRef(__instance);
                // Losing control (faint/sleep) does NOT produce a click-release edge, so an active
                // push would stay active and the host keeps driving the boat while the guest is out.
                // Treat "control disabled" as not-clicked: this fires the stop edge (sends PushStop) and
                // prevents the start branch from re-arming until control returns.
                // Also include PlayerSwimming.swimming - vanilla GPButtonBoatPushCol.ExtraFixedUpdate zeroes
                // the push force (num2=0) while swimming, so a guest that falls into the water mid-push must
                // stop forwarding force or the host keeps shoving the boat. (Boat push ONLY - the vanilla sail
                // pusher has no swimming gate, so SailPushGuestPatch must NOT add this.)
                bool controlDisabled = SailwindCoop.Patches.SurvivalPatches.PlayerNeedsPassOutPatch.SuppressDecay
                    || GameState.sleeping || GameState.inBed || PlayerSwimming.swimming
                    || (Refs.charController != null && !Refs.charController.enabled);
                clicked = clicked && !controlDisabled;

                // Mirror vanilla GPButtonBoatPushCol's lean-in distance gate. Vanilla applies force ONLY
                // while the pointer stays within pushStartDistance + 0.25m (you must keep leaning toward it);
                // backing away stops the push WITHOUT releasing the click. Forwarding only the click edge
                // would keep the host pushing after the guest leans back. Treat "out of lean range" as a stop edge
                // (and re-arm on return). Boat push ONLY - the sail pusher has no distance gate in vanilla.
                bool withinRange = true;
                if (clicked && clickedBy != null)
                {
                    float dist = Vector3.Distance(clickedBy.transform.position, __instance.transform.position);
                    if (!BoatPushStartDist.TryGetValue(__instance, out float start))
                    {
                        start = dist;
                        BoatPushStartDist[__instance] = start;
                    }
                    withinRange = dist <= start + 0.25f;
                }
                else
                {
                    BoatPushStartDist.Remove(__instance); // released/control-lost -> reset (vanilla: pushStartDistance = -1)
                }
                clicked = clicked && clickedBy != null && withinRange;

                bool wasActive = ActiveBoatPush.Contains(__instance);
                if (clicked && !wasActive)
                {
                    ActiveBoatPush.Add(__instance);
                    var boat = __instance.GetComponentInParent<SaveableObject>();
                    // forceMult = pushForceMult only; the host multiplies by the boat mass itself.
                    PushSyncManager.Instance?.OnLocalPushStart(PushSyncManager.PushTypeBoat, boat != null ? boat.gameObject.name : "",
                        BoatPushForceMultRef(__instance), clickedBy);
                }
                else if (!clicked && wasActive)
                {
                    if (controlDisabled) VerboseLogger.ControlLocal($"Push STOP forced by control-disabled (sleep/faint/bed/charController), not voluntary release");
                    ActiveBoatPush.Remove(__instance);
                    PushSyncManager.Instance?.OnLocalPushStop();
                }
            }
        }

        // On-deck dock push relay. DockPushCol applies force to the boat the guest is STANDING ON
        // (vanilla targets GameState.currentBoat.parent's rigidbody), with pushForceMult ~ -0.55, NO up-lift and
        // NO point offset. Mirror BoatPushGuestPatch: void prefix so vanilla still runs (it manages the col's
        // gameObject.layer), and on click edges forward the push to the host as a DOCK push type. The host
        // applies the matching force in PushSyncManager.FixedUpdate and the motion streams back to everyone.
        [HarmonyPatch(typeof(DockPushCol), "ExtraFixedUpdate")]
        public static class DockPushGuestPatch
        {
            [HarmonyPrefix]
            public static void Prefix(DockPushCol __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return; // host runs vanilla dock-push physics
                bool clicked = PushIsClickedRef(__instance);
                var clickedBy = PushIsClickedByRef(__instance);

                // Vanilla DockPushCol only applies force while GameState.currentBoat != null (on-deck push). If
                // the guest steps off the boat the push must stop. Treat off-boat as not-clicked.
                bool onBoat = GameState.currentBoat != null;

                // Mirror BoatPushGuestPatch: losing control (faint/sleep/in-bed/charController-off) does
                // NOT produce a click-release edge, so force the stop edge so the host stops shoving the boat.
                // No swimming gate here (dock push is on-deck; vanilla DockPushCol has no swimming term).
                bool controlDisabled = SailwindCoop.Patches.SurvivalPatches.PlayerNeedsPassOutPatch.SuppressDecay
                    || GameState.sleeping || GameState.inBed
                    || (Refs.charController != null && !Refs.charController.enabled);
                clicked = clicked && onBoat && !controlDisabled;

                // Mirror BoatPushGuestPatch's lean-in gate: vanilla DockPushCol applies force ONLY while the pointer stays
                // within pushStartDistance + 0.25m (keep leaning toward it); backing away stops the push WITHOUT
                // releasing the click. Treat "out of lean range" as a stop edge (and re-arm on return).
                bool withinRange = true;
                if (clicked && clickedBy != null)
                {
                    float dist = Vector3.Distance(clickedBy.transform.position, __instance.transform.position);
                    if (!DockPushStartDist.TryGetValue(__instance, out float start))
                    {
                        start = dist;
                        DockPushStartDist[__instance] = start;
                    }
                    withinRange = dist <= start + 0.25f;
                }
                else
                {
                    DockPushStartDist.Remove(__instance); // released/control-lost/off-boat -> reset (vanilla: pushStartDistance = -1)
                }
                clicked = clicked && clickedBy != null && withinRange;

                bool wasActive = ActiveDockPush.Contains(__instance);
                if (clicked && !wasActive)
                {
                    ActiveDockPush.Add(__instance);
                    // Dock push targets the boat the guest is standing ON (vanilla GameState.currentBoat.parent),
                    // not a parent of the dock collider. Resolve it the same way BoatUtility does.
                    var boat = BoatUtility.GetCurrentBoat();
                    // forceMult = DockPushCol.pushForceMult (~ -0.55) only; the host multiplies by the hull mass.
                    PushSyncManager.Instance?.OnLocalPushStart(PushSyncManager.PushTypeDock, boat != null ? boat.gameObject.name : "",
                        DockPushForceMultRef(__instance), clickedBy);
                }
                else if (!clicked && wasActive)
                {
                    if (controlDisabled || !onBoat) VerboseLogger.ControlLocal($"Dock push STOP forced by control-disabled/off-boat, not voluntary release");
                    ActiveDockPush.Remove(__instance);
                    PushSyncManager.Instance?.OnLocalPushStop();
                }
            }
        }

        [HarmonyPatch(typeof(GPButtonSailPusher), "ExtraFixedUpdate")]
        public static class SailPushGuestPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(GPButtonSailPusher __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return true; // host runs vanilla sail-push physics
                bool clicked = PushIsClickedRef(__instance);
                var clickedBy = PushIsClickedByRef(__instance);
                // See BoatPushGuestPatch - treat control-disabled (faint/sleep/in-bed) as not-clicked
                // so the stop edge fires (sends PushStop) and the start branch can't re-arm until control returns.
                bool controlDisabled = SailwindCoop.Patches.SurvivalPatches.PlayerNeedsPassOutPatch.SuppressDecay
                    || GameState.sleeping || GameState.inBed
                    || (Refs.charController != null && !Refs.charController.enabled);
                clicked = clicked && !controlDisabled;
                bool wasActive = ActiveSailPush.Contains(__instance);
                if (clicked && clickedBy != null && !wasActive)
                {
                    ActiveSailPush.Add(__instance);
                    var boat = __instance.GetComponentInParent<SaveableObject>();
                    // Identify WHICH sail pusher this is by its index among the boat's pushers, so the host
                    // applies force to the matching sail's own rigidbody (not the hull). GetComponentsInChildren
                    // is deterministic (hierarchy order), so host and guest resolve the same pusher.
                    int sailIndex = -1;
                    if (boat != null)
                    {
                        var pushers = boat.GetComponentsInChildren<GPButtonSailPusher>(true);
                        sailIndex = System.Array.IndexOf(pushers, __instance);
                    }
                    PushSyncManager.Instance?.OnLocalPushStart(PushSyncManager.PushTypeSail, boat != null ? boat.gameObject.name : "",
                        SailPushForceMultRef(__instance), clickedBy, sailIndex);
                }
                else if (!clicked && wasActive)
                {
                    if (controlDisabled) VerboseLogger.ControlLocal($"Push STOP forced by control-disabled (sleep/faint/bed/charController), not voluntary release");
                    ActiveSailPush.Remove(__instance);
                    PushSyncManager.Instance?.OnLocalPushStop();
                }

                // Suppress the vanilla local force on the guest: the sail rigidbody/boat is host-authoritative
                // and streamed back, so applying force locally fights the correction stream (jitter/rubber-band).
                // GPButtonSailPusher.ExtraFixedUpdate does ONLY force application (no collider management), so
                // skipping it is safe. (BoatPushGuestPatch stays a void prefix - its vanilla manages col.enabled
                // and is already self-gated by currentBoat==null.)
                return false;
            }
        }

        // === CONTROLLER STICK-DRIFT DEADZONE (config-gated vanilla bug mitigation) ===
        // Vanilla GoPointerMovement.ApplyKeyboardRotation (decomp ~77-98) adds GetPrimaryVertical()/
        // GetPrimaryHorizontal() to keyboardDelta UNSCALED by Time.deltaTime (the MoveUp/MoveDown key terms
        // ARE dt-scaled), and GPButtonRopeWinch.Update then DIVIDES the delta by Time.deltaTime - so idle
        // gamepad stick drift is amplified ~20-60x into a constant let-out on any grabbed winch (and a slow
        // wheel creep via GetKeyboardDelta().x). Postfix: when a stick axis is below the configured
        // deadzone, ADD BACK exactly the term vanilla subtracted (y -= vertical * keyboardMult;
        // x -= horizontal * keyboardMult * 0.05f), leaving key input untouched. Vanilla resets keyboardDelta
        // at the top of ApplyKeyboardRotation every frame and consumers read GetKeyboardDelta() afterwards,
        // so a postfix here filters the value before anything consumes it. NOT gated on IsMultiplayer - the
        // drift bug is vanilla; ControllerDeadzone=0 disables the behavior entirely.

        static readonly AccessTools.FieldRef<GoPointerMovement, Vector3> KeyboardDeltaRef =
            AccessTools.FieldRefAccess<GoPointerMovement, Vector3>("keyboardDelta");

        [HarmonyPatch(typeof(GoPointerMovement), "ApplyKeyboardRotation")]
        public static class ControllerDeadzonePatch
        {
            [HarmonyPostfix]
            public static void Postfix(GoPointerMovement __instance)
            {
                float deadzone = Plugin.ControllerDeadzoneConfig?.Value ?? 0f;
                if (deadzone <= 0f) return;

                float vertical = GameInput.GetPrimaryVertical();
                float horizontal = GameInput.GetPrimaryHorizontal();
                bool cullVertical = Mathf.Abs(vertical) < deadzone && vertical != 0f;
                bool cullHorizontal = Mathf.Abs(horizontal) < deadzone && horizontal != 0f;
                if (!cullVertical && !cullHorizontal) return;

                ref Vector3 keyboardDelta = ref KeyboardDeltaRef(__instance);
                if (cullVertical)
                    keyboardDelta.y += vertical * __instance.keyboardMult;
                if (cullHorizontal)
                    keyboardDelta.x += horizontal * __instance.keyboardMult * 0.05f;
            }
        }

        // === ANCHOR PATCHES (event-based, these methods exist on Anchor class) ===

        // Anchor.Awake reparents the anchor OUT of the boat hierarchy and stores the BOAT ROOT's
        // SaveableObject in the private `boatSaveable` field (from joint.connectedBody). The old
        // GetComponentInParent<SaveableObject>() resolved the anchor's OWN saveable (e.g. "anchor_M"),
        // so the receiver's FindAllBoats lookup (keyed on boat ROOT names) missed and silently dropped
        // every anchor event. Read boatSaveable instead; fall back to the joint's connected body.
        static readonly AccessTools.FieldRef<Anchor, SaveableObject> AnchorBoatSaveableRef =
            AccessTools.FieldRefAccess<Anchor, SaveableObject>("boatSaveable");

        internal static SaveableObject ResolveAnchorBoat(Anchor anchor)
        {
            var boat = AnchorBoatSaveableRef(anchor);
            if (boat != null) return boat;
            var connected = anchor.GetComponent<ConfigurableJoint>()?.connectedBody;
            return connected != null ? connected.GetComponent<SaveableObject>() : null;
        }

        // ANCHOR AUTHORITY WAR (Jav1k 0711, v0.2.28): vanilla Anchor.ExtraFixedUpdate AUTO-releases a
        // set anchor (taut joint at <60 deg, or winched below 8m) and AUTO-sets a loose one lying flat
        // on ground - a purely local sim that BOTH machines run on a synced anchor. Each side's postfix
        // then broadcast those automatic "corrections": guest applies host's set=True, its stale/taut
        // local geometry auto-releases one fixed frame later and broadcasts set=False; host applies
        // that, its anchor is genuinely grounded so it auto-sets and re-broadcasts set=True - a ~3s
        // ping-pong that flips the guest anchor's kinematic state against a taut joint every cycle
        // (ship "spazzing out, flipping, vibrating, diving" on the guest). Fix: the HOST is the anchor
        // authority. On GUESTS, vanilla's automatic transitions are gated by KIND (adversarial-review
        // refinement) so the ping-pong cannot survive even a hands-on window:
        //   - RELEASE: allowed only while the anchor is CURRENTLY held (Anchor.cs `set && held ->
        //     ReleaseAnchor`, a real manual pull-up). The taut-release and winch-release branches always
        //     run with held==null, so this blocks the set=False half of the loop UNCONDITIONALLY.
        //   - SET: allowed only if the anchor was held within the last few seconds - a guest's own
        //     physical drop grounds+sets a frame or two after it leaves the hand, so the recent-hold
        //     stamp (taken in the scope prefix while held!=null) covers that legit ground-set.
        // Rope winching needs no exception: the winch drives rope length, which streams to the host,
        // whose own auto logic performs the release/set authoritatively and broadcasts it back.
        private static bool _inAnchorAutoUpdate;
        private static readonly System.Collections.Generic.Dictionary<int, float> _anchorLastHeldTime
            = new System.Collections.Generic.Dictionary<int, float>();
        private const float AnchorLocalInteractionWindow = 10f;

        private static bool AnchorRecentlyHeldLocally(Anchor anchor)
        {
            if (anchor.held != null) return true;
            return _anchorLastHeldTime.TryGetValue(anchor.GetInstanceID(), out var t)
                   && UnityEngine.Time.time - t < AnchorLocalInteractionWindow;
        }

        /// <summary>True = let vanilla run; false = block a guest-side automatic transition.
        /// isRelease distinguishes the two vanilla calls: a release is host-authoritative unless the
        /// guest is literally holding the anchor; a set is allowed briefly after a local hold (drop).</summary>
        private static bool AllowAnchorTransition(Anchor __instance, bool isRelease)
        {
            if (!Plugin.IsMultiplayer) return true;
            if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return true; // host-sent state applies freely
            if (!_inAnchorAutoUpdate) return true;                                  // manual/load paths untouched
            // In a crewmate's hand on this machine: its stale ground contacts must not set it mid-carry, on any role.
            if (AnchorPoseSync.IsRemotelyCarried(__instance)) return false;
            if (Plugin.IsHost) return true;                                         // host sim is authoritative

            if (isRelease)
            {
                // Only a hands-on pull-up may release + broadcast; every automatic release is the host's call.
                if (__instance.held != null) return true;
            }
            else if (AnchorRecentlyHeldLocally(__instance))
            {
                return true; // the guest's own drop grounding into a set
            }

            VerboseLogger.ControlLocal($"Blocked guest auto anchor {(isRelease ? "release" : "set")} (host-authoritative)");
            return false;
        }

        [HarmonyPatch(typeof(Anchor), "ExtraFixedUpdate")]
        public static class AnchorAutoUpdateScopePatch
        {
            [HarmonyPrefix]
            public static void Prefix(Anchor __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                if (__instance.held != null)
                    _anchorLastHeldTime[__instance.GetInstanceID()] = UnityEngine.Time.time;
                _inAnchorAutoUpdate = true;
            }

            // Vanilla just wrote isKinematic and isTrigger from its own (null) held. Overrule it for a remote carry.
            [HarmonyPostfix]
            public static void Postfix(Anchor __instance)
            {
                if (Plugin.IsMultiplayer) AnchorPoseSync.OnAnchorFixedUpdate(__instance);
            }

            // Finalizer, not postfix: the flag must clear even if vanilla throws mid-update,
            // or every later manual transition would be misclassified as auto.
            [HarmonyFinalizer]
            public static void Finalizer()
            {
                _inAnchorAutoUpdate = false;
            }
        }

        /// <summary>
        /// (v0.2.34 windlass catastrophe guard) Guest-side taut-guard on the anchor joint. Vanilla
        /// RopeControllerAnchor.Update rewrites joint.linearLimit.limit = Lerp(0, maxLength, currentLength)
        /// every frame, and the windlass drives currentLength directly (GPButtonRopeWinch) - none of which
        /// the v0.2.29 SetAnchor/ReleaseAnchor gating touches. If the guest's anchor body is STRANDED
        /// (kinematic SET anchor left behind by a boat teleport, or reloaded far away from the phantom
        /// save), the joint's fixed end is the ANCHOR, so shrinking the limit below the boat-anchor span
        /// hammers the HULL with corrective impulses each physics step: the reported "boat glitches out,
        /// clips into itself, violently shaking, and eventually sinks" when a crewman works the windlass.
        /// Whenever the span exceeds the rope's physical maximum (impossible geometry), keep the limit at
        /// least the span so the joint can never pull. Non-kinematic (unset) far anchors are left alone -
        /// for those the joint correctly reels the light ANCHOR body back to the hull (the v0.2.26
        /// self-heal). Purely guest-local; the host's authoritative reel-in still syncs via RopeState.
        /// </summary>
        [HarmonyPatch(typeof(RopeControllerAnchor), "Update")]
        public static class AnchorJointTautGuardPatch
        {
            private static float _lastTautGuardLog;

            [HarmonyPostfix]
            public static void Postfix(RopeControllerAnchor __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return;

                var joint = __instance.joint;
                if (joint == null) return;

                var anchorRb = joint.GetComponent<Rigidbody>();
                if (anchorRb == null || !anchorRb.isKinematic) return; // unset anchor: joint reels IT in (good)

                float maxLen = __instance.maxLength > 0f ? __instance.maxLength : 50f;
                float span = Vector3.Distance(joint.transform.position, __instance.transform.position);
                if (span <= maxLen + 5f) return; // physically possible - vanilla physics untouched

                var limit = joint.linearLimit;
                if (limit.limit >= span) return; // already slack

                // +2m matches RelaxGuestAnchorTether's shipped slack margin (same hawse-based span
                // basis) and absorbs any hawse-vs-connectedAnchor offset on large hulls.
                limit.limit = span + 2f;
                joint.linearLimit = limit;

                if (UnityEngine.Time.unscaledTime - _lastTautGuardLog > 5f)
                {
                    _lastTautGuardLog = UnityEngine.Time.unscaledTime;
                    Plugin.Log.LogWarning($"[ANCHOR] taut-guard: set anchor stranded {span:F0}m from its hawse (rope max {maxLen:F0}m); holding joint slack so it cannot yank the hull. A snap/teleport re-couple should follow.");
                }
            }
        }

        [HarmonyPatch(typeof(Anchor), "SetAnchor")]
        public static class AnchorSetPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(Anchor __instance, ref bool __state)
            {
                __state = AllowAnchorTransition(__instance, isRelease: false);
                return __state;
            }

            [HarmonyPostfix]
            public static void Postfix(Anchor __instance, bool __state)
            {
                if (!__state) return; // transition was blocked - vanilla did not run, nothing to broadcast
                if (!Plugin.IsMultiplayer) return;
                // Prevent feedback loop when applying remote state
                if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var boat = ResolveAnchorBoat(__instance);
                if (boat == null)
                {
                    Plugin.Log.LogWarning("AnchorSetPatch: could not resolve boat root for anchor - event NOT sent");
                    return;
                }

                var joint = __instance.GetComponent<ConfigurableJoint>();
                var ropeLength = joint?.linearLimit.limit ?? 0f;

                VerboseLogger.ControlLocal($"Anchor set, boat={boat.gameObject.name}, ropeLen={ropeLength:F2}");

                // Before the event, so a receiver's SetAnchor freezes the body in the right place.
                AnchorPoseSync.SendSetPose(__instance, boat);

                ControlSyncManager.Instance?.OnLocalAnchorChanged(
                    boat.gameObject.name,
                    true,
                    ropeLength
                );
            }
        }

        [HarmonyPatch(typeof(Anchor), "ReleaseAnchor")]
        public static class AnchorReleasePatch
        {
            [HarmonyPrefix]
            public static bool Prefix(Anchor __instance, ref bool __state)
            {
                __state = AllowAnchorTransition(__instance, isRelease: true);
                return __state;
            }

            [HarmonyPostfix]
            public static void Postfix(Anchor __instance, bool __state)
            {
                if (!__state) return; // transition was blocked - vanilla did not run, nothing to broadcast
                if (!Plugin.IsMultiplayer) return;
                // Prevent feedback loop when applying remote state
                if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var boat = ResolveAnchorBoat(__instance);
                if (boat == null)
                {
                    Plugin.Log.LogWarning("AnchorReleasePatch: could not resolve boat root for anchor - event NOT sent");
                    return;
                }

                var joint = __instance.GetComponent<ConfigurableJoint>();
                var ropeLength = joint?.linearLimit.limit ?? 0f;

                VerboseLogger.ControlLocal($"Anchor released, boat={boat.gameObject.name}, ropeLen={ropeLength:F2}");

                ControlSyncManager.Instance?.OnLocalAnchorChanged(
                    boat.gameObject.name,
                    false,
                    ropeLength
                );
            }
        }

        // === MOORING PATCHES ===

        /// <summary>
        /// (v0.3.0) Broadcast "I picked up a mooring rope" so crewmates can see who is carrying it.
        /// OnPickup is the vanilla hook, and it also unmoors a moored rope - which the existing Unmoor
        /// patch already broadcasts, so the two compose rather than duplicate.
        /// </summary>
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "OnPickup")]
        public static class MooringRopePickupPatch
        {
            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                // Same phantom-load gate as the moor patch below: a joining guest's own save restores rope
                // state during the load, and none of that is a player action worth broadcasting.
                if (TitleJoinManager.SuppressLoadErrors || BoatSyncManager.IsJoinInProgress
                    || (!Plugin.IsHost && !BoatSyncManager.HasReceivedWorldState)) return;
                Sync.MooringRopeHoldSync.OnLocalHoldChanged(__instance, true);
            }
        }

        /// <summary>
        /// (v0.3.0) The other half: released, so crewmates stop carrying it on their screens.
        ///
        /// NOT SENT DURING A THROW, and that exception is the whole reason this has a body worth reading.
        /// Clicking a cleat while carrying a rope runs, in ONE frame (vanilla GoPointer.LateUpdate):
        /// OnItemClick -> ThrowRope -> ThrowRopeTo -> StartCoroutine(ThrowRopeSequence), which sets
        /// `throwing = true` and disables the collider synchronously, and THEN GoPointer calls OnDrop().
        /// Vanilla's own OnDrop is a no-op in that state (its guard is `!mooredToSpring && !throwing`), but
        /// this postfix ran regardless and broadcast "released" immediately. The rope is not moored yet - the
        /// throw coroutine lerps it to the cleat over a full 0.8 seconds first - so every other machine took
        /// the release at face value, called ResetRopePos, and snapped the rope back to its parked position
        /// until the moor packet finally landed. That is the reported half-second where the rope vanishes
        /// before reappearing on the cleat.
        ///
        /// Staying silent here is correct rather than merely quiet: the receivers keep the rope pinned to the
        /// carrier for the length of the throw, and MooringRopeHoldSync's LateUpdate already drops it from
        /// the carried set the moment IsMoored() turns true. So the handoff happens with no gap and no stow.
        /// A throw that MISSES its cleat still releases, because vanilla clears `throwing` at the end of the
        /// sequence and the rope then goes through the ordinary drop path.
        /// </summary>
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "OnDrop")]
        public static class MooringRopeDropPatch
        {
            // `throwing` is private, and it is the only thing that distinguishes "thrown at a cleat" from
            // "put down", which vanilla's own OnDrop guard already relies on.
            private static readonly AccessTools.FieldRef<PickupableBoatMooringRope, bool> ThrowingRef =
                AccessTools.FieldRefAccess<PickupableBoatMooringRope, bool>("throwing");
            private static readonly AccessTools.FieldRef<PickupableBoatMooringRope, Transform> InitialParentRef =
                AccessTools.FieldRefAccess<PickupableBoatMooringRope, Transform>("initialParent");
            private static readonly AccessTools.FieldRef<PickupableBoatMooringRope, Vector3> InitialPosRef =
                AccessTools.FieldRefAccess<PickupableBoatMooringRope, Vector3>("initialPos");

            // Game update of 2026-11-27: a rope just picked up off a bollard only ties to one within 1 m when put
            // down. Missing on an older game, which reads as false, the old behavior.
            private static readonly AccessTools.FieldRef<PickupableBoatMooringRope, bool> JustUnmooredRef =
                AccessTools.DeclaredField(typeof(PickupableBoatMooringRope), "justUnmoored") != null
                    ? AccessTools.FieldRefAccess<PickupableBoatMooringRope, bool>("justUnmoored")
                    : null;

            // Game update of 2026-12-06: no auto-tie once the rope is out past its length. Vanilla compares the
            // SQUARED distance from the hanger with this static (900), so the mirror below does too.
            private static readonly System.Reflection.FieldInfo MaxLengthField =
                AccessTools.DeclaredField(typeof(PickupableBoatMooringRope), "maxLength");

            // (0.41) The bollard this drop is about to auto-tie to, found by the prefix. OnDrop never nests.
            private static GPButtonDockMooring _autoTieTarget;
            private static Vector3 _autoTiePos;

            // Ropes this machine just auto-tied, with the time, for MooringCleatTriggerGuardPatch.
            private static readonly System.Collections.Generic.Dictionary<PickupableBoatMooringRope, float> _localAutoTie =
                new System.Collections.Generic.Dictionary<PickupableBoatMooringRope, float>();
            private const float AutoTieMarkerSeconds = 2f;

            /// <summary>
            /// True, once, when this rope is landing from an auto-tie this machine started in the last two
            /// seconds and nobody has picked it up since. Leaves every other trigger event alone.
            /// </summary>
            internal static bool ConsumeRecentAutoTie(PickupableBoatMooringRope rope)
            {
                if (rope == null || !_localAutoTie.TryGetValue(rope, out float t)) return false;
                _localAutoTie.Remove(rope);
                return rope.held == null && Time.unscaledTime - t < AutoTieMarkerSeconds;
            }

            private static void MarkAutoTie(PickupableBoatMooringRope rope)
            {
                if (_localAutoTie.Count > 16)
                {
                    var stale = new System.Collections.Generic.List<PickupableBoatMooringRope>();
                    foreach (var kv in _localAutoTie)
                        if (kv.Key == null || Time.unscaledTime - kv.Value >= AutoTieMarkerSeconds) stale.Add(kv.Key);
                    foreach (var r in stale) _localAutoTie.Remove(r);
                }
                _localAutoTie[rope] = Time.unscaledTime;
            }

            // A towing cleat on the rope's own boat: MooringCleatTriggerGuardPatch refuses that moor everywhere.
            private static bool IsSelfTowCleat(PickupableBoatMooringRope rope, GPButtonDockMooring target)
            {
                if (!SailwindCoop.Compat.TowableBoatsCompat.IsTowingCleat(target)) return false;
                var cleatBoat = target.GetComponentInParent<SaveableObject>();
                var ropeBoat = rope.GetBoatRigidbody()?.GetComponent<SaveableObject>();
                return cleatBoat != null && cleatBoat == ropeBoat;
            }

            /// <summary>
            /// Read `throwing` BEFORE the body runs, because the body sets it.
            ///
            /// Vanilla's OnDrop stows an unmoored rope by starting ThrowRopeSequenceLocal, and that
            /// coroutine's first statement is `throwing = true` - which StartCoroutine executes
            /// synchronously. So the flag means "a throw is in flight" on ENTRY and "either a throw is in
            /// flight OR we just started stowing" on EXIT. Testing it in the postfix therefore saw true for
            /// every ordinary put-down and suppressed the release for all of them, leaving the rope shown as
            /// held on every other screen until someone picked it up again.
            /// </summary>
            [HarmonyPrefix]
            public static void Prefix(PickupableBoatMooringRope __instance, out bool __state)
            {
                __state = false;
                _autoTieTarget = null;
                try { __state = ThrowingRef(__instance); }
                catch { /* field moved in a game update: treat as a normal drop, i.e. the old behavior */ }
                if (__state) return;

                // (0.41) A rope put down within 10 m of a bollard, and nearer to it than to its own hanger, now
                // flies to that bollard and ties itself on (vanilla OnDrop), without going through ThrowRopeTo.
                // Repeat vanilla's search here, in the same frame and physics state, so the postfix knows where.
                try
                {
                    if (__instance.IsMoored()) return;
                    Vector3 pos = __instance.transform.position;
                    float fromHanger = Vector3.Distance(pos, InitialParentRef(__instance).TransformPoint(InitialPosRef(__instance)));
                    float best = fromHanger;
                    if (JustUnmooredRef != null && JustUnmooredRef(__instance)) best = 1f;
                    foreach (var col in Physics.OverlapSphere(pos, 10f))
                    {
                        var mooring = col.GetComponent<GPButtonDockMooring>();
                        if (mooring == null) continue;
                        float d = Vector3.Distance(pos, col.transform.position);
                        if (d < best)
                        {
                            best = d;
                            _autoTieTarget = mooring;
                            _autoTiePos = col.transform.position;
                        }
                    }
                    if (_autoTieTarget != null && MaxLengthField != null
                        && !(fromHanger * fromHanger < (float)MaxLengthField.GetValue(null)))
                        _autoTieTarget = null; // vanilla stows it instead
                }
                catch { _autoTieTarget = null; /* fields moved: announce a plain release, the old behavior */ }
            }

            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance, bool __state)
            {
                var tieTarget = _autoTieTarget;
                _autoTieTarget = null;
                // Vanilla starts a flight either way (to the bollard or back to the hanger), so `throwing` set
                // now only confirms that OnDrop really ran; the prefix's search says which flight it was.
                bool autoTie = false;
                try { autoTie = !__state && tieTarget != null && ThrowingRef(__instance); }
                catch { }
                bool selfTow = autoTie && IsSelfTowCleat(__instance, tieTarget);
                // Solo too: the trigger guard refuses a tow to the rope's own boat and must then stow the rope,
                // or it hangs at the cleat.
                if (selfTow) MarkAutoTie(__instance);

                if (!Plugin.IsMultiplayer) return;
                if (TitleJoinManager.SuppressLoadErrors || BoatSyncManager.IsJoinInProgress
                    || (!Plugin.IsHost && !BoatSyncManager.HasReceivedWorldState)) return;

                // Already throwing on entry: MooringRopeThrowPatch announced this one and knows WHERE it is
                // going, so a release here would stow it on every other screen mid-flight.
                if (__state) return;

                // The auto-tie is a throw, so announce it as one. A plain release would stow the rope on every
                // other screen until the moor packet arrives, the same flicker MooringRopeThrowPatch exists to
                // prevent. OnLocalThrow also arms the release for a throw that does not moor. A self-tow is
                // refused everywhere and ends stowed, so it stays a release.
                if (autoTie && !selfTow)
                {
                    Sync.MooringRopeHoldSync.OnLocalThrow(__instance, _autoTiePos);
                    MarkAutoTie(__instance);
                    return;
                }

                Sync.MooringRopeHoldSync.OnLocalHoldChanged(__instance, false);
            }
        }

        /// <summary>
        /// (v0.3.0) SAFETY, and the reason carrying a rope on a receiver is not simply "move the transform".
        ///
        /// Vanilla's OnTriggerEnter moors a rope to any dock cleat it touches while `!held`. On a RECEIVING
        /// machine `held` is always null - the local player is not carrying anything - so a rope pinned to a
        /// crewmate's avatar would moor ITSELF to the first cleat that crewmate walked past. MoorTo is
        /// patched to broadcast, so that phantom moor would then propagate to the entire crew as though a
        /// player had tied it up. Suppress the trigger entirely while a rope is being carried by someone
        /// else; the real carrier's own machine still moors it for real, and that broadcast is authoritative.
        /// </summary>
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "OnTriggerEnter")]
        public static class MooringRopeTriggerPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(PickupableBoatMooringRope __instance)
            {
                // (v0.3.0) A rope in flight is suppressed for the same reason a carried one is. Vanilla's
                // own thrower disables the rope's collider for the whole 0.8s throw, so the moor can only
                // happen at the cleat that was aimed at; the replayed flight on a watching machine has no
                // such disable, and it starts about a metre below the eye height the thrower aimed from, so
                // it sweeps a live trigger past bollards the thrower had clearance over. Gating only the
                // BROADCAST was not enough: when the thrower MISSES, no authoritative packet ever comes to
                // correct a watcher that moored on the way, so that machine alone ends up with a real
                // SpringJoint tying the boat to a bollard nobody else knows about.
                //
                // This is bounded, unlike copying the collider disable. DriveThrows runs unconditionally
                // every LateUpdate and retires a flight after 0.8s of wall clock, so nothing here can
                // outlive its own suppression - which is exactly the property a disabled collider lacks,
                // and why the collider is still left alone.
                return !Sync.MooringRopeHoldSync.IsRemotelyHeld(__instance)
                       && !Sync.MooringRopeHoldSync.IsFlightInProgress(__instance);
            }
        }

        [HarmonyPatch(typeof(PickupableBoatMooringRope), "MoorTo")]
        public static class MooringAttachPatch
        {
            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance, GPButtonDockMooring mooring)
            {
                if (!Plugin.IsMultiplayer) return;
                // A refused moor (MooringSelfTowGuardPatch) still runs this postfix: only a moor that happened is sent.
                if (!__instance.IsMoored()) return;

                // PHANTOM-LOAD GATE (Robin 0711, "host loses mooring ropes when loading in"): a joining
                // guest's own phantom save restores a was-moored rope detached at the cleat, and vanilla's
                // OnTriggerEnter re-moors it DURING the load - a purely local, pre-authoritative event.
                // Broadcasting it sent the guest's phantom moor (with a mid-load floating-origin dockPos)
                // to the host as if it were a player action. The host's join snapshot is the sole authority
                // for mooring state; nothing from the phantom world may be broadcast. The third clause
                // covers the connected-but-pre-snapshot gap: SuppressLoadErrors clears right after
                // JoinLobby, but until the host's BoatWorldState arrives this guest's world is still its
                // own phantom (HasReceivedWorldState is guest-only, false until the first snapshot).
                if (TitleJoinManager.SuppressLoadErrors || BoatSyncManager.IsJoinInProgress
                    || (!Plugin.IsHost && !BoatSyncManager.HasReceivedWorldState)) return;

                bool isApplying = ControlSyncManager.Instance?.IsApplyingRemoteState == true;
                bool wasRecent = ControlSyncManager.Instance?.WasRecentlyChangedByNetwork(__instance) == true;

                if (isApplying) return;
                if (wasRecent) return;

                // (v0.3.0) A rope this machine is only WATCHING fly toward a cleat. The replayed flight
                // keeps a live collider (see MooringRopeHoldSync.IsFlightInProgress for why we do not copy
                // vanilla's collider disable), so vanilla's trigger moors it here too - earlier than on the
                // machine that actually threw it, whose collider is off for the full 0.8s. Letting that
                // through would mean every throw-moor in a session is authored by someone who did not throw
                // the rope, each receiver broadcasting its own rope length, and with three or more players
                // no two machines agreeing on the spring's maxDistance. The local moor is left alone; the
                // thrower's own packet arrives moments later and OnRemoteMooringChanged overwrites it.
                if (Sync.MooringRopeHoldSync.IsFlightInProgress(__instance)) return;

                var boat = __instance.GetBoatRigidbody()?.GetComponent<SaveableObject>();
                if (boat == null) return;

                var mooringRopes = boat.GetComponent<BoatMooringRopes>();
                if (mooringRopes == null) return;

                var ropeIndex = System.Array.IndexOf(mooringRopes.ropes, __instance);
                if (ropeIndex < 0) return;

                // Convert dock position from local to real (offset-independent) coordinates
                // Receiver will add their offset to find dock in their coordinate system
                //
                // (v0.2.32) Tow-aware target: a TowingCleat (Towable Boats; also baked into the
                // Leopard prefab) is a GPButtonDockMooring ON A MOVING BOAT - a world position is
                // stale the moment the tow boat moves, so boat targets travel as a
                // (towBoatName, cleatPath) reference instead.
                if (SailwindCoop.Compat.TowableBoatsCompat.IsTowingCleat(mooring))
                {
                    var towBoat = mooring.GetComponentInParent<SaveableObject>();
                    var cleatPath = towBoat != null
                        ? Sync.SyncPathUtil.GetRelativePath(towBoat.transform, mooring.transform) : null;
                    if (towBoat != null)
                    {
                        if (string.IsNullOrEmpty(cleatPath))
                        {
                            // (v0.2.32 review) Path derivation failed (an unaddressable name, a cleat
                            // re-parented off the boat root). Send the cleat packet ANYWAY, with an EMPTY
                            // path: the receiver's cleat resolve fails cleanly (FindByRelativePath returns
                            // null for an empty path) -> retry -> stow. NEVER fall back to the dock-position
                            // send here: a moving cleat's world position can land within the receiver's 5m
                            // XZ match radius of a REAL pier bollard and moor the boat to the DOCK instead
                            // of the tow - a silent, physically wrong moor is far worse than a stowed rope.
                            Plugin.Log.LogWarning($"Cleat moor could not derive a path on towBoat={towBoat.gameObject.name}; " +
                                                  "sending an unresolvable cleat target (receiver stows the rope) rather than a dock position");
                        }
                        else
                        {
                            VerboseLogger.ControlLocal($"Mooring attached to CLEAT, boat={boat.gameObject.name}, rope={ropeIndex}, towBoat={towBoat.gameObject.name}, cleat={cleatPath}");
                        }

                        Sync.BoatUtility.UpdateTowStreamPin(boat); // (P4) host-only inside; rescan-based
                        ControlSyncManager.Instance?.OnLocalMooringChanged(
                            boat.gameObject.name, ropeIndex, true, Vector3.zero,
                            __instance.currentRopeLengthSquared,
                            Networking.Packets.MooringTargetKind.BoatCleat,
                            towBoat.gameObject.name, cleatPath ?? string.Empty);
                        return;
                    }
                    // No SaveableObject above the cleat at all: there is no boat reference to send, so the
                    // dock-position path below is the only thing left (and its 5m match is a real chance).
                    Plugin.Log.LogWarning("Cleat moor could not resolve a towing boat (no SaveableObject parent); falling back to dock-position sync");
                }

                var offset = FloatingOriginManager.instance?.outCurrentOffset ?? Vector3.zero;
                var realDockPos = mooring.transform.position - offset;

                VerboseLogger.ControlLocal($"Mooring attached, boat={boat.gameObject.name}, rope={ropeIndex}, dock={mooring?.name}, realDockPos={realDockPos}");

                ControlSyncManager.Instance?.OnLocalMooringChanged(
                    boat.gameObject.name,
                    ropeIndex,
                    true,
                    realDockPos,
                    __instance.currentRopeLengthSquared
                );
            }
        }

        [HarmonyPatch(typeof(PickupableBoatMooringRope), "Unmoor")]
        public static class MooringDetachPatch
        {
            // Vanilla Unmoor() is a silent NO-OP when the rope has no spring (mooredToSpring == null),
            // but a Harmony postfix fires regardless. Vanilla calls Unmoor() speculatively on ropes that
            // are NOT moored - BoatMooringRopes.UnmoorAllRopes() inside SaveableObject.Load for EVERY
            // boat, plus Recovery and Shipyard paths - and any of those firing on a connected peer
            // broadcast an authoritative "unmoor rope N" that cut a perfectly real moor on every OTHER
            // machine (Robin 0711: ropes gone for host on load, client still moored, boat tug-of-war
            // until the client released). Only broadcast a transition that actually happened:
            // moored -> unmoored.
            [HarmonyPrefix]
            public static void Prefix(PickupableBoatMooringRope __instance, out bool __state)
            {
                __state = __instance != null && __instance.IsMoored();
            }

            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance, bool __state)
            {
                VerboseLogger.ControlLocal($"Unmoor PATCH FIRED, rope={__instance?.name}, isMP={Plugin.IsMultiplayer}, wasMoored={__state}");

                if (!__state) return; // no-op Unmoor on an already-unmoored rope: nothing to sync
                if (!Plugin.IsMultiplayer) return;

                // PHANTOM-LOAD GATE: same reasoning as MooringAttachPatch - nothing that happens to the
                // guest's phantom world during a title-join load/apply (or before the first host
                // snapshot arrives) may be broadcast as authoritative.
                if (TitleJoinManager.SuppressLoadErrors || BoatSyncManager.IsJoinInProgress
                    || (!Plugin.IsHost && !BoatSyncManager.HasReceivedWorldState)) return;

                bool isApplying = ControlSyncManager.Instance?.IsApplyingRemoteState == true;
                bool wasRecent = ControlSyncManager.Instance?.WasRecentlyChangedByNetwork(__instance) == true;

                VerboseLogger.ControlLocal($"Unmoor checks: isApplying={isApplying}, wasRecent={wasRecent}");

                if (isApplying) return;
                if (wasRecent) return;

                var boatRb = __instance.GetBoatRigidbody();
                var boat = boatRb?.GetComponent<SaveableObject>();
                VerboseLogger.ControlLocal($"Unmoor boat lookup: rb={boatRb?.name}, boat={boat?.gameObject.name}");

                if (boat == null) return;

                var mooringRopes = boat.GetComponent<BoatMooringRopes>();
                if (mooringRopes == null) return;

                var ropeIndex = System.Array.IndexOf(mooringRopes.ropes, __instance);
                if (ropeIndex < 0) return;

                VerboseLogger.ControlLocal($"Mooring detached, boat={boat.gameObject.name}, rope={ropeIndex}");

                ControlSyncManager.Instance?.OnLocalMooringChanged(
                    boat.gameObject.name,
                    ropeIndex,
                    false,
                    Vector3.zero,
                    0f
                );

                Sync.BoatUtility.UpdateTowStreamPin(boat); // (P4) rescan: only unpins when NO rope still holds a tow, never the deployed cutter
            }
        }

        // === MOORING ROPE LENGTH ADJUSTMENT ===
        // ChangeRopeLength is called when player scrolls while holding MooringRopeLengthAdjuster

        [HarmonyPatch(typeof(PickupableBoatMooringRope), "ChangeRopeLength")]
        public static class MooringRopeLengthPatch
        {
            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance, bool __result)
            {
                // Only send if length actually changed (method returned true)
                if (!__result) return;
                if (!Plugin.IsMultiplayer) return;
                // Prevent feedback loop when applying remote state
                if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var boat = __instance.GetBoatRigidbody()?.GetComponent<SaveableObject>();
                if (boat == null) return;

                var mooringRopes = boat.GetComponent<BoatMooringRopes>();
                if (mooringRopes == null) return;

                var ropeIndex = System.Array.IndexOf(mooringRopes.ropes, __instance);
                if (ropeIndex < 0) return;

                VerboseLogger.ControlLocal($"Mooring length changed, boat={boat.gameObject.name}, rope={ropeIndex}, lenSq={__instance.currentRopeLengthSquared:F2}");

                ControlSyncManager.Instance?.OnLocalMooringRopeLengthChanged(
                    boat.gameObject.name,
                    ropeIndex,
                    __instance.currentRopeLengthSquared
                );
            }
        }

        /// <summary>
        /// (v0.3.0) Broadcast a rope THROWN at a cleat, with the cleat's position, so the crew watches the
        /// same flight the thrower does.
        ///
        /// Patched here rather than on OnDrop because this is the only place that knows the TARGET. Vanilla
        /// runs ThrowRopeTo -> ThrowRopeSequence (a 0.8s lerp toward the cleat, which moors nothing on its
        /// own) and only then calls OnDrop, so a release broadcast from the drop patch describes an outcome
        /// that has not happened yet.
        /// </summary>
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "ThrowRopeTo")]
        public static class MooringRopeThrowPatch
        {
            [HarmonyPostfix]
            public static void Postfix(PickupableBoatMooringRope __instance, GPButtonDockMooring mooring)
            {
                if (!Plugin.IsMultiplayer || mooring == null) return;
                if (TitleJoinManager.SuppressLoadErrors || BoatSyncManager.IsJoinInProgress
                    || (!Plugin.IsHost && !BoatSyncManager.HasReceivedWorldState)) return;
                Sync.MooringRopeHoldSync.OnLocalThrow(__instance, mooring.transform.position);
            }
        }

        // === MOORING ROPE LENGTH ADJUSTER HELD (v0.3.0) ===
        // Pressing R on a moored rope hands you a MooringRopeLengthAdjuster with a pull rope running back to
        // the cleat. The rope's length was already synced (the patch above); this broadcasts the fact that
        // someone is HOLDING the adjuster, which is what the other crew could not see.
        //
        // Patched on OnPickup/OnDrop rather than on the two OnAltActivate entry points, because OnPickup is
        // the single choke point every grab funnels through - GoPointer.PickUpItem calls it whether the
        // player used R on the rope, R on the adjuster itself, or the ordinary grab button on a visible
        // adjuster. Patching the alt-activates would have missed the last of those.

        [HarmonyPatch(typeof(MooringRopeLengthAdjuster), "OnPickup")]
        public static class MooringAdjusterPickupPatch
        {
            [HarmonyPostfix]
            public static void Postfix(MooringRopeLengthAdjuster __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                // Suppressed while we are replaying a REMOTE pickup through these same vanilla methods,
                // which would otherwise bounce straight back out as a local one.
                if (MooringRopeAdjustSync.IsApplying) return;
                MooringRopeAdjustSync.OnLocalAdjustChanged(__instance, held: true);
            }
        }

        [HarmonyPatch(typeof(MooringRopeLengthAdjuster), "OnDrop")]
        public static class MooringAdjusterDropPatch
        {
            [HarmonyPostfix]
            public static void Postfix(MooringRopeLengthAdjuster __instance)
            {
                if (!Plugin.IsMultiplayer) return;
                if (MooringRopeAdjustSync.IsApplying) return;
                MooringRopeAdjustSync.OnLocalAdjustChanged(__instance, held: false);
            }
        }

        /// <summary>
        /// Build 27539301: a rope thrown at a cleat, or put down near one, now ties itself on at the end of its
        /// flight (ThrowRopeSequence calls MoorTo), and the trigger moors only ropes from older saves. So the
        /// self-tow refusal in MooringCleatTriggerGuardPatch no longer sees a rope put down near its own boat's
        /// towing cleat; refuse it here instead, on every machine, and send the rope home as that guard does.
        /// </summary>
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "MoorTo")]
        public static class MooringSelfTowGuardPatch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(PickupableBoatMooringRope __instance, GPButtonDockMooring mooring)
            {
                try
                {
                    if (mooring == null || !SailwindCoop.Compat.TowableBoatsCompat.IsTowingCleat(mooring)) return true;
                    var cleatBoat = mooring.GetComponentInParent<SaveableObject>();
                    var ropeBoat = __instance.GetBoatRigidbody()?.GetComponent<SaveableObject>();
                    if (cleatBoat == null || cleatBoat != ropeBoat) return true;
                    VerboseLogger.ControlLocal($"Refused moor to own towing cleat on {cleatBoat.gameObject.name}");
                    BoatStateApplicator.StowRopeIfDisplaced(__instance, "moor to own towing cleat refused");
                    return false;
                }
                catch (System.Exception e)
                {
                    Plugin.Log.LogWarning("[Mooring] self-tow check failed: " + e.Message);
                    return true;
                }
            }
        }

        /// <summary>
        /// Build 27539301: while the player has a boat in a shipyard, Anchor.ExtraFixedUpdate resets every anchor
        /// with rope out, on any boat. Solo that is only ever the player's own. In co-op it would stow a
        /// crewmate's anchor on this screen alone while it stays down on theirs, so in multiplayer only the anchor
        /// of the boat in this shipyard is reset.
        /// </summary>
        [HarmonyPatch(typeof(Anchor), "ResetAnchor")]
        public static class AnchorShipyardResetScopePatch
        {
            private static readonly AccessTools.FieldRef<Shipyard, GameObject> CurrentShipRef =
                AccessTools.DeclaredField(typeof(Shipyard), "currentShip") != null
                    ? AccessTools.FieldRefAccess<Shipyard, GameObject>("currentShip") : null;

            // ResetAnchor is new in build 27539301; on an older game there is nothing to patch.
            static bool Prepare() => AccessTools.DeclaredMethod(typeof(Anchor), "ResetAnchor") != null;

            [HarmonyPrefix]
            public static bool Prefix(Anchor __instance)
            {
                if (!Plugin.IsMultiplayer) return true;
                try
                {
                    var shipyard = GameState.currentShipyard;
                    if (shipyard == null || CurrentShipRef == null) return true;
                    var ship = CurrentShipRef(shipyard);
                    var boat = ResolveAnchorBoat(__instance);
                    if (ship == null || boat == null || boat.gameObject == ship) return true;
                    return false;
                }
                catch { return true; }
            }
        }

        // === TOW-CLEAT TRIGGER GUARD (v0.2.32) ===
        // Vanilla auto-moors an unheld, displaced rope to ANY GPButtonDockMooring collider it touches
        // (decomp PickupableBoatMooringRope.cs:223-233). Towable Boats makes cleats-on-hulls such
        // targets, so a loose rope brushing a passing boat spontaneously creates a TOW on whichever
        // peers happen to run the trigger - including during load, where the save-restore overlap is
        // the mod's (order-dependent, non-deterministic) tow resurrection path. Tows must be
        // host-authoritative: guests never create one locally; the host's MoorTo broadcast
        // (MooringAttachPatch cleat branch) re-creates it for them. Dock triggers keep their existing
        // (playtested) local semantics. Also blocks SELF-tows on every machine: the mod's own guard
        // only covers OnItemClick (TowingCleat.cs:13), not the trigger path, and a SpringJoint whose
        // connectedBody is its own hull is undefined/explosive PhysX.
        [HarmonyPatch(typeof(PickupableBoatMooringRope), "OnTriggerEnter")]
        public static class MooringCleatTriggerGuardPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(PickupableBoatMooringRope __instance, Collider other)
            {
                if (other == null) return true;
                if (!SailwindCoop.Compat.TowableBoatsCompat.HasTowingCleat(other.gameObject)) return true;

                // Self-tow guard (all machines, singleplayer included - it is a real mod bug).
                // (0.41) A rope this machine just dropped near a towing cleat flew there by itself (vanilla
                // OnDrop's auto-tie) and lands here. Refusing it is not enough on its own: nothing would send
                // the rope home, and it would hang at the cleat. Only that recent local drop is treated
                // differently; every other trigger event, including the load-time ones, is left as it was.
                bool autoTie = MooringRopeDropPatch.ConsumeRecentAutoTie(__instance);

                var cleatBoat = other.GetComponentInParent<SaveableObject>();
                var ropeBoat = __instance.GetBoatRigidbody()?.GetComponent<SaveableObject>();
                if (cleatBoat != null && cleatBoat == ropeBoat)
                {
                    VerboseLogger.ControlLocal($"Blocked SELF-tow trigger moor on {cleatBoat.gameObject.name}");
                    // The drop already told the crew the rope was put down, so stowing it here agrees with them.
                    if (autoTie) BoatStateApplicator.StowRopeIfDisplaced(__instance, "auto-tie to own towing cleat refused");
                    return false;
                }

                if (!Plugin.IsMultiplayer) return true;
                if (Plugin.IsHost) return true; // host is the tow authority

                // A guest's own drop at another boat's towing cleat: let it tie, as a guest's click on a cleat
                // already does. MooringAttachPatch sends the moor and the host creates the tow from it.
                if (autoTie)
                {
                    VerboseLogger.ControlLocal($"Guest auto-tie to cleat {other.name} allowed");
                    return true;
                }

                // Guest: never trigger-moor to a cleat locally; the host's broadcast re-creates real tows.
                VerboseLogger.ControlLocal($"Suppressed guest trigger-moor to cleat {other.name}");
                return false;
            }
        }

        // === STEERING WHEEL PATCH - Guest input interception ===

        [HarmonyPatch(typeof(GPButtonSteeringWheel), "ExtraLateUpdate")]
        public static class SteeringWheelGuestPatch
        {
            // Access private/protected fields
            private static readonly AccessTools.FieldRef<GPButtonSteeringWheel, float> InputMultRef =
                AccessTools.FieldRefAccess<GPButtonSteeringWheel, float>("inputMult");
            private static readonly AccessTools.FieldRef<GPButtonSteeringWheel, TouchRotateHandle> RotHandleRef =
                AccessTools.FieldRefAccess<GPButtonSteeringWheel, TouchRotateHandle>("rotHandle");
            private static readonly AccessTools.FieldRef<GoPointerButton, GoPointer> StickyClickedByRef =
                AccessTools.FieldRefAccess<GoPointerButton, GoPointer>("stickyClickedBy");
            private static readonly AccessTools.FieldRef<GoPointerButton, bool> IsClickedRef =
                AccessTools.FieldRefAccess<GoPointerButton, bool>("isClicked");
            private static readonly AccessTools.FieldRef<GoPointerButton, GoPointerMovement> IsClickedByRef =
                AccessTools.FieldRefAccess<GoPointerButton, GoPointerMovement>("isClickedBy");

            // Access rotation limit for clamping
            private static readonly AccessTools.FieldRef<GPButtonSteeringWheel, float> RotationAngleLimitRef =
                AccessTools.FieldRefAccess<GPButtonSteeringWheel, float>("rotationAngleLimit");

            /// <summary>(v0.3.0) The wheel this machine's player was steering last frame, so releasing it can
            /// be detected as a falling edge and answered with one reliable final angle. One wheel, because a
            /// player can only have hold of one at a time.</summary>
            private static GPButtonSteeringWheel _wasSteeringWheel;

            /// <summary>(v0.3.0) Whether this machine actually PREDICTED during the grab now ending. Without
            /// it the falling edge below fires for a grab that never turned the wheel, exporting an angle this
            /// machine did not produce. See the release-edge comment for what that costs.</summary>
            private static bool _drovePredictedWheel;

            /// <summary>Clear the per-grab helm edge state. Called from ControlSyncManager.Reset so a wheel
            /// reference does not survive session end or a world reload.</summary>
            internal static void ResetHelmEdgeState()
            {
                _wasSteeringWheel = null;
                _drovePredictedWheel = false;
            }

            // Access locked field for helm lock sync
            public static readonly AccessTools.FieldRef<GPButtonSteeringWheel, bool> LockedRef =
                AccessTools.FieldRefAccess<GPButtonSteeringWheel, bool>("locked");

            [HarmonyPrefix]
            public static bool Prefix(GPButtonSteeringWheel __instance)
            {
                PatchProfiler.Begin("SteeringWheel.ExtraLateUpdate");

                if (!Plugin.IsMultiplayer)
                {
                    PatchProfiler.End("SteeringWheel.ExtraLateUpdate");
                    return true;  // Let original run
                }
                if (Plugin.IsHost)
                {
                    PatchProfiler.End("SteeringWheel.ExtraLateUpdate");
                    return true;  // Host uses normal logic
                }

                // Guest: intercept input and send to host instead of applying locally
                var stickyClickedBy = StickyClickedByRef(__instance);
                bool isClicked = IsClickedRef(__instance);
                var isClickedBy = IsClickedByRef(__instance);
                var rotHandle = RotHandleRef(__instance);
                float inputMult = InputMultRef(__instance);
                bool isLocked = LockedRef(__instance);

                // (v0.7.0) A grab that did not go through the game's click (a VR hand). Its turn is taken every
                // frame whether or not it is used, so nothing builds up behind a lock or a denial.
                bool external = Compat.ExternalGrabs.Grabbed(__instance);
                float externalDelta = external ? Compat.ExternalGrabs.WheelDelta(__instance) : 0f;

                bool isSteering = stickyClickedBy != null || isClicked || (rotHandle != null && rotHandle.IsGrabbed()) || external;

                // (v0.3.0) LET-GO HANDOFF. HelmInput rides an UNRELIABLE channel, so if the last packet of a
                // turn is the one that drops, the host finishes holding an angle one input short of ours -
                // and half a second later SweepStaleHelmLeases sends that slightly-stale value back as a
                // reliable terminal, which we apply. That is the small correction still visible after the
                // host stopped integrating deltas: no longer accumulated drift, just the final packet.
                // One reliable absolute at the moment the wheel is released closes it.
                //
                // ONLY IF WE ACTUALLY STEERED. This edge sits outside the isSteering block, outside the
                // !isLocked gate and outside the "did the input move" gate, so without the latch it also
                // fires for a bare click on a wheel nobody turned. That is not harmless: while a guest is
                // grabbing, the prefix skips vanilla's ExtraLateUpdate and OnRemoteHelmChanged drops
                // non-final HelmState for the grabbed wheel, so currentInput is frozen at whatever the last
                // non-grabbing frame left it - and on a boat the host is not aboard, that value has been
                // free-running under the local rudder's centering force. Shipping it made the host's rudder
                // jump to a passenger's stale local angle, and it also took the helm lease away from
                // whoever was really steering for up to half a second.
                if (_wasSteeringWheel != null && _wasSteeringWheel == __instance && !isSteering)
                {
                    bool drove = _drovePredictedWheel;
                    _drovePredictedWheel = false;
                    _wasSteeringWheel = null;
                    if (drove)
                    {
                        var releasedBoat = __instance.GetComponentInParent<SaveableObject>();
                        if (releasedBoat != null)
                        {
                            ControlSyncManager.Instance?.SendFinalHelmAbsolute(
                                releasedBoat.gameObject.name, __instance.currentInput);
                        }
                    }
                }
                if (isSteering)
                {
                    // A grab of a DIFFERENT wheel starts clean. Without this, a latch left set by a grab
                    // that never reached its falling edge (the boat or the wheel was destroyed underneath
                    // it, so the == test below can no longer match) would carry into the next wheel and
                    // report an angle that grab never produced.
                    if (_wasSteeringWheel != __instance) _drovePredictedWheel = false;
                    _wasSteeringWheel = __instance;
                }

                if (isSteering)
                {
                    // Check for lock toggle (right-click / AltButtonDown)
                    bool altPressed = false;
                    if (stickyClickedBy != null)
                    {
                        altPressed = stickyClickedBy.AltButtonDown();
                    }
                    else if (isClicked && Settings.steeringWithMouse && isClickedBy != null)
                    {
                        altPressed = isClickedBy.pointer.AltButtonDown();
                    }

                    if (altPressed)
                    {
                        var boat = __instance.GetComponentInParent<SaveableObject>();
                        if (boat != null)
                        {
                            // Send lock toggle request to host
                            ControlSyncManager.Instance?.OnLocalHelmLockToggle(boat.gameObject.name);
                            VerboseLogger.ControlLocal($"Guest helm lock toggle request sent, boat={boat.gameObject.name}");

                            // If locking, release the player from helm (same as game's Lock() does)
                            bool wasLocked = isLocked;
                            if (!wasLocked && stickyClickedBy != null)
                            {
                                // Call UnStickyClick to release player
                                __instance.UnStickyClick();
                            }
                        }
                        // (v0.2.34) Re-read the lock AFTER the toggle so a lock-request frame doesn't leak one
                        // frame of steering input through the !isLocked gate below on the stale pre-toggle value.
                        isLocked = LockedRef(__instance);
                    }

                    // Only process steering input if not locked
                    if (!isLocked)
                    {
                        float inputDelta = 0f;

                        if (stickyClickedBy != null)
                        {
                            // Keyboard steering mode
                            var keyboardDelta = stickyClickedBy.movement.GetKeyboardDelta();
                            inputDelta = keyboardDelta.x * inputMult * 0.1f;
                        }
                        else if (isClicked && Settings.steeringWithMouse && isClickedBy != null)
                        {
                            // Mouse steering mode
                            var deltaRot = isClickedBy.GetDeltaRotation();
                            inputDelta = deltaRot.z * inputMult;
                        }
                        else if (external)
                        {
                            // Already in degrees of wheel, the way the mod would have added it itself.
                            inputDelta = externalDelta;
                        }

                        if (Mathf.Abs(inputDelta) > 0.0001f)
                        {
                            var boat = __instance.GetComponentInParent<SaveableObject>();
                            if (boat != null)
                            {
                                // (v0.3.0) PREDICT FIRST, THEN SEND. The send used to come before the local
                                // prediction, which was fine while the packet carried only a delta but is not
                                // now that it carries the resulting angle - sending first would report the
                                // angle from BEFORE this frame's turn, so the host would always trail the
                                // helmsman by one input.
                                //
                                // C2: predict locally ONLY if the host hasn't denied us. A guest grabbing a wheel
                                // another crew member is steering gets a HelmDenied; while denied we must NOT
                                // predict (OnRemoteHelmChanged drives currentInput from the authoritative state so
                                // our wheel follows the real rudder), but we still SEND below regardless so the
                                // host can grant us the lease the instant the current holder releases.
                                if (ControlSyncManager.Instance?.IsHelmDenied(boat.gameObject.name) != true)
                                {
                                    // Apply locally for prediction (host will correct via sync)
                                    __instance.currentInput += inputDelta;
                                    // This grab has now produced an angle of our own, so the release edge
                                    // above may report it.
                                    _drovePredictedWheel = true;

                                    // Clamp to rotation limits
                                    float rotationAngleLimit = RotationAngleLimitRef(__instance);
                                    if (__instance.currentInput > rotationAngleLimit)
                                        __instance.currentInput = rotationAngleLimit;
                                    if (__instance.currentInput < -rotationAngleLimit)
                                        __instance.currentInput = -rotationAngleLimit;

                                    // Set HingeJoint spring target - physics will smooth the movement
                                    // Game's ExtraLateUpdate will read rudder.currentAngle and set wheel visual
                                    if (__instance.attachedRudder != null)
                                    {
                                        float rudderAngle = __instance.currentInput / __instance.gearRatio;
                                        var spring = __instance.attachedRudder.spring;
                                        spring.targetPosition = __instance.attachedRudder.limits.max * (__instance.currentInput / rotationAngleLimit);
                                        __instance.attachedRudder.spring = spring;

                                        // The spring target alone only animates the wheel - the
                                        // rudder hinge relaxes back to center on the guest, so the boat never
                                        // actually turns (BoatSyncManager only soft-nudges rotation). Mirror the
                                        // HOST apply path (ControlSyncManager.OnRemoteHelmInput ~741-746): drive
                                        // the rudder transform + Rudder.currentAngle DIRECTLY. Rudder.FixedUpdate
                                        // reads currentAngle to AddRelativeTorque on the ship rigidbody, so the
                                        // guest's own boat physically rotates from its own steering. Guest-MP-only
                                        // (this whole branch is gated !IsHost above); solo/host are unchanged.
                                        var rudder = __instance.attachedRudder.GetComponent<Rudder>();
                                        if (rudder != null)
                                        {
                                            var euler = rudder.transform.localEulerAngles;
                                            rudder.transform.localEulerAngles = new Vector3(euler.x, rudderAngle, euler.z);
                                            rudder.currentAngle = rudderAngle;
                                        }
                                    }

                                    VerboseLogger.ControlLocal($"Guest helm input: delta={inputDelta:F3}, newInput={__instance.currentInput:F1}");
                                }

                                // Report the angle we ended up at, not the one we started from. While we hold
                                // the lease the host adopts this outright, so it must be what this machine is
                                // showing. Sent even while DENIED - the absolute is ignored in that case (our
                                // wheel is following the host's), but the packet is still what asks for the
                                // lease when the current holder lets go.
                                ControlSyncManager.Instance?.OnLocalHelmInput(
                                    boat.gameObject.name, inputDelta, __instance.currentInput);
                            }
                        }
                    }

                    // Update wheel visual ourselves since we skip original ExtraLateUpdate
                    // Wheel visual is code-driven (not physics), so we must set it explicitly
                    __instance.transform.localEulerAngles = new Vector3(__instance.currentInput, 0f, 0f);

                    // Skip original - we handled input and wheel visual above
                    PatchProfiler.End("SteeringWheel.ExtraLateUpdate");
                    return false;
                }

                // Not steering - let original ExtraLateUpdate run
                // It will read rudder.currentAngle (from physics) and update wheel visual smoothly
                PatchProfiler.End("SteeringWheel.ExtraLateUpdate");
                return true;
            }
        }

        /// <summary>
        /// (v0.2.34, GAP B) Guest click-to-unlock sync. Vanilla GPButtonSteeringWheel.OnActivate calls the
        /// private Unlock() when a LOCKED wheel is clicked, clearing the LOCAL locked flag with no packet ->
        /// the host kept the wheel locked and the guest's steering stayed gated behind the stale lock (a
        /// confirmed cause of the stuck-rudder report). Route the guest's vanilla unlock through the absolute
        /// HelmLock sync. Guest-only: the host's own unlock is caught by the lock poll in
        /// ControlSyncManager.PollBoatControls; remote applies set the field directly (never via Unlock), so
        /// there is no echo loop, and the mod's own alt-toggle sets the field directly too (not via Unlock),
        /// so this fires ONLY for the genuine vanilla click-to-unlock.
        /// </summary>
        /// <summary>
        /// (v0.7.0) The same for a guest's vanilla Lock(). On a monitor a guest never reaches it (the guest
        /// wheel patch handles the lock key itself and sets the field directly), but a VR mod locks the wheel
        /// by calling the game's ToggleLock, which would lock it on this machine only.
        /// </summary>
        [HarmonyPatch(typeof(GPButtonSteeringWheel), "Lock")]
        public static class SteeringWheelLockGuestPatch
        {
            [HarmonyPostfix]
            public static void Postfix(GPButtonSteeringWheel __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return;
                if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var boat = __instance.GetComponentInParent<SaveableObject>();
                if (boat != null)
                    ControlSyncManager.Instance?.OnLocalHelmVanillaLock(boat.gameObject.name);
            }
        }

        [HarmonyPatch(typeof(GPButtonSteeringWheel), "Unlock")]
        public static class SteeringWheelUnlockGuestPatch
        {
            [HarmonyPostfix]
            public static void Postfix(GPButtonSteeringWheel __instance)
            {
                if (!Plugin.IsMultiplayer || Plugin.IsHost) return;
                if (ControlSyncManager.Instance?.IsApplyingRemoteState == true) return;

                var boat = __instance.GetComponentInParent<SaveableObject>();
                if (boat != null)
                    ControlSyncManager.Instance?.OnLocalHelmClickUnlock(boat.gameObject.name);
            }
        }

    }
}
