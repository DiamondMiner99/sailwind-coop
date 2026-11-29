using System;
using System.IO;
using System.Reflection;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Ship Shuffle (Skeptic043, com.skeptic043.sailwind.shipshuffle) moves each for-sale boat to a shuffled port
    /// when a new game starts. The result is one text record in GameState.modData, and the mod's own load step
    /// puts every boat back on its recorded berth from it.
    ///
    /// A guest joins on its own stand-in save, which has no record or another world's, so its for-sale boats sat
    /// at the stock berths or at someone else's shuffle. The host's record is sent to each joiner, and again when
    /// it changes (the mod moves a boat to another berth at the same port when loaded scenery blocks the first
    /// one). The guest writes it into its own modData and runs the mod's own load step, so the berth, the dock
    /// lines and the offshore hold are the mod's work on both machines.
    ///
    /// A bought boat lets go of its berth by itself on every machine: the mod's hold and its placement guard both
    /// stop when the boat reads as purchased, which co-op's ownership sync sets.
    ///
    /// From 1.0.4 the mod can also give boats missing from a save's roster a berth of their own on load
    /// ("Shuffle newly added boats"), and writes those berths into the same record. The host's record already
    /// holds the host's picks, so a guest drops its own roster before applying the host's: the mod then records
    /// this machine's boats as the roster and finds none new, and does not pick berths of its own.
    ///
    /// Join gate segment SS=version, since a machine without the mod would leave the boats at the stock berths.
    /// Read at 1.0.4.
    /// </summary>
    public sealed class ShipShuffleCompat : CompatModule
    {
        public override byte Id => 8;
        public override string Name => "Ship Shuffle";
        public override string Guid => "com.skeptic043.sailwind.shipshuffle";
        protected override string Summary => "Guests get the host's shuffled boat berths.";
        public override string SegmentKey => "SS";
        public override string Segment => "SS=" + Version;

        private const byte KindAssignment = 0;
        private const int MaxText = 64 * 1024;

        private MethodInfo _cancel, _applyStored;
        private string _key = "ShipShuffle";
        private string _rosterKey;   // null before 1.0.4

        private string _sent;        // host: last record sent
        private string _applied;     // guest: last record applied
        private string _waiting;     // guest: received while the world was not ready
        private float _nextPoll;

        protected override bool Resolve()
        {
            const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var lifecycle = ModAssembly.GetType("ShipShuffle.Lifecycle");
            var store = ModAssembly.GetType("ShipShuffle.AssignmentStore");
            if (lifecycle == null || store == null) return false;
            _cancel = lifecycle.GetMethod("Cancel", Any, null, Type.EmptyTypes, null);
            _applyStored = lifecycle.GetMethod("ApplyStored", Any, null, Type.EmptyTypes, null);
            var key = store.GetField("Key", Any);
            if (key != null && key.IsLiteral && key.GetRawConstantValue() is string k && k.Length > 0) _key = k;
            var roster = store.GetField("RosterKey", Any);
            if (roster != null && roster.IsLiteral && roster.GetRawConstantValue() is string r && r.Length > 0) _rosterKey = r;
            return _cancel != null && _applyStored != null && key != null;
        }

        private string HostText()
        {
            if (GameState.modData == null) return "";
            return GameState.modData.TryGetValue(_key, out string text) && text != null ? text : "";
        }

        public override void Tick()
        {
            if (!InSession) return;
            float now = Time.unscaledTime;
            if (now < _nextPoll) return;
            _nextPoll = now + 2f;

            if (IsHost)
            {
                if (!GameState.playing || GameState.currentlyLoading) return;
                string text = HostText();
                if (_sent == null) { _sent = text; return; }
                if (text == _sent || text.Length > MaxText) return;
                _sent = text;
                SendToAll(KindAssignment, w => w.Write(text));
                Verbose("SEND", $"boat berths changed ({text.Length} chars)");
                return;
            }
            if (_waiting != null) TryApply();
        }

        public override void ResyncTo(SteamId peer)
        {
            string text = HostText();
            if (text.Length > MaxText) return;
            _sent = text;
            SendTo(peer, KindAssignment, w => w.Write(text));
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind != KindAssignment || IsHost) return;
            string text = reader.ReadString();
            if (text.Length > MaxText) return;
            _waiting = text;
            TryApply();
        }

        private void TryApply()
        {
            if (!GameState.playing || GameState.currentlyLoading || GameState.modData == null) return;
            string text = _waiting;
            _waiting = null;
            if (text == _applied) return;
            _applied = text;

            _cancel.Invoke(null, null);   // lets go of whatever this machine's own load placed
            if (text.Length == 0)
            {
                // The host's world has no shuffle. This machine's boats stay where its own load left them, and
                // the host's boat positions take over from there.
                GameState.modData.Remove(_key);
                Verbose("APPLY", "the host has no shuffled berths");
                return;
            }
            GameState.modData[_key] = text;
            if (_rosterKey != null) GameState.modData.Remove(_rosterKey);
            _applyStored.Invoke(null, null);
            Plugin.Log.LogInfo($"{Tag} Applied the host's boat berths.");
        }

        public override void Reset()
        {
            _sent = null;
            _applied = null;
            _waiting = null;
        }
    }
}
