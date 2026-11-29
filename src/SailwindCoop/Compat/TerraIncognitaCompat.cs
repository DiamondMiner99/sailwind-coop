using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Terra Incognita (FluffyJesus, com.terraincognita) adds islands generated from a seed kept in the save. It
    /// builds them once per process, between the menu click and the save's own load, and never takes them down.
    ///
    /// The seed. A guest's stand-in save has no seed or another world's, so a guest built other islands than the
    /// host: land on one machine, open sea on the other. The host publishes its seed and its generation settings
    /// as lobby data. A title-screen join looks that up before the load (TitleJoinManager), the mod's own "seed
    /// from the save" answer is replaced with the host's, and its settings are borrowed for the session and put
    /// back afterwards. The mod then builds the host's islands with its own code.
    ///
    /// Already built. A machine that has played a world in this process has islands for that seed and no way to
    /// remove them. Joining a host with another seed from there is refused with a message that says to restart
    /// the game and join from the title screen.
    ///
    /// Checked after the join. The host sends a checksum of its island names and places and the guest compares
    /// its own. A difference is shown to the guest and logged on both ends; it means the two machines built
    /// different layouts from the same seed (another island mod on one side, or the mod's generation not being
    /// the same on two machines, which was never verified).
    ///
    /// Forage and loot. Each machine lays out its own copy of every pickup, so each crewmate could take one. The
    /// state of every spot (available, taken until a day, gone for good) is shared: a pickup on one machine
    /// removes the unpicked copy on the others, and a joiner takes the host's spot states.
    ///
    /// Left alone: pond stock (per machine), wreck mast angles (rolled per machine, they have colliders), gulls
    /// and rumors. Join gate segment TI=version. Read at 0.1.0, checked against 0.1.1 (with Scrambled Seas installed it builds its islands after the scramble, still from the seed this module sets).
    /// </summary>
    public sealed class TerraIncognitaCompat : CompatModule
    {
        public override byte Id => 11;
        public override string Name => "Terra Incognita";
        public override string Guid => "com.terraincognita";
        protected override string Summary => "Guests build the host's islands, and forage is shared.";
        public override string SegmentKey => "TI";
        public override string Segment => "TI=" + Version;
        public override bool WantsHostDataBeforeLoad => true;

        private const string LobbyKey = "ti";
        private const string ForagePrefix = "TerraIncognita.forage.";
        private const char FieldSep = '\u001f';

        private const byte KindLayout = 0;
        private const byte KindForageAll = 1;
        private const byte KindForageSpot = 2;

        private static TerraIncognitaCompat _self;

        private FieldInfo _seed, _spawned, _forageAll, _spots, _spotNextDay, _spotSpawned;
        private MethodInfo _fromSave, _forageSave, _forageLoad;
        private ConfigFile _config;

        private int _hostSeed;                 // guest: the host's seed for the join in progress; 0 when none
        private float _armedAt;
        private readonly Dictionary<ConfigEntryBase, string> _own = new Dictionary<ConfigEntryBase, string>();

        private readonly Dictionary<string, int[]> _syncedForage = new Dictionary<string, int[]>();
        private bool _forageBaselined;
        private float _nextScan;

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var asm = ModAssembly;
            var plugin = asm.GetType("TerraIncognita.Plugin");
            var saveSeed = asm.GetType("TerraIncognita.SaveSeed");
            var forage = asm.GetType("TerraIncognita.ForageIsland");
            if (plugin == null || saveSeed == null) return false;
            _seed = plugin.GetField("Seed", Any);
            _spawned = plugin.GetField("Spawned", Any);
            _fromSave = saveSeed.GetMethod("FromSave", Any, null, new[] { typeof(int) }, null);
            BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info);
            _config = info?.Instance != null ? info.Instance.Config : null;

            // Optional: without these the islands still match, and forage stays per machine.
            if (forage != null)
            {
                _forageAll = forage.GetField("All", Any);
                _spots = forage.GetField("spots", Any);
                _forageSave = forage.GetMethod("Save", Any, null, Type.EmptyTypes, null);
                _forageLoad = forage.GetMethod("Load", Any, null, Type.EmptyTypes, null);
                var spot = forage.GetNestedType("Spot", Any);
                if (spot != null)
                {
                    _spotNextDay = spot.GetField("nextDay", Any);
                    _spotSpawned = spot.GetField("spawned", Any);
                }
            }
            if (!ForageOk) Plugin.Log.LogWarning($"{Tag} The forage code did not resolve; pickups on its islands stay per machine.");

            return _seed != null && _spawned != null && _fromSave != null && _config != null &&
                   _seed.FieldType == typeof(int) && _spawned.FieldType == typeof(bool) && _fromSave.ReturnType == typeof(int);
        }

        private bool ForageOk => _forageAll != null && _spots != null && _forageSave != null && _forageLoad != null &&
                                 _spotNextDay != null && _spotSpawned != null;

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(_fromSave, postfix: new HarmonyMethod(typeof(TerraIncognitaCompat), nameof(FromSavePostfix)));
        }

        // The seed the mod reads out of the save it is about to load. For a join, that is the host's.
        private static void FromSavePostfix(ref int __result)
        {
            var self = _self;
            if (self == null || !self.Enabled || self._hostSeed == 0) return;
            // Armed just before the join's load and used within moments. Stale, it must not reach a later load.
            if (Time.realtimeSinceStartup - self._armedAt > 120f) { self._hostSeed = 0; return; }
            // Only for the stand-in world a join loads. A join given up on, followed by loading one's own save,
            // must build that save's own islands.
            if (SaveSlots.currentSlot != CoopSave.PhantomSlot) { self._hostSeed = 0; return; }
            Plugin.Log.LogInfo($"{self.Tag} Building the host's islands (seed {self._hostSeed}; this save's own was {__result}).");
            __result = self._hostSeed;
        }

        // === Lobby data ===

        private static bool Shared(ConfigDefinition def, ConfigEntryBase entry)
        {
            if (entry == null || entry.SettingType == typeof(KeyboardShortcut)) return false;
            if (def.Key == "WorldSeed" || def.Key == "RandomSeedPerGame") return false;   // the seed travels by itself
            return true;
        }

        public override void WriteLobbyData(Action<string, string> set)
        {
            int seed = (int)_seed.GetValue(null);
            var sb = new StringBuilder();
            sb.Append(seed);
            foreach (var def in _config.Keys.OrderBy(d => d.Section + "/" + d.Key, StringComparer.Ordinal))
            {
                var entry = _config[def];
                if (!Shared(def, entry)) continue;
                sb.Append('\n').Append(def.Section).Append(FieldSep).Append(def.Key).Append(FieldSep).Append(entry.GetSerializedValue());
            }
            set(LobbyKey, sb.ToString());
        }

        private static bool ParseSeed(string data, out int seed)
        {
            seed = 0;
            if (string.IsNullOrEmpty(data)) return false;
            int nl = data.IndexOf('\n');
            return int.TryParse(nl < 0 ? data : data.Substring(0, nl), out seed);
        }

        public override List<string> JoinRefusal(Func<string, string> hostData)
        {
            if (!ParseSeed(hostData(LobbyKey), out int hostSeed) || hostSeed == 0) return null;
            if (!(bool)_spawned.GetValue(null)) return null;
            int own = (int)_seed.GetValue(null);
            if (own == hostSeed) return null;
            return new List<string>
            {
                "Terra Incognita: this game has already built its islands for another world, and they cannot be rebuilt " +
                "while the game is running. Restart the game, then join from the title screen."
            };
        }

        public override void BeforeJoinLoad(Func<string, string> hostData)
        {
            string data = hostData(LobbyKey);
            if (!ParseSeed(data, out int hostSeed) || hostSeed == 0) return;
            _hostSeed = hostSeed;
            _armedAt = Time.realtimeSinceStartup;

            int borrowed = 0;
            foreach (string line in data.Split('\n').Skip(1))
            {
                var f = line.Split(FieldSep);
                if (f.Length != 3) continue;
                var def = new ConfigDefinition(f[0], f[1]);
                if (!_config.ContainsKey(def)) continue;
                var entry = _config[def];
                if (!Shared(def, entry)) continue;
                string own = ConfigAdoption.SetSerializedWithoutSaving(entry, f[2]);
                if (own == null) continue;
                if (!_own.ContainsKey(entry)) _own[entry] = own;
                borrowed++;
            }
            Plugin.Log.LogInfo($"{Tag} Host seed {hostSeed} known before the load; {borrowed} setting(s) borrowed for the session.");
        }

        public override void RestoreSettings()
        {
            if (_own.Count == 0) return;
            foreach (var kvp in _own)
            {
                try { kvp.Key.SetSerializedValue(kvp.Value); }
                catch (Exception e) { Plugin.Log.LogWarning($"{Tag} Could not put back '{kvp.Key.Definition.Key}': {e.Message}"); }
            }
            Plugin.Log.LogInfo($"{Tag} Put back {_own.Count} of this machine's own setting(s).");
            _own.Clear();
        }

        // === Layout checksum ===

        private static bool Layout(out int count, out uint hash)
        {
            count = 0;
            hash = 2166136261;
            var world = Refs.shiftingWorld;
            var origin = FloatingOriginManager.instance;
            if (world == null || origin == null) return false;
            var parts = new List<string>();
            foreach (Transform child in world)
            {
                if (child == null || !child.name.StartsWith("terra incognita ", StringComparison.Ordinal)) continue;
                Vector3 real = origin.ShiftingPosToRealPos(child.localPosition);
                // To ten units and a whole degree: enough to tell two layouts apart, loose enough for float noise.
                parts.Add(child.name + "@" + Mathf.RoundToInt(real.x / 10f) + "," + Mathf.RoundToInt(real.z / 10f) + "," +
                          Mathf.RoundToInt(child.localEulerAngles.y));
            }
            parts.Sort(StringComparer.Ordinal);
            foreach (string p in parts)
                foreach (char c in p) hash = (hash ^ c) * 16777619;
            count = parts.Count;
            return true;
        }

        // === Forage ===

        private IEnumerable<KeyValuePair<Component, IList>> ForageIslands()
        {
            if (!ForageOk || !(_forageAll.GetValue(null) is IList all)) yield break;
            foreach (object o in all)
            {
                var island = o as Component;
                if (island == null) continue;
                if (_spots.GetValue(island) is IList spots) yield return new KeyValuePair<Component, IList>(island, spots);
            }
        }

        public override void Tick()
        {
            if (!InSession || !ForageOk) return;
            if (!IsHost && !_forageBaselined) return;
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + 1f;

            foreach (var kvp in ForageIslands())
            {
                string name = kvp.Key.name;
                IList spots = kvp.Value;
                if (!_syncedForage.TryGetValue(name, out var last) || last.Length != spots.Count)
                {
                    // First sight of this island's spots: what it has is the starting point, not a change.
                    last = new int[spots.Count];
                    for (int i = 0; i < last.Length; i++) last[i] = (int)_spotNextDay.GetValue(spots[i]);
                    _syncedForage[name] = last;
                    continue;
                }
                for (int i = 0; i < last.Length; i++)
                {
                    int day = (int)_spotNextDay.GetValue(spots[i]);
                    if (day == last[i]) continue;
                    last[i] = day;
                    int index = i;
                    SendToAll(KindForageSpot, w => { w.Write(name); w.Write(index); w.Write(day); });
                    Verbose("SEND", $"forage {name} spot {index} -> {day}");
                }
            }
        }

        public override void ResyncTo(SteamId peer)
        {
            if (Layout(out int count, out uint hash))
            {
                int seed = (int)_seed.GetValue(null);
                SendTo(peer, KindLayout, w => { w.Write(seed); w.Write(count); w.Write(hash); });
            }
            if (!ForageOk || GameState.modData == null) return;
            var entries = GameState.modData.Where(kvp => kvp.Key != null && kvp.Key.StartsWith(ForagePrefix, StringComparison.Ordinal))
                                           .ToList();
            SendTo(peer, KindForageAll, w =>
            {
                w.Write(entries.Count);
                foreach (var kvp in entries) { w.Write(kvp.Key); w.Write(kvp.Value ?? ""); }
            });
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            switch (kind)
            {
                case KindLayout:
                {
                    if (IsHost) return;
                    int hostSeed = reader.ReadInt32();
                    int hostCount = reader.ReadInt32();
                    uint hostHash = reader.ReadUInt32();
                    _hostSeed = 0;   // the join's load is long over
                    if (!Layout(out int count, out uint hash)) return;
                    int seed = (int)_seed.GetValue(null);
                    if (seed == hostSeed && count == hostCount && hash == hostHash)
                    {
                        Plugin.Log.LogInfo($"{Tag} Island layout matches the host's ({count} islands, seed {seed}).");
                        return;
                    }
                    Plugin.Log.LogError($"{Tag} Island layout differs from the host's: host seed {hostSeed}, {hostCount} islands, " +
                                        $"checksum {hostHash:x8}; here seed {seed}, {count} islands, checksum {hash:x8}.");
                    UI.CoopMessagePanel.Show("Terra Incognita: your islands differ from the host's", new[]
                    {
                        seed != hostSeed
                            ? "This game built its islands for another world. Restart the game and join from the title screen."
                            : "The same seed built different islands on the two machines. Another mod that adds islands or ports on one side changes where they go.",
                        "Until then an island can be solid for one of you and open sea for the other.",
                    }, null, 0f, false);
                    break;
                }
                case KindForageAll:
                {
                    if (IsHost || !ForageOk || GameState.modData == null) return;
                    int count = reader.ReadInt32();
                    if (count < 0 || count > 4096) throw new InvalidDataException($"forage island count {count}");
                    var host = new Dictionary<string, string>();
                    for (int i = 0; i < count; i++)
                    {
                        string key = reader.ReadString();
                        string value = reader.ReadString();
                        if (key.StartsWith(ForagePrefix, StringComparison.Ordinal)) host[key] = value;
                    }
                    // This machine's own save's spot states belong to another world.
                    foreach (string stale in GameState.modData.Keys.Where(k => k != null && k.StartsWith(ForagePrefix, StringComparison.Ordinal)).ToList())
                        GameState.modData.Remove(stale);
                    foreach (var kvp in host) GameState.modData[kvp.Key] = kvp.Value;
                    foreach (var island in ForageIslands()) _forageLoad.Invoke(island.Key, null);
                    _syncedForage.Clear();
                    _forageBaselined = true;
                    Verbose("RECV", $"forage state for {host.Count} island(s) from the host");
                    break;
                }
                case KindForageSpot:
                {
                    string name = reader.ReadString();
                    int index = reader.ReadInt32();
                    int day = reader.ReadInt32();
                    if (IsHost) SendToAllExcept(sender, KindForageSpot, w => { w.Write(name); w.Write(index); w.Write(day); });
                    else if (!_forageBaselined) return;
                    ApplySpot(name, index, day);
                    break;
                }
            }
        }

        private void ApplySpot(string name, int index, int day)
        {
            if (!ForageOk || index < 0) return;
            foreach (var kvp in ForageIslands())
            {
                if (kvp.Key.name != name) continue;
                IList spots = kvp.Value;
                if (index >= spots.Count) return;
                object spot = spots[index];
                _spotNextDay.SetValue(spot, day);
                if (day != 0 && _spotSpawned.GetValue(spot) is ShipItem copy && copy != null && copy.held == null)
                {
                    // Taken on another machine: this machine's unpicked copy of it goes.
                    UnityEngine.Object.Destroy(copy.gameObject);
                    _spotSpawned.SetValue(spot, null);
                }
                _forageSave.Invoke(kvp.Key, null);
                if (!_syncedForage.TryGetValue(name, out var last) || last.Length != spots.Count)
                {
                    last = new int[spots.Count];
                    for (int i = 0; i < last.Length; i++) last[i] = (int)_spotNextDay.GetValue(spots[i]);
                    _syncedForage[name] = last;
                }
                last[index] = day;
                return;
            }
        }

        public override void Reset()
        {
            // _hostSeed is left alone: it is set before the join's load, which can sit on either side of a reset,
            // and it expires by itself.
            _syncedForage.Clear();
            _forageBaselined = false;
        }
    }
}
