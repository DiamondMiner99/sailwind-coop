using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Sailor's Keepsakes (Viking-D-Mike, com.vikingdmike.adornosmod, namespace AdornosMod) adds about 45 decoration
    /// items. The items travel by item sync and need the same prefab slots on both ends, which the item list
    /// segment of the join gate covers. Hanging on hooks goes through HooksHangMore, which has its own compat.
    ///
    /// What the mod tracks by itself, and so what is shared here:
    ///
    /// Stands, the sword rack and the lamp bracket. Each remembers what sits on it in private fields and holds
    /// the item in place every frame; nothing tells another machine. Every machine compares each holder's slots
    /// against the last synced ones, and a change goes to the host, which passes it on. A receiver writes the
    /// slots, and the mod's own code on that machine then holds the item exactly as it does locally.
    ///
    /// Incense. Lit or out, sent the same way. Each machine runs its own burn timer from the moment it was lit.
    ///
    /// Mjolnir. Calling the storm moves the nearest storm upwind of the caller. Storms are the host's, so a
    /// guest's call is sent to the host, which moves the storm; the lightning and thunder stay with the caller.
    ///
    /// Hidden items. The mod places each hidden item on every machine as an object nothing else knows about, so
    /// each crewmate could take a copy. Only the host places them; when the host picks one up it becomes a
    /// normal item and is announced to the crew. A guest cannot find one; that is the limit of this.
    ///
    /// Lantern posts (1.1.0) are lamp brackets that keep their height in the item's amount, changed with two keys
    /// while held. Item sync carries the amount when an item appears or a crewmate joins, not as it changes, so
    /// a change made by the player holding the post goes out as an amount change. A key press while a crewmate
    /// holds the post (the crew's held items read as held here too) is put back.
    ///
    /// Rune stones and their found state stay per machine. Read at 1.1.0.
    /// </summary>
    public sealed class KeepsakesCompat : CompatModule
    {
        public override byte Id => 6;
        public override string Name => "Sailor's Keepsakes";
        public override string Guid => "com.vikingdmike.adornosmod";
        protected override string Summary => "Stands, the sword rack, the lamp bracket and incense show the same for the whole crew, and Mjolnir calls the host's storm.";

        private const byte KindHold = 0;      // what sits on one holder
        private const byte KindLit = 1;       // one incense burner lit or out
        private const byte KindAll = 2;       // host -> joiner: every holder with something on it, every lit burner
        private const byte KindStorm = 3;     // guest -> host: Mjolnir was raised here

        private static KeepsakesCompat _self;

        private Type _standType, _lampType, _rackType, _incenseType;
        private FieldInfo _standItem, _standSince, _lampItem, _lampGrip, _lampSince, _rackItems, _rackSince, _mjolnirDistance;
        private MethodInfo _lampGripOf, _toggle, _callStorm, _place, _markFound, _lampLateUpdate;
        private FieldInfo _isPost;   // null before 1.1.0
        private PropertyInfo _lit;

        private readonly Dictionary<int, int[]> _syncedHold = new Dictionary<int, int[]>();
        private readonly Dictionary<int, bool> _syncedLit = new Dictionary<int, bool>();
        // Received for a holder or an item that does not exist here yet.
        private readonly Dictionary<int, int[]> _waitingHold = new Dictionary<int, int[]>();
        private readonly Dictionary<int, float> _waitingSince = new Dictionary<int, float>();
        private UnityEngine.Object[] _holders = new UnityEngine.Object[0], _burners = new UnityEngine.Object[0];
        private float _nextScan, _nextRefresh;
        // Guest: the host's list has arrived. Before that, what sits on this machine's holders is what its own
        // save put there, and must not go to the crew as a change a player just made.
        private bool _baselined;

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var asm = ModAssembly;
            var plugin = asm.GetType("AdornosMod.Plugin");
            _standType = asm.GetType("AdornosMod.SoporteItem");
            _lampType = asm.GetType("AdornosMod.SoporteLamparaItem");
            _rackType = asm.GetType("AdornosMod.EspaderoItem");
            _incenseType = asm.GetType("AdornosMod.IncensoItem");
            var mjolnir = asm.GetType("AdornosMod.MjolnirItem");
            if (_standType == null || _lampType == null || _rackType == null || _incenseType == null) return false;

            _standItem = _standType.GetField("puesto", Any);
            _standSince = _standType.GetField("desdeS", Any);
            _lampItem = _lampType.GetField("lampara", Any);
            _lampGrip = _lampType.GetField("asa", Any);
            _lampSince = _lampType.GetField("desde", Any);
            _lampGripOf = _lampType.GetMethod("Asa", Any, null, new[] { typeof(ShipItem) }, null);
            _rackItems = _rackType.GetField("puestas", Any);
            _rackSince = _rackType.GetField("desde", Any);
            _lit = _incenseType.GetProperty("Encendido", Any);
            _toggle = _incenseType.GetMethod("Alternar", Any, null, Type.EmptyTypes, null);
            _isPost = _lampType.GetField("esPoste", Any);
            if (_isPost != null && _isPost.FieldType == typeof(bool))
                _lampLateUpdate = _lampType.GetMethod("ExtraLateUpdate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
            else _isPost = null;

            // Optional: each of these switches one feature off when missing, with the rest still shared.
            if (mjolnir != null)
            {
                _callStorm = mjolnir.GetMethod("LlamarTormenta", Any, null, Type.EmptyTypes, null);
                _mjolnirDistance = mjolnir.GetField("distancia", Any);
            }
            if (plugin != null)
            {
                foreach (var m in plugin.GetMethods(Any))
                {
                    if (m.Name == "Poner" && m.ReturnType == typeof(IEnumerator) && m.GetParameters().Length == 1) _place = m;
                    if (m.Name == "MarcarEncontrado" && m.GetParameters().Length == 1) _markFound = m;
                }
            }

            return _standItem != null && _standSince != null && _lampItem != null && _lampGrip != null && _lampSince != null &&
                   _lampGripOf != null && _rackItems != null && _rackSince != null && _lit != null && _toggle != null &&
                   _standItem.FieldType == typeof(ShipItem) && _lampItem.FieldType == typeof(ShipItem) &&
                   _rackItems.FieldType == typeof(ShipItem[]) && _rackSince.FieldType == typeof(float[]);
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            if (_callStorm != null)
                harmony.Patch(_callStorm, postfix: new HarmonyMethod(typeof(KeepsakesCompat), nameof(CallStormPostfix)));
            else Plugin.Log.LogWarning($"{Tag} Mjolnir's storm call did not resolve; a guest's call will not move the host's storm.");
            if (_place != null && _markFound != null)
            {
                harmony.Patch(_place, prefix: new HarmonyMethod(typeof(KeepsakesCompat), nameof(PlaceHiddenPrefix)));
                harmony.Patch(_markFound, postfix: new HarmonyMethod(typeof(KeepsakesCompat), nameof(FoundPostfix)));
            }
            else Plugin.Log.LogWarning($"{Tag} The hidden item code did not resolve; each crewmate may find their own copy of a hidden item.");
            if (_lampLateUpdate != null)
                harmony.Patch(_lampLateUpdate, prefix: new HarmonyMethod(typeof(KeepsakesCompat), nameof(PostHeightPrefix)),
                    postfix: new HarmonyMethod(typeof(KeepsakesCompat), nameof(PostHeightPostfix)));
            else if (_isPost != null)
                Plugin.Log.LogWarning($"{Tag} The lantern post code did not resolve; a post's height shows for the crew only after a rejoin.");
        }

        // === Lantern post height ===

        private static void PostHeightPrefix(ShipItem __instance, out float __state)
        {
            __state = __instance != null ? __instance.amount : 0f;
        }

        private static void PostHeightPostfix(ShipItem __instance, float __state)
        {
            if (__instance == null || __instance.amount == __state) return;
            var self = _self;
            if (self == null || !self.InSession || self._isPost == null) return;
            var items = ItemSyncManager.Instance;
            if (items == null || items.IsApplyingRemoteState) return;
            try
            {
                if (!(self._isPost.GetValue(__instance) is bool post) || !post) return;
                if (items.IsRemoteHeld(__instance)) { __instance.amount = __state; return; }
                items.OnLocalItemAmountChanged(__instance);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not send a lantern post's height: {e.Message}"); }
        }

        // === Hidden items ===

        private static bool PlaceHiddenPrefix(ref IEnumerator __result)
        {
            var self = _self;
            if (self == null || !self.Enabled || !Plugin.IsMultiplayer || Plugin.IsHost) return true;
            __result = Nothing();
            return false;
        }

        private static IEnumerator Nothing() { yield break; }

        // The host took a hidden item: from here on it is an ordinary item the crew has to be told about.
        private static void FoundPostfix(object[] __args)
        {
            var self = _self;
            if (self == null || !self.InSession || !Plugin.IsHost || __args == null || __args.Length == 0) return;
            try
            {
                var item = __args[0] as ShipItem;
                var saveable = item != null ? item.GetComponent<SaveablePrefab>() : null;
                if (saveable == null || saveable.instanceId <= 0) return;
                ItemSyncManager.Instance?.OnLocalItemSpawned(item);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not tell the crew about a found item: {e.Message}"); }
        }

        // === Mjolnir ===

        private static void CallStormPostfix(bool __result)
        {
            var self = _self;
            if (self == null || !self.InSession || Plugin.IsHost || !__result || Camera.main == null) return;
            try
            {
                var offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
                Vector3 real = Camera.main.transform.position - offset;
                float distance = 0f;
                if (self._mjolnirDistance?.GetValue(null) is BepInEx.Configuration.ConfigEntry<float> entry) distance = entry.Value;
                self.SendToAll(KindStorm, w => { w.Write(real.x); w.Write(real.y); w.Write(real.z); w.Write(distance); });
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not send the storm call to the host: {e.Message}"); }
        }

        // The mod's own placement (MjolnirItem.LlamarTormenta), run on the host for a guest standing at `real`.
        private void HostCallStorm(Vector3 real, float distance)
        {
            if (float.IsNaN(real.x) || float.IsNaN(real.z) || float.IsNaN(distance)) return;
            distance = Mathf.Clamp(distance, 0f, 20000f);
            var offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            Vector3 caller = real + offset;
            WanderingStorm nearest = null;
            float best = float.MaxValue;
            foreach (var storm in UnityEngine.Object.FindObjectsOfType<WanderingStorm>())
            {
                Vector3 d = storm.transform.position - caller;
                d.y = 0f;
                if (d.magnitude < best) { best = d.magnitude; nearest = storm; }
            }
            if (nearest == null) return;
            Vector3 wind = Wind.currentWind;
            wind.y = 0f;
            Vector3 dir = wind.sqrMagnitude > 0.01f ? wind.normalized : Vector3.forward;
            Vector3 spot = caller - dir * (nearest.GetRadius() + distance);
            spot.y = nearest.transform.position.y;
            nearest.transform.position = spot;
            nearest.active = true;
            Verbose("APPLY", $"a crewmate's Mjolnir moved {nearest.name}");
        }

        // === Holders ===

        private static int IdOf(Component c)
        {
            var sp = c != null ? c.GetComponent<SaveablePrefab>() : null;
            return sp != null ? sp.instanceId : 0;
        }

        /// <summary>A holder's slots as item ids. The lamp bracket is a stand too, so it has both kinds of slot.</summary>
        private int[] ReadSlots(Component holder)
        {
            if (_rackType.IsInstanceOfType(holder))
            {
                var items = (ShipItem[])_rackItems.GetValue(holder);
                var ids = new int[items.Length];
                for (int i = 0; i < items.Length; i++) ids[i] = IdOf(items[i]);
                return ids;
            }
            int stand = IdOf(_standItem.GetValue(holder) as ShipItem);
            if (_lampType.IsInstanceOfType(holder)) return new[] { stand, IdOf(_lampItem.GetValue(holder) as ShipItem) };
            return new[] { stand };
        }

        private static void Release(ShipItem item)
        {
            var body = item != null ? item.GetItemRigidbody() : null;
            if (body != null) body.attached = false;
        }

        /// <summary>False when the holder's own slots could not all be filled yet (an item not here).</summary>
        private bool WriteSlots(Component holder, int[] ids)
        {
            var items = new ShipItem[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] <= 0) continue;
                items[i] = ItemSyncManager.FindItemByInstanceId(ids[i]);
                if (items[i] == null) return false;
            }

            float now = Time.time;
            if (_rackType.IsInstanceOfType(holder))
            {
                var slots = (ShipItem[])_rackItems.GetValue(holder);
                var since = (float[])_rackSince.GetValue(holder);
                for (int i = 0; i < slots.Length && i < items.Length; i++)
                {
                    if (slots[i] == items[i]) continue;
                    if (slots[i] != null && Array.IndexOf(items, slots[i]) < 0) Release(slots[i]);
                    slots[i] = items[i];
                    if (i < since.Length) since[i] = now;
                }
                return true;
            }

            var current = _standItem.GetValue(holder) as ShipItem;
            if (current != items[0])
            {
                if (current != null) Release(current);
                _standItem.SetValue(holder, items[0]);
                _standSince.SetValue(holder, now);
            }
            if (items.Length > 1 && _lampType.IsInstanceOfType(holder))
            {
                var lamp = _lampItem.GetValue(holder) as ShipItem;
                if (lamp != items[1])
                {
                    if (lamp != null) Release(lamp);
                    _lampItem.SetValue(holder, items[1]);
                    if (items[1] != null) _lampGrip.SetValue(holder, _lampGripOf.Invoke(null, new object[] { items[1] }));
                    _lampSince.SetValue(holder, now);
                }
            }
            return true;
        }

        private static bool SameIds(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static bool Empty(int[] ids)
        {
            foreach (int id in ids) if (id > 0) return false;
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
                var stands = UnityEngine.Object.FindObjectsOfType(_standType);   // lamp brackets are stands
                var racks = UnityEngine.Object.FindObjectsOfType(_rackType);
                _holders = new UnityEngine.Object[stands.Length + racks.Length];
                stands.CopyTo(_holders, 0);
                racks.CopyTo(_holders, stands.Length);
                _burners = UnityEngine.Object.FindObjectsOfType(_incenseType);
            }

            ApplyWaiting(now);
            if (!IsHost && !_baselined) return;

            foreach (var o in _holders)
            {
                var holder = o as Component;
                if (holder == null) continue;
                int id = IdOf(holder);
                if (id <= 0 || _waitingHold.ContainsKey(id)) continue;
                int[] slots = ReadSlots(holder);
                if (_syncedHold.TryGetValue(id, out var last) ? SameIds(slots, last) : Empty(slots)) continue;
                _syncedHold[id] = slots;
                SendToAll(KindHold, w => WriteHold(w, id, slots));
                Verbose("SEND", $"holder {id}: {string.Join(",", Array.ConvertAll(slots, x => x.ToString()))}");
            }

            foreach (var o in _burners)
            {
                var burner = o as Component;
                if (burner == null) continue;
                int id = IdOf(burner);
                if (id <= 0) continue;
                bool lit = (bool)_lit.GetValue(burner, null);
                _syncedLit.TryGetValue(id, out bool last);
                if (lit == last) continue;
                _syncedLit[id] = lit;
                SendToAll(KindLit, w => { w.Write(id); w.Write(lit); });
            }
        }

        private static void WriteHold(BinaryWriter w, int id, int[] slots)
        {
            w.Write(id);
            w.Write((byte)slots.Length);
            foreach (int s in slots) w.Write(s);
        }

        private static int[] ReadHold(BinaryReader r, out int id)
        {
            id = r.ReadInt32();
            int n = r.ReadByte();
            if (n > 8) throw new InvalidDataException($"holder slot count {n}");
            var slots = new int[n];
            for (int i = 0; i < n; i++) slots[i] = r.ReadInt32();
            return slots;
        }

        public override void ResyncTo(SteamId peer)
        {
            var holds = new List<KeyValuePair<int, int[]>>();
            foreach (var o in UnityEngine.Object.FindObjectsOfType(_standType)) AddHold(holds, o as Component);
            foreach (var o in UnityEngine.Object.FindObjectsOfType(_rackType)) AddHold(holds, o as Component);
            var lit = new List<int>();
            foreach (var o in UnityEngine.Object.FindObjectsOfType(_incenseType))
            {
                var burner = o as Component;
                int id = IdOf(burner);
                if (id > 0 && (bool)_lit.GetValue(burner, null)) lit.Add(id);
            }
            SendTo(peer, KindAll, w =>
            {
                w.Write(holds.Count);
                foreach (var kvp in holds) WriteHold(w, kvp.Key, kvp.Value);
                w.Write(lit.Count);
                foreach (int id in lit) w.Write(id);
            });
        }

        private void AddHold(List<KeyValuePair<int, int[]>> holds, Component holder)
        {
            int id = IdOf(holder);
            if (id <= 0) return;
            int[] slots = ReadSlots(holder);
            if (!Empty(slots)) holds.Add(new KeyValuePair<int, int[]>(id, slots));
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            switch (kind)
            {
                case KindHold:
                {
                    int[] slots = ReadHold(reader, out int id);
                    if (IsHost) SendToAllExcept(sender, KindHold, w => WriteHold(w, id, slots));
                    ReceiveHold(id, slots);
                    break;
                }
                case KindLit:
                {
                    int id = reader.ReadInt32();
                    bool lit = reader.ReadBoolean();
                    if (IsHost) SendToAllExcept(sender, KindLit, w => { w.Write(id); w.Write(lit); });
                    ApplyLit(id, lit);
                    break;
                }
                case KindAll:
                {
                    if (IsHost) return;
                    int holds = reader.ReadInt32();
                    if (holds < 0 || holds > 2048) throw new InvalidDataException($"holder count {holds}");
                    var named = new HashSet<int>();
                    for (int i = 0; i < holds; i++)
                    {
                        int[] slots = ReadHold(reader, out int id);
                        named.Add(id);
                        ReceiveHold(id, slots);
                    }
                    int lit = reader.ReadInt32();
                    if (lit < 0 || lit > 2048) throw new InvalidDataException($"burner count {lit}");
                    var litOnHost = new HashSet<int>();
                    for (int i = 0; i < lit; i++)
                    {
                        int id = reader.ReadInt32();
                        litOnHost.Add(id);
                        ApplyLit(id, true);
                    }
                    ClearOwn(named, litOnHost);
                    _baselined = true;
                    break;
                }
                case KindStorm:
                {
                    if (!IsHost) return;
                    var real = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    HostCallStorm(real, reader.ReadSingle());
                    break;
                }
            }
        }

        /// <summary>
        /// Guest, on the host's list: a holder the host did not name is empty there, and a burner it did not
        /// name is out. What this machine's own save left on them is cleared.
        /// </summary>
        private void ClearOwn(HashSet<int> named, HashSet<int> litOnHost)
        {
            var holders = new List<UnityEngine.Object>(UnityEngine.Object.FindObjectsOfType(_standType));
            holders.AddRange(UnityEngine.Object.FindObjectsOfType(_rackType));
            foreach (var o in holders)
            {
                var holder = o as Component;
                int id = IdOf(holder);
                if (id <= 0 || named.Contains(id)) continue;
                int[] slots = ReadSlots(holder);
                if (!Empty(slots)) ReceiveHold(id, new int[slots.Length]);
            }
            foreach (var o in UnityEngine.Object.FindObjectsOfType(_incenseType))
            {
                var burner = o as Component;
                int id = IdOf(burner);
                if (id <= 0 || litOnHost.Contains(id)) continue;
                if ((bool)_lit.GetValue(burner, null)) ApplyLit(id, false);
            }
        }

        private void ReceiveHold(int id, int[] slots)
        {
            if (id <= 0) return;
            _syncedHold[id] = slots;
            _waitingHold[id] = slots;
            _waitingSince[id] = Time.unscaledTime;
            ApplyWaiting(Time.unscaledTime);
        }

        private void ApplyWaiting(float now)
        {
            if (_waitingHold.Count == 0) return;
            List<int> done = null;
            foreach (var kvp in _waitingHold)
            {
                bool applied = false;
                var item = ItemSyncManager.FindItemByInstanceId(kvp.Key);
                if (item != null)
                {
                    // A holder in this player's hands has dropped everything; their own change is on its way.
                    if (item.held != null) applied = true;
                    else if (!_standType.IsInstanceOfType(item) && !_rackType.IsInstanceOfType(item)) applied = true;   // not a holder here
                    else
                    {
                        int[] have = ReadSlots(item);
                        applied = have.Length != kvp.Value.Length || WriteSlots(item, kvp.Value);
                    }
                }
                if (applied || now - _waitingSince[kvp.Key] > 60f) (done ?? (done = new List<int>())).Add(kvp.Key);
            }
            if (done == null) return;
            foreach (int id in done) { _waitingHold.Remove(id); _waitingSince.Remove(id); }
        }

        private void ApplyLit(int id, bool lit)
        {
            _syncedLit[id] = lit;
            var item = ItemSyncManager.FindItemByInstanceId(id);
            var burner = item != null ? item.GetComponent(_incenseType) : null;
            if (burner == null) return;
            if ((bool)_lit.GetValue(burner, null) != lit) _toggle.Invoke(burner, null);
            // The mod can fail to make its smoke; record what is really showing so it is not sent back as a change.
            _syncedLit[id] = (bool)_lit.GetValue(burner, null);
        }

        public override void Reset()
        {
            _syncedHold.Clear();
            _syncedLit.Clear();
            _waitingHold.Clear();
            _waitingSince.Clear();
            _holders = new UnityEngine.Object[0];
            _burners = new UnityEngine.Object[0];
            _baselined = false;
        }
    }
}
