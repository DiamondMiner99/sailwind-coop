using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Better Storm (DogEggz.BetterStorm) adds nine storms to WeatherStorms.storms. Co-op already sends every
    /// storm's position and active bit by its place in that array, and wind runs on the host only, so most of
    /// the mod arrives with the weather packet. What did not:
    ///
    /// Movement. The mod prefixes WanderingStorm.Update for its own storms and so does co-op; whichever prefix
    /// ran first decided whether a guest moved, reset and re-rolled the storms itself. A guest now never runs
    /// ModStormController.CustomUpdate. It runs only the cloud switch from the end of that method, once a
    /// second, off the host's position and active bit.
    ///
    /// Which storms are switched on. That is a config toggle per storm, and a storm switched off on a guest
    /// is an inactive object the host's weather cannot show. A guest takes the host's toggles for the session
    /// (BetterStormPlugin.IsEnabled answers with the host's value) and gets its own back on leaving.
    ///
    /// Awake or dormant. Each storm rolls a chance when it comes around, on each machine. The Magnetic
    /// Mist's aurora and cloud read that roll directly, so the host's rolls are sent and written over the
    /// guest's.
    ///
    /// Left alone: the mist's follow and cooldown state (movement only, and the host moves it), lightning
    /// strike positions and the storm music (per machine in the base game too), sandstorm dirt (each machine
    /// dirties its own copy, as it does with the base game's dirt), and rain into the hull (the host owns the
    /// water level).
    ///
    /// Join gate segment BS=version: both ends need the same nine storms in the same order. Read at 1.2.4, checked against 1.2.5.
    /// </summary>
    public sealed class BetterStormCompat : CompatModule
    {
        public override byte Id => 2;
        public override string Name => "Better Storm";
        public override string Guid => "DogEggz.BetterStorm";
        protected override string Summary => "Guests take the host's storms: where they are, which are switched on and which are awake.";
        public override string SegmentKey => "BS";
        public override string Segment => "BS=" + Version;

        private const byte KindEnabled = 0;
        private const byte KindChance = 1;

        private static BetterStormCompat _self;

        private Type _controllerType, _idType;
        private MethodInfo _customUpdate, _setEmission, _applyMistCloud, _showsCloud, _cloudDistance;
        private MethodInfo _isEnabled, _applyEnabledState;
        private FieldInfo _player, _mistCloudShown, _defKind;
        private PropertyInfo _definitionProp, _pluginInstance;
        private FieldInfo _chanceCustom;
        private Array _idValues;
        private object _mistKind;

        private readonly Dictionary<WanderingStorm, Component> _controllers = new Dictionary<WanderingStorm, Component>();
        private readonly Dictionary<Component, float> _nextCloudCheck = new Dictionary<Component, float>();

        private int _hostEnabled = -1;      // guest: the host's toggles, -1 before they arrive
        private byte[] _hostChance;         // guest: the host's rolls
        private int _sentEnabled = -1;      // host
        private byte[] _sentChance;         // host
        private float _nextPoll;
        private bool _warnedCount;

        protected override bool Resolve()
        {
            _self = this;
            var asm = ModAssembly;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            _controllerType = asm.GetType("BetterStorm.ModStormController");
            _idType = asm.GetType("BetterStorm.CustomStormId");
            var pluginType = asm.GetType("BetterStorm.BetterStormPlugin");
            var factoryType = asm.GetType("BetterStorm.ModStormFactory");
            var chanceType = asm.GetType("BetterStorm.StormChance");
            var defType = asm.GetType("BetterStorm.StormDefinition");
            var kindType = asm.GetType("BetterStorm.StormKind");
            if (_controllerType == null || _idType == null || pluginType == null || factoryType == null ||
                chanceType == null || defType == null || kindType == null) return false;

            _customUpdate = _controllerType.GetMethod("CustomUpdate", Any, null, Type.EmptyTypes, null);
            _setEmission = _controllerType.GetMethod("SetParticleEmission", Any, null, new[] { typeof(bool) }, null);
            _applyMistCloud = _controllerType.GetMethod("ApplyMistCloud", Any, null, Type.EmptyTypes, null);
            _showsCloud = _controllerType.GetProperty("ShowsCloud", Any)?.GetGetMethod(true);
            _cloudDistance = _controllerType.GetProperty("CloudDistance", Any)?.GetGetMethod(true);
            _player = _controllerType.GetField("player", Any);
            _mistCloudShown = _controllerType.GetField("mistCloudShown", Any);
            _definitionProp = _controllerType.GetProperty("Definition", Any);
            _defKind = defType.GetField("Kind", Any);
            _isEnabled = pluginType.GetMethod("IsEnabled", Any, null, new[] { _idType }, null);
            _pluginInstance = pluginType.GetProperty("Instance", Any);
            _applyEnabledState = factoryType.GetMethod("ApplyEnabledState", Any, null, Type.EmptyTypes, null);
            _chanceCustom = chanceType.GetField("custom", Any);
            _idValues = Enum.GetValues(_idType);
            try { _mistKind = Enum.Parse(kindType, "MagneticMist"); } catch { _mistKind = null; }

            return _customUpdate != null && _setEmission != null && _applyMistCloud != null && _showsCloud != null &&
                   _cloudDistance != null && _player != null && _mistCloudShown != null && _definitionProp != null &&
                   _defKind != null && _isEnabled != null && _pluginInstance != null && _applyEnabledState != null &&
                   _chanceCustom != null && _mistKind != null && _idValues.Length > 0 && _idValues.Length <= 31 &&
                   _player.FieldType == typeof(Transform) && _mistCloudShown.FieldType == typeof(bool);
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(_customUpdate, prefix: new HarmonyMethod(typeof(BetterStormCompat), nameof(CustomUpdatePrefix)));
            harmony.Patch(_isEnabled, postfix: new HarmonyMethod(typeof(BetterStormCompat), nameof(IsEnabledPostfix)));
        }

        private static bool GuestNow =>
            _self != null && _self.Enabled && Plugin.IsMultiplayer && !Plugin.IsHost && !Patches.WeatherPatches.LocalWeatherOverride;

        // The mod's whole storm update. Reached on a guest only when the mod's WanderingStorm.Update prefix ran
        // before co-op's.
        private static bool CustomUpdatePrefix(Component __instance)
        {
            if (!GuestNow) return true;
            try { _self.CloudCheck(__instance); }
            catch (Exception e) { _self.Disable("the guest storm update threw: " + e.Message); }
            return false;
        }

        private static void IsEnabledPostfix(object[] __args, ref bool __result)
        {
            if (!GuestNow || _self._hostEnabled < 0 || __args == null || __args.Length == 0) return;
            int i = Convert.ToInt32(__args[0]);
            if (i >= 0 && i < 31) __result = (_self._hostEnabled & (1 << i)) != 0;
        }

        /// <summary>
        /// Called from co-op's own WanderingStorm.Update prefix on a guest, which may run before the mod's and
        /// skip it. True when the storm is one of the mod's and was handled here.
        /// </summary>
        public static bool GuestUpdate(WanderingStorm storm)
        {
            var self = _self;
            if (self == null || !self.Enabled || storm == null) return false;
            if (!self._controllers.TryGetValue(storm, out var controller))
                self._controllers[storm] = controller = storm.GetComponent(self._controllerType);
            if (controller == null) return false;
            try { self.CloudCheck(controller); }
            catch (Exception e) { self.Disable("the guest storm update threw: " + e.Message); return false; }
            return true;
        }

        // The tail of ModStormController.CustomUpdate: the cloud layers follow distance and the active bit.
        private void CloudCheck(Component controller)
        {
            if (!GameState.playing) return;
            float now = Time.time;
            if (_nextCloudCheck.TryGetValue(controller, out float next) && now < next) return;
            _nextCloudCheck[controller] = now + 1f;

            var player = _player.GetValue(controller) as Transform;
            if (player == null)
            {
                if (Camera.main == null) return;
                player = Camera.main.transform;
                _player.SetValue(controller, player);
            }

            Vector3 flat = controller.transform.position - player.position;
            flat.y = 0f;
            bool shows = (bool)_showsCloud.Invoke(controller, null);
            bool mist = Equals(_defKind.GetValue(_definitionProp.GetValue(controller, null)), _mistKind);
            if (mist && shows && !(bool)_mistCloudShown.GetValue(controller)) _applyMistCloud.Invoke(controller, null);
            _mistCloudShown.SetValue(controller, shows);
            float reach = (float)_cloudDistance.Invoke(controller, null);
            _setEmission.Invoke(controller, new object[] { shows && flat.magnitude <= reach });
        }

        public override void Tick()
        {
            if (!InSession) return;
            float now = Time.unscaledTime;
            if (now < _nextPoll) return;
            _nextPoll = now + 1f;

            if (!IsHost)
            {
                // A load on this machine forgets the rolls; the host's are put back.
                if (_hostChance != null) WriteChance(_hostChance);
                return;
            }

            int enabled = ReadEnabled();
            if (enabled >= 0 && enabled != _sentEnabled)
            {
                _sentEnabled = enabled;
                SendToAll(KindEnabled, w => w.Write(enabled));
                Verbose("SEND", $"storm toggles 0x{enabled:X}");
            }
            var chance = ReadChance();
            if (chance != null && !Same(chance, _sentChance))
            {
                _sentChance = chance;
                SendToAll(KindChance, w => { w.Write((byte)chance.Length); w.Write(chance); });
                Verbose("SEND", "storm rolls " + BitConverter.ToString(chance));
            }

            if (!_warnedCount)
            {
                var storms = WeatherStorms.instance != null
                    ? Traverse.Create(WeatherStorms.instance).Field("storms").GetValue<WanderingStorm[]>() : null;
                if (storms != null && storms.Length > 32)
                {
                    _warnedCount = true;
                    Plugin.Log.LogWarning($"{Tag} {storms.Length} storms exist and the crew is told about the first 32 being active. " +
                                          "A storm past that shows as active to the crew only while it is the nearest one.");
                }
            }
        }

        public override void ResyncTo(SteamId peer)
        {
            int enabled = ReadEnabled();
            if (enabled >= 0) SendTo(peer, KindEnabled, w => w.Write(enabled));
            var chance = ReadChance();
            if (chance != null) SendTo(peer, KindChance, w => { w.Write((byte)chance.Length); w.Write(chance); });
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (IsHost) return;
            if (kind == KindEnabled)
            {
                int enabled = reader.ReadInt32();
                if (enabled < 0 || enabled == _hostEnabled) return;
                _hostEnabled = enabled;
                Verbose("RECV", $"storm toggles 0x{enabled:X}");
                _applyEnabledState.Invoke(null, null);
            }
            else if (kind == KindChance)
            {
                int n = reader.ReadByte();
                var chance = reader.ReadBytes(n);
                if (chance.Length != n) return;
                _hostChance = chance;
                WriteChance(chance);
            }
        }

        public override void Reset()
        {
            bool hadHost = _hostEnabled >= 0;
            _hostEnabled = -1;
            _hostChance = null;
            _sentEnabled = -1;
            _sentChance = null;
            _controllers.Clear();
            _nextCloudCheck.Clear();
            // IsEnabled answers from this machine's config again; switch the storms to match it.
            if (hadHost && _applyEnabledState != null)
            {
                try { _applyEnabledState.Invoke(null, null); }
                catch (Exception e) { Plugin.Log.LogWarning($"{Tag} Could not put this machine's storm toggles back: {e.Message}"); }
            }
        }

        private int ReadEnabled()
        {
            object plugin = _pluginInstance.GetValue(null, null);
            if (plugin == null) return -1;
            int bits = 0;
            foreach (object id in _idValues)
                if ((bool)_isEnabled.Invoke(plugin, new[] { id })) bits |= 1 << Convert.ToInt32(id);
            return bits;
        }

        private byte[] ReadChance()
        {
            if (!(_chanceCustom.GetValue(null) is Array states)) return null;
            var bytes = new byte[states.Length];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(states.GetValue(i));
            return bytes;
        }

        private void WriteChance(byte[] chance)
        {
            if (!(_chanceCustom.GetValue(null) is Array states) || states.Length != chance.Length) return;
            Type stateType = states.GetType().GetElementType();
            for (int i = 0; i < chance.Length; i++)
            {
                // 0 is "not rolled yet": written here it would make this machine roll for itself.
                if (chance[i] == 0 || Convert.ToByte(states.GetValue(i)) == chance[i]) continue;
                // IsDefined wants the enum's own underlying type, and throws for any other.
                if (!Enum.IsDefined(stateType, Convert.ChangeType(chance[i], Enum.GetUnderlyingType(stateType)))) continue;
                states.SetValue(Enum.ToObject(stateType, chance[i]), i);
            }
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
