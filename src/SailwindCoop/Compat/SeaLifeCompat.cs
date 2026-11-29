using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Sea Life (BryanP-JP19, com.yourname.sailwind.sealifeplugin) spawns whales, dolphins and orcas around the
    /// local player on a timer and steers each one itself. Every machine rolled its own animals, so a crewmate
    /// pointed at a whale that existed only for them.
    ///
    /// The host's animals are the crew's (decided 2026-11-18). The host gives each of its animals an id, announces
    /// it with its species, size and place, and then sends every animal's place, heading and animation four times
    /// a second. A guest stops spawning its own once the host has said it runs Sea Life, removes the ones it had,
    /// and builds the host's from its own copy of the mod's models. A guest's copy carries the mod's own animal
    /// component, switched off, so the species' look and effects are set up by the mod's code, and a small driver
    /// from this file moves it between the host's samples.
    ///
    /// Animations follow the host's animator state (swim, surface, breach) and its swim and bend values.
    ///
    /// Limits: animals appear around the host, not around a guest sailing elsewhere, and wake riding follows the
    /// host's boat. Whales that Random Encounters drives through this mod's classes are left alone on both ends.
    /// A host without the mod changes nothing for a guest who has it. No join gate. Read at 0.1.20.
    /// </summary>
    public sealed class SeaLifeCompat : CompatModule
    {
        public override byte Id => 12;
        public override string Name => "Sea Life";
        public override string Guid => "com.yourname.sailwind.sealifeplugin";
        protected override string Summary => "The crew sees the host's sea animals.";

        private const byte KindHello = 0;     // host -> joiner: the host runs Sea Life; stop spawning your own
        private const byte KindSpawn = 1;
        private const byte KindPose = 2;
        private const byte KindDespawn = 3;

        private const float PoseInterval = 0.25f;
        private const int PosesPerPacket = 30;

        private static SeaLifeCompat _self;

        private Type _pluginType, _aiType, _effectType;
        private PropertyInfo _pluginInstance, _aiSpecies;
        private FieldInfo _species, _naturalAnimals, _activeAnimals, _aiExternallyManaged, _allAnimals;
        private FieldInfo _spPrefabName, _spPrefab, _spController, _spSwimParameter, _spFinWhale, _spOrca;
        private MethodInfo _trySpawn, _aiInitialize, _setEffectRoot;

        // Host
        private readonly Dictionary<Component, int> _hostIds = new Dictionary<Component, int>();
        private readonly List<Component> _hostScratch = new List<Component>();
        private int _nextId = 1;
        private float _nextPose;
        // Looked up once per animal: asking an Animator for its parameters makes a new array every time.
        private sealed class HostAnim { public Animator Animator; public int SwimHash, BendHash; public bool HasSwim, HasBend; }
        private readonly Dictionary<Component, HostAnim> _hostAnims = new Dictionary<Component, HostAnim>();

        // Guest
        private bool _hostHasMod;
        private readonly Dictionary<int, SeaLifeGhost> _ghosts = new Dictionary<int, SeaLifeGhost>();

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var asm = ModAssembly;
            _pluginType = asm.GetType("SeaLifePlugin");
            _aiType = asm.GetType("MarineAnimalAI");
            var speciesType = asm.GetType("MarineSpecies");
            _effectType = asm.GetType("EffectController");   // optional
            if (_pluginType == null || _aiType == null || speciesType == null) return false;

            _pluginInstance = _pluginType.GetProperty("Instance", Any);
            _species = _pluginType.GetField("species", Any);
            _naturalAnimals = _pluginType.GetField("naturalAnimals", Any);
            _activeAnimals = _pluginType.GetField("activeAnimals", Any);
            _trySpawn = _pluginType.GetMethod("TrySpawnNaturalEncounter", Any, null, Type.EmptyTypes, null);
            _allAnimals = _aiType.GetField("ActiveAnimals", Any);
            _aiSpecies = _aiType.GetProperty("Species", Any);
            _aiExternallyManaged = _aiType.GetField("externallyManaged", Any);
            _aiInitialize = _aiType.GetMethod("Initialize", Any);
            _spPrefabName = speciesType.GetField("PrefabName", Any);
            _spPrefab = speciesType.GetField("Prefab", Any);
            _spController = speciesType.GetField("ControllerType", Any);
            _spSwimParameter = speciesType.GetField("SwimSpeedParameter", Any);
            _spFinWhale = speciesType.GetField("HasFinWhaleAnimations", Any);
            _spOrca = speciesType.GetField("OrcaAppearanceAndAnimations", Any);
            if (_effectType != null) _setEffectRoot = _effectType.GetMethod("SetEffectRoot", Any, null, new[] { typeof(Transform) }, null);

            return _pluginInstance != null && _species != null && _naturalAnimals != null && _activeAnimals != null &&
                   _trySpawn != null && _allAnimals != null && _aiSpecies != null && _aiExternallyManaged != null &&
                   _aiInitialize != null && _aiInitialize.GetParameters().Length == 3 &&
                   _spPrefabName != null && _spPrefab != null && _spController != null && _spSwimParameter != null &&
                   typeof(IList).IsAssignableFrom(_allAnimals.FieldType) &&
                   typeof(IList).IsAssignableFrom(_naturalAnimals.FieldType) &&
                   typeof(IList).IsAssignableFrom(_activeAnimals.FieldType);
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(_trySpawn, prefix: new HarmonyMethod(typeof(SeaLifeCompat), nameof(TrySpawnPrefix)));
        }

        // A guest whose host runs Sea Life never rolls its own animals.
        private static bool TrySpawnPrefix()
        {
            var self = _self;
            return self == null || !self.Enabled || !Plugin.IsMultiplayer || Plugin.IsHost || !self._hostHasMod;
        }

        private static Vector3 Offset =>
            FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;

        // === Host ===

        public override void Tick()
        {
            if (!InSession) return;
            if (!IsHost) { GuestTick(); return; }
            float now = Time.unscaledTime;
            if (now < _nextPose) return;
            _nextPose = now + PoseInterval;
            if (!(_allAnimals.GetValue(null) is IList all)) return;

            // New animals, and the list of live ones.
            _hostScratch.Clear();
            List<Component> born = null;
            foreach (object o in all)
            {
                var ai = o as Component;
                if (ai == null) continue;
                // Whales another mod drives through these classes are that mod's business on every machine.
                if ((bool)_aiExternallyManaged.GetValue(ai)) continue;
                _hostScratch.Add(ai);
                if (_hostIds.ContainsKey(ai)) continue;
                _hostIds[ai] = _nextId++;
                (born ?? (born = new List<Component>())).Add(ai);
            }
            if (born != null) SendSpawns(born, null);

            // Gone animals.
            List<Component> gone = null;
            foreach (var kvp in _hostIds)
                if (kvp.Key == null) (gone ?? (gone = new List<Component>())).Add(kvp.Key);
            if (gone != null)
            {
                // A destroyed component compares equal to null but is still its own dictionary key.
                foreach (var dead in gone)
                {
                    int id = _hostIds[dead];
                    _hostIds.Remove(dead);
                    _hostAnims.Remove(dead);
                    SendToAll(KindDespawn, w => w.Write(id));
                }
            }

            if (Plugin.ConnectedGuestCount == 0 || _hostScratch.Count == 0) return;
            Vector3 offset = Offset;
            for (int start = 0; start < _hostScratch.Count; start += PosesPerPacket)
            {
                int from = start, count = Math.Min(PosesPerPacket, _hostScratch.Count - start);
                SendToAll(KindPose, w =>
                {
                    w.Write((byte)count);
                    for (int i = from; i < from + count; i++) WritePose(w, _hostScratch[i], offset);
                }, reliable: false);
            }
        }

        private void WritePose(BinaryWriter w, Component ai, Vector3 offset)
        {
            Vector3 real = ai.transform.position - offset;
            w.Write(_hostIds[ai]);
            w.Write(real.x); w.Write(real.y); w.Write(real.z);
            w.Write(ai.transform.eulerAngles.y);
            if (!_hostAnims.TryGetValue(ai, out var anim) || anim.Animator == null)
            {
                anim = new HostAnim { Animator = ai.GetComponentInChildren<Animator>(true) };
                if (anim.Animator != null && anim.Animator.isActiveAndEnabled)
                {
                    string swimName = _spSwimParameter.GetValue(_aiSpecies.GetValue(ai, null)) as string;
                    anim.HasSwim = !string.IsNullOrEmpty(swimName) && HasFloat(anim.Animator, swimName);
                    if (anim.HasSwim) anim.SwimHash = Animator.StringToHash(swimName);
                    anim.HasBend = HasFloat(anim.Animator, "BendAmount");
                    if (anim.HasBend) anim.BendHash = Animator.StringToHash("BendAmount");
                    _hostAnims[ai] = anim;   // kept only once the animator could be read
                }
            }
            var animator = anim.Animator;
            int state = 0;
            float swim = 1f, bend = 0f;
            if (animator != null && animator.isActiveAndEnabled && animator.layerCount > 0)
            {
                state = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
                if (anim.HasSwim) swim = animator.GetFloat(anim.SwimHash);
                if (anim.HasBend) bend = animator.GetFloat(anim.BendHash);
            }
            w.Write(state);
            w.Write((byte)Mathf.Clamp(Mathf.RoundToInt(swim * 100f), 0, 255));
            w.Write((sbyte)Mathf.Clamp(Mathf.RoundToInt(bend * 100f), -127, 127));
        }

        private static bool HasFloat(Animator animator, string name)
        {
            foreach (var p in animator.parameters)
                if (p.type == AnimatorControllerParameterType.Float && p.name == name) return true;
            return false;
        }

        private void SendSpawns(List<Component> animals, SteamId? only)
        {
            Vector3 offset = Offset;
            Action<BinaryWriter> write = w =>
            {
                w.Write(animals.Count);
                foreach (var ai in animals)
                {
                    object species = _aiSpecies.GetValue(ai, null);
                    Vector3 real = ai.transform.position - offset;
                    w.Write(_hostIds[ai]);
                    w.Write(_spPrefabName.GetValue(species) as string ?? "");
                    w.Write(ai.transform.localScale.x);
                    w.Write(real.x); w.Write(real.y); w.Write(real.z);
                    w.Write(ai.transform.eulerAngles.y);
                }
            };
            if (only.HasValue) SendTo(only.Value, KindSpawn, write);
            else SendToAll(KindSpawn, write);
        }

        public override void ResyncTo(SteamId peer)
        {
            SendTo(peer, KindHello, null);
            var live = new List<Component>();
            foreach (var kvp in _hostIds) if (kvp.Key != null) live.Add(kvp.Key);
            if (live.Count > 0) SendSpawns(live, peer);
        }

        // === Guest ===

        private void GuestTick()
        {
            if (_ghosts.Count == 0) return;
            // The host despawns an animal with a message; one that stopped being mentioned is gone all the same.
            List<int> stale = null;
            float now = Time.unscaledTime;
            foreach (var kvp in _ghosts)
                if (kvp.Value == null || now - kvp.Value.LastHeard > 20f) (stale ?? (stale = new List<int>())).Add(kvp.Key);
            if (stale == null) return;
            foreach (int id in stale) RemoveGhost(id);
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (IsHost) return;
            switch (kind)
            {
                case KindHello:
                    if (!_hostHasMod)
                    {
                        _hostHasMod = true;
                        RemoveOwnAnimals();
                    }
                    break;
                case KindSpawn:
                {
                    int count = reader.ReadInt32();
                    if (count < 0 || count > 512) throw new InvalidDataException($"animal count {count}");
                    for (int i = 0; i < count; i++)
                    {
                        int id = reader.ReadInt32();
                        string prefabName = reader.ReadString();
                        float scale = reader.ReadSingle();
                        var real = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        float yaw = reader.ReadSingle();
                        if (!_hostHasMod) { _hostHasMod = true; RemoveOwnAnimals(); }
                        SpawnGhost(id, prefabName, scale, real, yaw);
                    }
                    break;
                }
                case KindPose:
                {
                    int count = reader.ReadByte();
                    Vector3 offset = Offset;
                    for (int i = 0; i < count; i++)
                    {
                        int id = reader.ReadInt32();
                        var real = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        float yaw = reader.ReadSingle();
                        int state = reader.ReadInt32();
                        float swim = reader.ReadByte() / 100f;
                        float bend = reader.ReadSByte() / 100f;
                        if (_ghosts.TryGetValue(id, out var ghost) && ghost != null) ghost.Hear(real, yaw, state, swim, bend);
                    }
                    break;
                }
                case KindDespawn:
                    RemoveGhost(reader.ReadInt32());
                    break;
            }
        }

        private void RemoveOwnAnimals()
        {
            try
            {
                object plugin = _pluginInstance.GetValue(null, null);
                if (plugin == null) return;
                // Only what the mod spawned by itself: its natural list. Whales another mod owns are not in it.
                if (_naturalAnimals.GetValue(plugin) is IList natural)
                {
                    foreach (object o in natural)
                        if (o is GameObject go && go != null) UnityEngine.Object.Destroy(go);
                    natural.Clear();
                }
                Verbose("APPLY", "the host runs Sea Life; this machine's own animals are removed");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{Tag} Could not remove this machine's own animals: {e.Message}"); }
        }

        private object FindSpecies(string prefabName)
        {
            object plugin = _pluginInstance.GetValue(null, null);
            if (plugin == null || !(_species.GetValue(plugin) is Array list)) return null;
            foreach (object s in list)
                if (s != null && (_spPrefabName.GetValue(s) as string) == prefabName) return s;
            return null;
        }

        private void SpawnGhost(int id, string prefabName, float scale, Vector3 real, float yaw)
        {
            if (_ghosts.TryGetValue(id, out var existing) && existing != null) return;
            if (float.IsNaN(real.x) || float.IsNaN(real.y) || float.IsNaN(real.z) || scale <= 0f || scale > 50f) return;
            object species = FindSpecies(prefabName);
            var prefab = species != null ? _spPrefab.GetValue(species) as GameObject : null;
            var controller = species != null ? _spController.GetValue(species) as Type : null;
            if (prefab == null || controller == null || !_aiType.IsAssignableFrom(controller))
            {
                Verbose("APPLY", $"no model here for {prefabName}; that animal is not shown");
                return;
            }

            var world = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            var animal = UnityEngine.Object.Instantiate(prefab, real + Offset, Quaternion.Euler(0f, yaw, 0f));
            animal.name = prefabName + " [crew]";
            if (world != null) animal.transform.SetParent(world, true);
            foreach (var c in animal.GetComponentsInChildren<Collider>(true)) c.isTrigger = true;

            // The clips of these species call animation events; without the mod's receiver Unity logs an error
            // for every one.
            bool events = (_spFinWhale != null && (bool)_spFinWhale.GetValue(species)) || (_spOrca != null && (bool)_spOrca.GetValue(species));
            var animator = animal.GetComponentInChildren<Animator>(true);
            if (events && _effectType != null && _setEffectRoot != null)
            {
                var receiver = animator != null ? animator.gameObject : animal;
                var effects = receiver.GetComponent(_effectType) ?? receiver.AddComponent(_effectType);
                _setEffectRoot.Invoke(effects, new object[] { animal.transform });
            }

            // The mod's own component sets up the species' look. It never runs: the host steers this animal.
            var ai = animal.AddComponent(controller) as Behaviour;
            try { _aiInitialize.Invoke(ai, new object[] { species, Camera.main != null ? Camera.main.transform : null, null }); }
            catch (Exception e) { Verbose("APPLY", $"the mod's setup for {prefabName} threw: {e.InnerException?.Message ?? e.Message}"); }
            if (ai != null) ai.enabled = false;
            if (_allAnimals.GetValue(null) is IList all) all.Remove(ai);   // not one of this machine's own animals

            animal.transform.localScale = prefab.transform.localScale * (scale / Mathf.Max(0.0001f, prefab.transform.localScale.x));

            var ghost = animal.AddComponent<SeaLifeGhost>();
            ghost.Begin(real, yaw, animator, _spSwimParameter.GetValue(species) as string);
            _ghosts[id] = ghost;
        }

        private void RemoveGhost(int id)
        {
            if (!_ghosts.TryGetValue(id, out var ghost)) return;
            _ghosts.Remove(id);
            if (ghost != null) UnityEngine.Object.Destroy(ghost.gameObject);
        }

        public override void Reset()
        {
            foreach (var kvp in _ghosts)
                if (kvp.Value != null) UnityEngine.Object.Destroy(kvp.Value.gameObject);
            _ghosts.Clear();
            _hostIds.Clear();
            _hostAnims.Clear();
            _hostScratch.Clear();
            _hostHasMod = false;
            _nextId = 1;
        }
    }

    /// <summary>
    /// Moves a guest's copy of one of the host's sea animals between the host's samples. Positions are kept in
    /// real coordinates so a floating origin shift between two samples does not throw the animal across the sea.
    /// </summary>
    public sealed class SeaLifeGhost : MonoBehaviour
    {
        public float LastHeard { get; private set; }

        private Vector3 _fromReal, _toReal;
        private float _fromYaw, _toYaw;
        private float _heardAt, _span = 0.25f;
        private Animator _animator;
        private int _swimHash, _bendHash;
        private bool _hasSwim, _hasBend;
        private int _state;

        public void Begin(Vector3 real, float yaw, Animator animator, string swimParameter)
        {
            _fromReal = _toReal = real;
            _fromYaw = _toYaw = yaw;
            _heardAt = LastHeard = Time.unscaledTime;
            _animator = animator;
            if (animator == null) return;
            foreach (var p in animator.parameters)
            {
                if (p.type != AnimatorControllerParameterType.Float) continue;
                if (p.name == swimParameter) { _hasSwim = true; _swimHash = Animator.StringToHash(p.name); }
                if (p.name == "BendAmount") { _hasBend = true; _bendHash = Animator.StringToHash(p.name); }
            }
        }

        public void Hear(Vector3 real, float yaw, int state, float swim, float bend)
        {
            if (float.IsNaN(real.x) || float.IsNaN(real.y) || float.IsNaN(real.z) || float.IsNaN(yaw)) return;
            float now = Time.unscaledTime;
            Vector3 offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            _fromReal = transform.position - offset;
            _fromYaw = transform.eulerAngles.y;
            _toReal = real;
            _toYaw = yaw;
            _span = Mathf.Clamp(now - LastHeard, 0.1f, 1f);
            _heardAt = LastHeard = now;
            // Too far behind to glide there: a late join, or a long stall.
            if ((_toReal - _fromReal).sqrMagnitude > 150f * 150f) { _fromReal = _toReal; _fromYaw = _toYaw; }

            if (_animator == null || !_animator.isActiveAndEnabled) return;
            if (_hasSwim) _animator.SetFloat(_swimHash, swim);
            if (_hasBend) _animator.SetFloat(_bendHash, bend);
            if (state != 0 && state != _state && _animator.layerCount > 0)
            {
                _state = state;
                if (_animator.HasState(0, state) && _animator.GetCurrentAnimatorStateInfo(0).shortNameHash != state)
                    _animator.CrossFadeInFixedTime(state, 0.25f, 0);
            }
        }

        private void Update()
        {
            float t = Mathf.Clamp01((Time.unscaledTime - _heardAt) / _span);
            Vector3 offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            transform.position = Vector3.Lerp(_fromReal, _toReal, t) + offset;
            transform.rotation = Quaternion.Euler(0f, Mathf.LerpAngle(_fromYaw, _toYaw, t), 0f);
        }
    }
}
