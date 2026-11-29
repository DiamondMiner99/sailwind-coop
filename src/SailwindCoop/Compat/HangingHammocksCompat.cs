using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Hanging Hammocks (FluffyJesus, fluffyjesus.sailwind.hanginghammock) adds a hammock item that hangs from a
    /// ceiling, from surfaces around it or from Tent and Plank's wood poles, with an adjustable height. The item
    /// itself travels by item sync. Its hung state does not: the mod sets ShipItem.nailed itself (no hammer, so
    /// co-op's nail sync never sees it), moves the item to its hanging place, and keeps the rope length, the kind
    /// of support and the hook points as one string in modData under the item's instance id.
    ///
    /// That string is the whole hung state, and the mod already knows how to hang a hammock from it (its restore
    /// after a load). So the machine that hangs, lowers, raises or takes down a hammock sends the string and the
    /// item's resting pose; the host passes it on; a receiver puts the item there, nails it, writes the string and
    /// runs the mod's own restore. Both machines then use the same hook points instead of each searching for its
    /// own. A joiner gets every hung hammock.
    ///
    /// The swing is a local visual driven by the boat's motion. It is a base game bed for sleeping, so the crew
    /// sleep rules apply as they are. The item needs the same prefab slot on both ends, which the item list
    /// segment of the join gate covers. Read at 1.2.0.
    /// </summary>
    public sealed class HangingHammocksCompat : CompatModule
    {
        public override byte Id => 5;
        public override string Name => "Hanging Hammocks";
        public override string Guid => "fluffyjesus.sailwind.hanginghammock";
        protected override string Summary => "A hung hammock hangs in the same place, at the same height, for the whole crew.";

        private const byte KindState = 0;
        private const byte KindAll = 1;       // host -> joiner: the count, then that many states

        private Type _hangerType;
        private PropertyInfo _isHung;
        private MethodInfo _unhang, _tryRestore, _ensureTwin;
        private FieldInfo _twin, _body, _aliveTime;
        private string _keyPrefix = "HangingHammock.";

        private struct Hung
        {
            public int Id;
            public bool IsHung;
            public string Saved;
            public Vector3 Pos;
            public Quaternion Rot;

            public bool Same(Hung o)
            {
                if (IsHung != o.IsHung) return false;
                if (!IsHung) return true;
                return Saved == o.Saved && (Pos - o.Pos).sqrMagnitude < 0.0001f && Quaternion.Angle(Rot, o.Rot) < 0.5f;
            }
        }

        private readonly Dictionary<int, Hung> _synced = new Dictionary<int, Hung>();
        // Received for a hammock that does not exist here yet, or has not finished starting.
        private readonly Dictionary<int, Hung> _waiting = new Dictionary<int, Hung>();
        private readonly Dictionary<int, float> _waitingSince = new Dictionary<int, float>();
        private Component[] _hangers = new Component[0];
        private float _nextScan, _nextRefresh;
        // Guest: the host's list has arrived. Until then this machine's hammocks are whatever its own save
        // hung, in another world, and must not be sent to the crew as if a player had just hung them.
        private bool _baselined;

        protected override bool Resolve()
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            _hangerType = ModAssembly.GetType("HangingHammock.HammockHanger");
            if (_hangerType == null) return false;
            _isHung = _hangerType.GetProperty("IsHung", Any);
            _unhang = _hangerType.GetMethod("Unhang", Any, null, Type.EmptyTypes, null);
            _tryRestore = _hangerType.GetMethod("TryRestore", Any, null, Type.EmptyTypes, null);
            _ensureTwin = _hangerType.GetMethod("EnsureTwin", Any, null, Type.EmptyTypes, null);
            _twin = _hangerType.GetField("twin", Any);
            _body = _hangerType.GetField("body", Any);
            _aliveTime = _hangerType.GetField("aliveTime", Any);
            var prefix = _hangerType.GetField("KeyPrefix", Any);
            if (prefix != null && prefix.IsLiteral && prefix.GetRawConstantValue() is string p && p.Length > 0) _keyPrefix = p;

            return _isHung != null && _unhang != null && _tryRestore != null && _ensureTwin != null && _twin != null &&
                   _body != null && _aliveTime != null && prefix != null &&
                   _twin.FieldType == typeof(Transform) && _ensureTwin.ReturnType == typeof(bool);
        }

        private static int IdOf(Component hanger)
        {
            var sp = hanger != null ? hanger.GetComponent<SaveablePrefab>() : null;
            return sp != null ? sp.instanceId : 0;
        }

        private bool Read(Component hanger, int id, out Hung state)
        {
            state = new Hung { Id = id };
            if (!(bool)_isHung.GetValue(hanger, null)) return true;
            var twin = _twin.GetValue(hanger) as Transform;
            if (twin == null || GameState.modData == null) return false;
            if (!GameState.modData.TryGetValue(_keyPrefix + id, out string saved) || string.IsNullOrEmpty(saved)) return false;
            state.IsHung = true;
            state.Saved = saved;
            state.Pos = twin.localPosition;
            state.Rot = twin.localRotation;
            return true;
        }

        public override void Tick()
        {
            if (!InSession) return;
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + 0.5f;
            if (now >= _nextRefresh)
            {
                _nextRefresh = now + 1f;
                var found = UnityEngine.Object.FindObjectsOfType(_hangerType);
                _hangers = new Component[found.Length];
                for (int i = 0; i < found.Length; i++) _hangers[i] = found[i] as Component;
            }

            ApplyWaiting(now);
            if (!IsHost && !_baselined) return;

            foreach (var hanger in _hangers)
            {
                if (hanger == null) continue;
                int id = IdOf(hanger);
                if (id <= 0 || _waiting.ContainsKey(id)) continue;
                var item = hanger.GetComponent<ShipItem>();
                if (item == null || !item.sold) continue;
                if (!Read(hanger, id, out var state)) continue;
                _synced.TryGetValue(id, out var last);   // none yet reads as not hung
                if (state.Same(last)) continue;
                _synced[id] = state;
                SendToAll(KindState, w => Write(w, state));
                Verbose("SEND", $"hammock {id} {(state.IsHung ? "hung: " + state.Saved : "taken down")}");
            }
        }

        public override void ResyncTo(SteamId peer)
        {
            var all = new List<Hung>();
            foreach (var found in UnityEngine.Object.FindObjectsOfType(_hangerType))
            {
                var hanger = found as Component;
                int id = IdOf(hanger);
                if (id <= 0 || !Read(hanger, id, out var state) || !state.IsHung) continue;
                all.Add(state);
            }
            SendTo(peer, KindAll, w =>
            {
                w.Write(all.Count);
                foreach (var state in all) Write(w, state);
            });
        }

        private static void Write(BinaryWriter w, Hung s)
        {
            w.Write(s.Id);
            w.Write(s.IsHung);
            if (!s.IsHung) return;
            w.Write(s.Saved ?? "");
            w.Write(s.Pos.x); w.Write(s.Pos.y); w.Write(s.Pos.z);
            w.Write(s.Rot.x); w.Write(s.Rot.y); w.Write(s.Rot.z); w.Write(s.Rot.w);
        }

        private static Hung ReadState(BinaryReader r)
        {
            var s = new Hung { Id = r.ReadInt32(), IsHung = r.ReadBoolean() };
            if (!s.IsHung) return s;
            s.Saved = r.ReadString();
            s.Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            s.Rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            return s;
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind == KindState)
            {
                var state = ReadState(reader);
                if (IsHost) SendToAllExcept(sender, KindState, w => Write(w, state));
                Receive(state);
            }
            else if (kind == KindAll && !IsHost)
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > 1024) throw new InvalidDataException($"hammock count {count}");
                var hungOnHost = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var state = ReadState(reader);
                    hungOnHost.Add(state.Id);
                    Receive(state);
                }
                TakeDownOwn(hungOnHost);
                _baselined = true;
            }
        }

        /// <summary>
        /// Guest, on the host's list: anything hung here that the host did not name was hung by this machine's
        /// own save, whose saved strings can share an id with one of the host's hammocks.
        /// </summary>
        private void TakeDownOwn(HashSet<int> hungOnHost)
        {
            if (GameState.modData != null)
            {
                List<string> stale = null;
                foreach (var key in GameState.modData.Keys)
                {
                    if (!key.StartsWith(_keyPrefix, StringComparison.Ordinal)) continue;
                    if (int.TryParse(key.Substring(_keyPrefix.Length), out int id) && hungOnHost.Contains(id)) continue;
                    (stale ?? (stale = new List<string>())).Add(key);
                }
                if (stale != null) foreach (var key in stale) GameState.modData.Remove(key);
            }
            foreach (var found in UnityEngine.Object.FindObjectsOfType(_hangerType))
            {
                var hanger = found as Component;
                int id = IdOf(hanger);
                if (id <= 0 || hungOnHost.Contains(id)) continue;
                if ((bool)_isHung.GetValue(hanger, null)) Receive(new Hung { Id = id });
            }
        }

        private void Receive(Hung state)
        {
            if (state.Id <= 0) return;
            if (state.IsHung && (string.IsNullOrEmpty(state.Saved) || state.Saved.Length > 512)) return;
            _synced[state.Id] = state;
            _waiting[state.Id] = state;
            _waitingSince[state.Id] = Time.unscaledTime;
            ApplyWaiting(Time.unscaledTime);
        }

        private void ApplyWaiting(float now)
        {
            if (_waiting.Count == 0) return;
            List<int> done = null;
            foreach (var kvp in _waiting)
            {
                bool applied = TryApply(kvp.Value);
                // A hammock that never shows up here (sold, destroyed, on a boat this machine has not loaded) is
                // dropped after a while; the join resync or the next change brings it back.
                if (applied || now - _waitingSince[kvp.Key] > 60f) (done ?? (done = new List<int>())).Add(kvp.Key);
            }
            if (done == null) return;
            foreach (int id in done) { _waiting.Remove(id); _waitingSince.Remove(id); }
        }

        private bool TryApply(Hung state)
        {
            var item = Sync.ItemSyncManager.FindItemByInstanceId(state.Id);
            if (item == null) return false;
            var hanger = item.GetComponent(_hangerType);
            if (hanger == null) return true;   // not a hammock here; nothing to do
            if (item.held != null) return true; // in this player's hands: their own change is on its way

            // The mod's own restore waits a second after the item appears, and needs its physics twin.
            if ((float)_aliveTime.GetValue(hanger) < 1f || GameState.currentlyLoading) return false;
            if (!(bool)_ensureTwin.Invoke(hanger, null)) return false;

            bool wasHung = (bool)_isHung.GetValue(hanger, null);
            if (wasHung) _unhang.Invoke(hanger, null);   // also clears the saved string
            if (!state.IsHung)
            {
                item.nailed = false;
                Verbose("APPLY", $"hammock {state.Id} taken down");
                return true;
            }

            var twin = _twin.GetValue(hanger) as Transform;
            if (twin == null || GameState.modData == null) return false;
            twin.localPosition = state.Pos;
            twin.localRotation = state.Rot;
            if (_body.GetValue(hanger) is Rigidbody body && body != null)
            {
                if (!body.isKinematic) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
                body.position = twin.position;
                body.rotation = twin.rotation;
            }
            item.nailed = true;   // the restore drops a saved string for an item that is not nailed
            GameState.modData[_keyPrefix + state.Id] = state.Saved;
            _tryRestore.Invoke(hanger, null);
            bool hung = (bool)_isHung.GetValue(hanger, null);
            if (!hung)
            {
                item.nailed = false;
                // Recorded as not hung here, or the next scan would read "taken down" as this player's change
                // and take it down for everyone.
                _synced[state.Id] = new Hung { Id = state.Id };
            }
            Verbose("APPLY", $"hammock {state.Id} {(hung ? "hung" : "could not be hung here")}: {state.Saved}");
            return true;
        }

        public override void Reset()
        {
            _synced.Clear();
            _waiting.Clear();
            _waitingSince.Clear();
            _hangers = new Component[0];
            _baselined = false;
        }
    }
}
