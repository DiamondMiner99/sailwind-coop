using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SailwindCoop.Sync;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Hand Over Hand (DiamondMiner99, com.diamondminer99.handoverhand) hauls a winch's rope by hand. Most of it needs
    /// nothing from co-op: a hold clicks its winch for as long as it lasts, so the rope it moves is sent like a winch
    /// worked with the mouse, and the crew sees the player's body haul through Sailwind Player Model (ControlUseSync).
    ///
    /// One rope it moves has no winch clicked: a brace or jib sheet cast off with right click is paid out by hauling the
    /// other rope of its sail, while only the held rope's winch is clicked. ControlSyncManager sends a rope only while
    /// the local player works it, so the cast off rope moved on the hauling machine alone. This module asks the mod
    /// which ropes its hold moves (HandOverHandApi.MovesRope), and those count as worked. The mod counts the held rope for
    /// the whole hold and the cast off one while hauling pays it out, each for a third of a second after, so the last of
    /// the hauling goes out before the settle terminal, which sends the length as last sent while worked.
    ///
    /// How the rope past a winch rests (a coil hung on it, or the rope lying on the deck where it was let go, a coil
    /// dropped along it) is the mod's own, drawn on each machine. When the local player's let go or coil lays a rope a
    /// new way, the mod says so once it rests (HandOverHandApi.TakeRopeLayChanges), and this sends the mod's own
    /// description of it (GetRopeLay) to the crew, who lay theirs the same (SetRopeLay). The last lay of each rope is
    /// kept: the host passes them all to a crewmate who joins, and one for a boat not streamed in yet is laid once it is.
    /// While a crewmate holds a rope,
    /// each machine draws it in their hands itself, from where Sailwind Player Model poses them (the mod's
    /// ShowCrewHold), with nothing sent for it. A rope cast off is cast off on that player's machine only. No join gate:
    /// a crew can mix machines with and without it. Read at 0.1.0.
    /// </summary>
    public sealed class HandOverHandCompat : CompatModule
    {
        public override byte Id => 15;
        public override string Name => "Hand Over Hand";
        public override string Guid => "com.diamondminer99.handoverhand";
        protected override string Summary => "A cast off brace or sheet paid out by hauling its pair, and how ropes are " +
                                              "coiled or left lying, are shared with the crew.";

        // How a rope past a winch rests, as the mod writes it: boat name, the winch's index among the boat's winches,
        // byte count, bytes. A guest sends it to the host, which passes it on.
        private const byte KindRopeLay = 1;
        private const int MostLayBytes = 60000;

        private static HandOverHandCompat _self;
        private Func<RopeController, bool> _moves;
        private Action<List<GPButtonRopeWinch>> _takeLays;
        private Func<GPButtonRopeWinch, byte[]> _getLay;
        private Func<GPButtonRopeWinch, byte[], bool> _setLay;
        private readonly List<GPButtonRopeWinch> _laid = new List<GPButtonRopeWinch>();

        // The last lay of each rope sent or received this session, by boat name and winch index: the host passes them all
        // to a crewmate who joins (ResyncTo), and one for a boat not streamed in here, or a rope not drawn here yet, is laid
        // once it is (Tick), for a while.
        private sealed class KnownLay
        {
            public string Boat;
            public int Index;
            public byte[] Lay;
            public bool Laid;
            public float Since;
        }
        private readonly Dictionary<string, KnownLay> _known = new Dictionary<string, KnownLay>();
        private float _nextRetry;
        private const float RetrySeconds = 2f;
        private const float RetryFor = 600f;

        protected override bool Resolve()
        {
            _self = this;
            var api = ModAssembly?.GetType("SailwindHandOverHand.HandOverHandApi", false);
            var method = api?.GetMethod("MovesRope", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(RopeController) }, null);
            if (method == null || method.ReturnType != typeof(bool))
            {
                Plugin.Log.LogWarning($"{Tag} v{Version} has no MovesRope: an older Hand Over Hand. Update Hand Over Hand " +
                                      "for a cast off rope it pays out to reach the crew.");
                return false;
            }
            _moves = (Func<RopeController, bool>)Delegate.CreateDelegate(typeof(Func<RopeController, bool>), method, false);
            if (_moves == null) return false;

            // How ropes rest, from Hand Over Hand 0.1.0 with API version 4; without it, only the cast off rope is shared.
            const BindingFlags pub = BindingFlags.Public | BindingFlags.Static;
            var take = api.GetMethod("TakeRopeLayChanges", pub, null, new[] { typeof(List<GPButtonRopeWinch>) }, null);
            var get = api.GetMethod("GetRopeLay", pub, null, new[] { typeof(GPButtonRopeWinch) }, null);
            var set = api.GetMethod("SetRopeLay", pub, null, new[] { typeof(GPButtonRopeWinch), typeof(byte[]) }, null);
            if (take != null && get != null && get.ReturnType == typeof(byte[]) && set != null && set.ReturnType == typeof(bool))
            {
                _takeLays = (Action<List<GPButtonRopeWinch>>)Delegate.CreateDelegate(typeof(Action<List<GPButtonRopeWinch>>), take, false);
                _getLay = (Func<GPButtonRopeWinch, byte[]>)Delegate.CreateDelegate(typeof(Func<GPButtonRopeWinch, byte[]>), get, false);
                _setLay = (Func<GPButtonRopeWinch, byte[], bool>)Delegate.CreateDelegate(typeof(Func<GPButtonRopeWinch, byte[], bool>), set, false);
            }
            if (_takeLays == null || _getLay == null || _setLay == null)
            {
                _takeLays = null;
                _getLay = null;
                _setLay = null;
                Plugin.Log.LogInfo($"{Tag} v{Version} does not share how ropes are coiled or left lying: an older Hand Over Hand.");
            }
            return true;
        }

        public override void Reset()
        {
            _laid.Clear();
            _known.Clear();
            _nextRetry = 0f;
        }

        /// <summary>Host: a crewmate who just joined gets every rope's last lay.</summary>
        public override void ResyncTo(SteamId peer)
        {
            if (!InSession || !IsHost || _known.Count == 0) return;
            foreach (var known in _known.Values)
            {
                var k = known;
                SendTo(peer, KindRopeLay, w => WriteLay(w, k.Boat, k.Index, k.Lay));
            }
            Verbose("RESYNC", $"{_known.Count} rope lays to a joining crewmate");
        }

        private KnownLay Remember(string boatName, int index, byte[] lay, bool laid)
        {
            string key = boatName + "#" + index;
            KnownLay known;
            if (!_known.TryGetValue(key, out known)) _known[key] = known = new KnownLay { Boat = boatName, Index = index };
            known.Lay = lay;
            known.Laid = laid;
            known.Since = Time.realtimeSinceStartup;
            return known;
        }

        /// <summary>Lays a rope as a crewmate has it, once its boat is streamed in here and the mod takes it.</summary>
        private void TryLay(KnownLay known)
        {
            if (_setLay == null || known.Laid) return;
            var boat = BoatUtility.FindBoatByName(known.Boat);
            if (boat == null) return;   // not streamed in here yet
            var winches = boat.GetComponentsInChildren<GPButtonRopeWinch>(true);
            if (known.Index >= winches.Length || winches[known.Index] == null) return;
            try
            {
                known.Laid = _setLay(winches[known.Index], known.Lay);
                Verbose("LAY", $"winch {known.Index} on {known.Boat}: {(known.Laid ? "laid" : "not yet (held, coiled or not drawn here)")}");
            }
            catch (Exception e)
            {
                StopLays("laying a rope as a crewmate has it threw: " + e.GetBaseException().Message);
            }
        }

        /// <summary>Ropes the local player laid a new way, now resting, go out to the crew.</summary>
        public override void Tick()
        {
            if (!InSession || _takeLays == null) return;
            _laid.Clear();
            try
            {
                _takeLays(_laid);
                foreach (var winch in _laid)
                {
                    if (winch == null) continue;
                    string boatName;
                    int index;
                    if (!Identify(winch, out boatName, out index)) continue;
                    byte[] lay = _getLay(winch);
                    if (lay == null || lay.Length == 0 || lay.Length > MostLayBytes) continue;
                    SendToAll(KindRopeLay, w => WriteLay(w, boatName, index, lay));
                    Remember(boatName, index, lay, true);
                    Verbose("SEND", $"rope lay for winch {index} on {boatName}, {lay.Length} bytes");
                }
            }
            catch (Exception e)
            {
                StopLays("sending how a rope lies threw: " + e.GetBaseException().Message);
            }
            finally
            {
                _laid.Clear();
            }
            // Lays for boats or ropes not here when they came: tried again now and then, for a while.
            if (_setLay == null || Time.realtimeSinceStartup < _nextRetry) return;
            _nextRetry = Time.realtimeSinceStartup + RetrySeconds;
            foreach (var known in _known.Values)
                if (!known.Laid && Time.realtimeSinceStartup - known.Since < RetryFor) TryLay(known);
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind != KindRopeLay) return;
            string boatName = reader.ReadString();
            int index = reader.ReadUInt16();
            int count = reader.ReadInt32();
            if (count <= 0 || count > MostLayBytes) throw new InvalidDataException($"rope lay of {count} bytes");
            byte[] lay = reader.ReadBytes(count);
            if (lay.Length != count) throw new InvalidDataException("rope lay cut short");
            if (IsHost) SendToAllExcept(sender, KindRopeLay, w => WriteLay(w, boatName, index, lay));
            TryLay(Remember(boatName, index, lay, false));
        }

        private static void WriteLay(BinaryWriter w, string boatName, int index, byte[] lay)
        {
            w.Write(boatName ?? "");
            w.Write((ushort)Math.Max(0, Math.Min(index, ushort.MaxValue)));
            w.Write(lay.Length);
            w.Write(lay);
        }

        /// <summary>A winch as its boat's root name and its index among that boat's winches (as ControlUseSync names it).</summary>
        private static bool Identify(GPButtonRopeWinch winch, out string boatName, out int index)
        {
            boatName = "";
            index = -1;
            var boat = winch.GetComponentInParent<SaveableObject>();
            if (boat == null) return false;
            var all = boat.GetComponentsInChildren<GPButtonRopeWinch>(true);
            for (int i = 0; i < all.Length; i++)
                if (all[i] == winch) index = i;
            if (index < 0 || index > ushort.MaxValue) return false;
            boatName = boat.gameObject.name;
            return true;
        }

        /// <summary>Stops sharing how ropes lie for the session, leaving the cast off rope shared.</summary>
        private void StopLays(string why)
        {
            if (_takeLays == null && _setLay == null) return;
            _takeLays = null;
            _getLay = null;
            _setLay = null;
            Plugin.Log.LogWarning($"{Tag} Sharing how ropes lie switched off: {why}");
        }

        /// <summary>
        /// Whether the local player moves this rope with Hand Over Hand now (the held rope, or the cast off one its
        /// hauling pays out). False without the mod, with this module off, or if asking throws.
        /// </summary>
        public static bool MovesRope(RopeController rope)
        {
            var self = _self;
            if (self == null || !self.Enabled || self._moves == null || rope == null) return false;
            try
            {
                return self._moves(rope);
            }
            catch (Exception e)
            {
                self.Disable("MovesRope threw: " + e.GetBaseException().Message);
                return false;
            }
        }
    }
}
