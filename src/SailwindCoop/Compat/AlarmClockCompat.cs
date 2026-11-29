using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Patches;
using SailwindCoop.Sync;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Alarm Clock (Skeptic043, com.skeptic043.sailwind.alarmclock) gives every chronometer a daily alarm, kept in
    /// the mod's own store by the chronometer's instance id, which co-op already keeps the same on every machine.
    ///
    /// Shared: each alarm's time and on/off state, and a ringing alarm being stopped. Every machine compares the
    /// store against what was last synced; a change goes to the host, which passes it on. A joiner drops its own
    /// save's alarms and takes the host's.
    ///
    /// Not sent: the ringing itself. Each machine decides it from the shared alarm and the shared clock, with that
    /// player's own range setting, exactly as the mod does alone.
    ///
    /// Waking. The mod calls Sleep.WakeUp for a sleeper in range. In a crew sleep co-op treats a WakeUp that the
    /// player did not ask for as automatic and holds it back, so the alarm would ring over a crew that stayed
    /// asleep. While the ringer's own update runs, a wake counts as the player's own.
    ///
    /// A crewmate without the mod hears nothing and wakes with the crew. No join gate. Read at 0.3.0.
    /// </summary>
    public sealed class AlarmClockCompat : CompatModule
    {
        public override byte Id => 3;
        public override string Name => "Alarm Clock";
        public override string Guid => "com.skeptic043.sailwind.alarmclock";
        protected override string Summary => "Alarm times are shared with the crew, and an alarm wakes a crew sleep.";

        private const byte KindSet = 0;       // one alarm changed
        private const byte KindAll = 1;       // host -> joiner: every alarm, replacing the joiner's
        private const byte KindStop = 2;      // a ringing alarm was stopped

        private static AlarmClockCompat _self;

        private PropertyInfo _store, _records, _ringerProp, _isRinging;
        private MethodInfo _getOrCreate, _storeReset, _nextOccurrence, _tryNow, _tryGetLive, _stopRinging, _ringerUpdate, _stopAll;
        private FieldInfo _fId, _fPrefab, _fMinute, _fEnabled, _fNextDue, _waking;

        private struct Alarm { public int Prefab; public int Minute; public bool Enabled; }
        private readonly Dictionary<int, Alarm> _synced = new Dictionary<int, Alarm>();
        private bool _baselined;     // guest: the host's alarms have arrived
        private bool _applying;
        private float _nextScan;

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var asm = ModAssembly;
            var plugin = asm.GetType("AlarmClock.Plugin");
            var store = asm.GetType("AlarmClock.AlarmStore");
            var record = asm.GetType("AlarmClock.AlarmRecord");
            var time = asm.GetType("AlarmClock.AlarmTime");
            var scheduler = asm.GetType("AlarmClock.AlarmScheduler");
            var chrono = asm.GetType("AlarmClock.ChronometerAlarm");
            var ringer = asm.GetType("AlarmClock.AlarmRinger");
            if (plugin == null || store == null || record == null || time == null || scheduler == null || chrono == null || ringer == null)
                return false;

            _store = plugin.GetProperty("Store", Any);
            _records = store.GetProperty("Records", Any);
            _getOrCreate = store.GetMethod("GetOrCreate", Any, null, new[] { typeof(int), typeof(int) }, null);
            _storeReset = store.GetMethod("Reset", Any, null, Type.EmptyTypes, null);
            _fId = record.GetField("InstanceId", Any);
            _fPrefab = record.GetField("PrefabIndex", Any);
            _fMinute = record.GetField("Minute", Any);
            _fEnabled = record.GetField("Enabled", Any);
            _fNextDue = record.GetField("NextDue", Any);
            _nextOccurrence = time.GetMethod("NextOccurrenceAfter", Any, null, new[] { typeof(int), typeof(double) }, null);
            _tryNow = scheduler.GetMethod("TryNow", Any);
            _tryGetLive = chrono.GetMethod("TryGetLive", Any);
            _stopAll = chrono.GetMethod("StopAll", Any, null, Type.EmptyTypes, null);   // optional
            _ringerProp = chrono.GetProperty("Ringer", Any);
            _stopRinging = ringer.GetMethod("StopRinging", Any, null, Type.EmptyTypes, null);
            _ringerUpdate = ringer.GetMethod("Update", Any, null, Type.EmptyTypes, null);
            _isRinging = ringer.GetProperty("IsRinging", Any);
            _waking = ringer.GetField("waking", Any);

            return _store != null && _records != null && _getOrCreate != null && _storeReset != null && _fId != null &&
                   _fPrefab != null && _fMinute != null && _fEnabled != null && _fNextDue != null && _nextOccurrence != null &&
                   _tryNow != null && _tryGetLive != null && _ringerProp != null && _stopRinging != null &&
                   _ringerUpdate != null && _isRinging != null && _waking != null &&
                   _fMinute.FieldType == typeof(int) && _fEnabled.FieldType == typeof(bool) && _fNextDue.FieldType == typeof(double);
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(_ringerUpdate,
                prefix: new HarmonyMethod(typeof(AlarmClockCompat), nameof(RingerUpdatePrefix)),
                finalizer: new HarmonyMethod(typeof(AlarmClockCompat), nameof(RingerUpdateFinalizer)));
            harmony.Patch(_stopRinging, prefix: new HarmonyMethod(typeof(AlarmClockCompat), nameof(StopRingingPrefix)));
        }

        // === Waking a crew sleep ===

        private struct WakeFlags { public bool Set, Host, Guest; }

        private static void RingerUpdatePrefix(Component __instance, out WakeFlags __state)
        {
            __state = default(WakeFlags);
            var self = _self;
            if (self == null || !self.Enabled || !Plugin.IsMultiplayer) return;
            if (SleepSyncManager.Instance == null || SleepSyncManager.Instance.CurrentState != SleepSyncManager.SleepState.Sleeping) return;
            try
            {
                if (!(bool)self._waking.GetValue(__instance)) return;
            }
            catch { return; }
            __state = new WakeFlags
            {
                Set = true,
                Host = SleepPatches.SleepWakeUpPatch.HostManualWake,
                Guest = SleepPatches.SleepWakeUpPatch.GuestManualWake,
            };
            if (Plugin.IsHost) SleepPatches.SleepWakeUpPatch.HostManualWake = true;
            else SleepPatches.SleepWakeUpPatch.GuestManualWake = true;
        }

        // The ringer only calls WakeUp when its own conditions hold (in range, eyes closed, not at an inn). When
        // it did not, the flags go back to what they were, or the next automatic wake would pass as the player's.
        private static void RingerUpdateFinalizer(WakeFlags __state)
        {
            if (!__state.Set) return;
            SleepPatches.SleepWakeUpPatch.HostManualWake = __state.Host;
            SleepPatches.SleepWakeUpPatch.GuestManualWake = __state.Guest;
        }

        // === Stopping a ring ===

        private static void StopRingingPrefix(Component __instance)
        {
            var self = _self;
            if (self == null || !self.InSession || self._applying) return;
            try
            {
                if (!(bool)self._isRinging.GetValue(__instance, null)) return;
                var saveable = __instance.GetComponent<SaveablePrefab>();
                if (saveable == null || saveable.instanceId <= 0) return;
                int id = saveable.instanceId;
                self.SendToAll(KindStop, w => w.Write(id));
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not tell the crew an alarm was stopped: {e.Message}"); }
        }

        // === Alarm state ===

        private IEnumerable Records()
        {
            object store = _store.GetValue(null, null);
            return store != null ? _records.GetValue(store, null) as IEnumerable : null;
        }

        private Alarm Read(object record)
        {
            return new Alarm
            {
                Prefab = (int)_fPrefab.GetValue(record),
                Minute = (int)_fMinute.GetValue(record),
                Enabled = (bool)_fEnabled.GetValue(record),
            };
        }

        public override void Tick()
        {
            if (!InSession) return;
            if (!IsHost && !_baselined) return;
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + 0.5f;

            var records = Records();
            if (records == null) return;
            List<KeyValuePair<int, Alarm>> changed = null;
            foreach (object record in records)
            {
                int id = (int)_fId.GetValue(record);
                var alarm = Read(record);
                if (_synced.TryGetValue(id, out var last) && last.Prefab == alarm.Prefab && last.Minute == alarm.Minute && last.Enabled == alarm.Enabled)
                    continue;
                _synced[id] = alarm;
                (changed ?? (changed = new List<KeyValuePair<int, Alarm>>())).Add(new KeyValuePair<int, Alarm>(id, alarm));
            }
            if (changed == null) return;
            foreach (var kvp in changed)
            {
                var c = kvp;
                SendToAll(KindSet, w => Write(w, c.Key, c.Value));
                Verbose("SEND", $"alarm {c.Key}: minute {c.Value.Minute}, {(c.Value.Enabled ? "on" : "off")}");
            }
        }

        public override void ResyncTo(SteamId peer)
        {
            var records = Records();
            if (records == null) return;
            var all = new List<KeyValuePair<int, Alarm>>();
            foreach (object record in records)
            {
                int id = (int)_fId.GetValue(record);
                var alarm = Read(record);
                _synced[id] = alarm;
                all.Add(new KeyValuePair<int, Alarm>(id, alarm));
            }
            SendTo(peer, KindAll, w =>
            {
                w.Write(all.Count);
                foreach (var kvp in all) Write(w, kvp.Key, kvp.Value);
            });
        }

        private static void Write(BinaryWriter w, int id, Alarm alarm)
        {
            w.Write(id);
            w.Write(alarm.Prefab);
            w.Write((short)alarm.Minute);
            w.Write(alarm.Enabled);
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            switch (kind)
            {
                case KindSet:
                {
                    int id = reader.ReadInt32();
                    var alarm = new Alarm { Prefab = reader.ReadInt32(), Minute = reader.ReadInt16(), Enabled = reader.ReadBoolean() };
                    if (IsHost) SendToAllExcept(sender, KindSet, w => Write(w, id, alarm));
                    else if (!_baselined) return;   // the full list is on its way and will carry this
                    Apply(id, alarm);
                    break;
                }
                case KindAll:
                {
                    if (IsHost) return;
                    int count = reader.ReadInt32();
                    if (count < 0 || count > 4096) throw new InvalidDataException($"alarm count {count}");
                    var all = new List<KeyValuePair<int, Alarm>>(count);
                    for (int i = 0; i < count; i++)
                    {
                        int id = reader.ReadInt32();
                        all.Add(new KeyValuePair<int, Alarm>(id,
                            new Alarm { Prefab = reader.ReadInt32(), Minute = reader.ReadInt16(), Enabled = reader.ReadBoolean() }));
                    }
                    // This machine's own save's alarms belong to another world.
                    StopAllRinging();
                    _storeReset.Invoke(_store.GetValue(null, null), null);
                    _synced.Clear();
                    foreach (var kvp in all) Apply(kvp.Key, kvp.Value);
                    _baselined = true;
                    Verbose("RECV", $"{all.Count} alarm(s) from the host");
                    break;
                }
                case KindStop:
                {
                    int id = reader.ReadInt32();
                    if (IsHost) SendToAllExcept(sender, KindStop, w => w.Write(id));
                    StopRinging(id);
                    break;
                }
            }
        }

        private void Apply(int id, Alarm alarm)
        {
            if (id <= 0 || alarm.Minute < 0 || alarm.Minute >= 24 * 60) return;
            _synced[id] = alarm;
            object store = _store.GetValue(null, null);
            if (store == null) return;
            object record = _getOrCreate.Invoke(store, new object[] { id, alarm.Prefab });
            _fMinute.SetValue(record, alarm.Minute);
            _fEnabled.SetValue(record, alarm.Enabled);
            // The next ring is worked out here from this machine's copy of the shared clock, as the mod does when
            // the player sets the alarm. Without a clock yet, 0 makes the mod skip a stale ring and reschedule.
            var args = new object[] { 0.0 };
            double next = 0.0;
            if (alarm.Enabled && (bool)_tryNow.Invoke(null, args))
                next = (double)_nextOccurrence.Invoke(null, new object[] { alarm.Minute, (double)args[0] });
            _fNextDue.SetValue(record, next);
        }

        private void StopRinging(int id)
        {
            var args = new object[] { id, null };
            if (!(bool)_tryGetLive.Invoke(null, args) || args[1] == null) return;
            object ringer = _ringerProp.GetValue(args[1], null);
            if (ringer == null) return;
            _applying = true;
            try { _stopRinging.Invoke(ringer, null); }
            finally { _applying = false; }
        }

        private void StopAllRinging()
        {
            if (_stopAll == null) return;
            _applying = true;
            try { _stopAll.Invoke(null, null); }
            finally { _applying = false; }
        }

        public override void Reset()
        {
            _synced.Clear();
            _baselined = false;
            _applying = false;
        }
    }
}
