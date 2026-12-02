using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using SailwindCoop.Debug;
using SailwindCoop.Networking.Packets;
using Steamworks;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// (v0.7.0) Base for a compat module that talks on the shared ModCompat packet. The earlier modules
    /// (MusicMod, Sail Damage, FurstMate) each took a packet id and five hand-written hook lines; the packet
    /// type is one byte and the ids ran out, so the modules of this round share one id and one set of hooks.
    ///
    /// A module is found by its plugin GUID, resolves what it needs by reflection, and turns itself off with
    /// one warning when anything is missing or throws. Each has a switch under [ModCompat] in the config.
    /// </summary>
    public abstract class CompatModule
    {
        /// <summary>Wire id on the ModCompat packet. Never reuse or renumber one.</summary>
        public abstract byte Id { get; }
        /// <summary>The mod's name as players know it. Used in the log and as the config key.</summary>
        public abstract string Name { get; }
        /// <summary>BepInEx GUID of the mod this module serves.</summary>
        public abstract string Guid { get; }
        /// <summary>False for a module that also has work on a machine without the mod.</summary>
        protected virtual bool NeedsMod => true;
        /// <summary>What the config switch's description says the module does.</summary>
        protected abstract string Summary { get; }

        public bool Installed { get; private set; }
        public bool Enabled { get; private set; }
        /// <summary>
        /// True once the module came up at startup, and for the rest of the process. The join gate segment
        /// follows this and not Enabled: a module that fails in the middle of a session switches itself off,
        /// and if its segment went with it the host's token would stop matching the one it published when the
        /// lobby was made, refusing every later joiner over a mod that both of them have.
        /// </summary>
        public bool Gated { get; private set; }
        public string Version { get; private set; } = "";
        protected Assembly ModAssembly { get; private set; }
        protected string Tag => "[" + Name + "]";

        /// <summary>This module's segment of the join gate token, or empty for none. Read after Init.</summary>
        public virtual string Segment => "";
        /// <summary>The segment's key (the part before '='), so a refusal can name the mod.</summary>
        public virtual string SegmentKey => null;

        public void Init(ConfigFile config)
        {
            Installed = false;
            Enabled = false;
            Gated = false;
            try
            {
                var toggle = config.Bind("ModCompat", Name.Replace(" ", "").Replace("'", ""), true,
                    Summary + " Turn off to leave " + Name + " alone in a session.");
                BepInEx.PluginInfo info = null;
                if (!string.IsNullOrEmpty(Guid))
                    BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out info);
                Installed = info != null;
                if (Installed)
                {
                    Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : "?";
                    ModAssembly = info.Instance != null ? info.Instance.GetType().Assembly : null;
                }
                if (!Installed && NeedsMod) return;
                if (!toggle.Value)
                {
                    Plugin.Log.LogInfo($"{Tag} Switched off in the config.");
                    return;
                }
                if (Installed && ModAssembly == null && NeedsMod)
                {
                    Plugin.Log.LogWarning($"{Tag} v{Version} is listed but did not load. Its co-op support is off.");
                    return;
                }
                Enabled = Resolve();
                Gated = Enabled;
                if (!Installed) return;
                if (Enabled) Plugin.Log.LogInfo($"{Tag} v{Version} detected; co-op support on.");
                else Plugin.Log.LogWarning($"{Tag} v{Version} detected, but its members did not resolve. " +
                                           "Its co-op support is off. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                Enabled = false;
                Plugin.Log.LogWarning($"{Tag} Detection threw. Its co-op support is off. " + e);
            }
        }

        /// <summary>Look up every reflected member. False turns the module off.</summary>
        protected abstract bool Resolve();

        public void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (!Enabled) return;
            try { Patch(harmony); }
            catch (Exception e)
            {
                Disable("patching threw: " + e);
            }
        }

        protected virtual void Patch(HarmonyLib.Harmony harmony) { }
        /// <summary>Every frame of a session, from the item tick.</summary>
        public virtual void Tick() { }
        /// <summary>Session over: drop state and put back anything changed for the session.</summary>
        public virtual void Reset() { }
        /// <summary>Host: a guest finished joining and needs this module's whole state.</summary>
        public virtual void ResyncTo(SteamId peer) { }
        /// <summary>Host: values to publish as lobby data, readable by a guest before it joins.</summary>
        public virtual void WriteLobbyData(Action<string, string> set) { }
        /// <summary>
        /// True for a module that has to read the host's lobby data before the guest's world loads. Only then
        /// does a title-screen join spend time looking the lobby up first.
        /// </summary>
        public virtual bool WantsHostDataBeforeLoad => false;
        /// <summary>The host's lobby data is known and this machine's world is about to load for a join.</summary>
        public virtual void BeforeJoinLoad(Func<string, string> hostData) { }
        /// <summary>Guest: reasons this machine cannot join this host as it stands, or null.</summary>
        public virtual List<string> JoinRefusal(Func<string, string> hostData) { return null; }
        /// <summary>Session over: put back any config values borrowed from the host. Runs before auto-save returns.</summary>
        public virtual void RestoreSettings() { }
        /// <summary>A packet for this module. The host relays for itself where a module needs it.</summary>
        public virtual void OnPacket(SteamId sender, byte kind, BinaryReader reader) { }

        /// <summary>Turn the module off for the rest of the process after a failure at run time.</summary>
        protected internal void Disable(string why)
        {
            if (!Enabled) return;
            Enabled = false;
            Plugin.Log.LogWarning($"{Tag} Co-op support switched off: {why}");
        }

        protected bool InSession => Enabled && Plugin.IsMultiplayer;
        protected bool IsHost => Plugin.IsHost;

        // === Sending ===

        protected void SendToAll(byte kind, Action<BinaryWriter> write, bool reliable = true)
        {
            Plugin.NetworkManager?.SendToAll(PacketType.ModCompat, w => Frame(w, kind, write), reliable);
        }

        protected void SendTo(SteamId peer, byte kind, Action<BinaryWriter> write, bool reliable = true)
        {
            Plugin.NetworkManager?.SendPacket(peer, PacketType.ModCompat, w => Frame(w, kind, write), reliable);
        }

        /// <summary>Host: pass a guest's message on to the rest of the crew.</summary>
        protected void SendToAllExcept(SteamId origin, byte kind, Action<BinaryWriter> write, bool reliable = true)
        {
            Plugin.NetworkManager?.SendToAllExcept(origin, PacketType.ModCompat, w => Frame(w, kind, write), reliable);
        }

        /// <summary>A guest sends to the host; the host has nobody to ask and gets false.</summary>
        protected bool SendToHost(byte kind, Action<BinaryWriter> write)
        {
            if (Plugin.IsHost) return false;
            SendToAll(kind, write); // a guest's only peer is the host
            return true;
        }

        private void Frame(BinaryWriter w, byte kind, Action<BinaryWriter> write)
        {
            w.Write(Id);
            w.Write(kind);
            write?.Invoke(w);
        }

        protected void Verbose(string what, string detail)
        {
            VerboseLogger.Log(Name.ToUpperInvariant().Replace(" ", ""), what, detail);
        }

        /// <summary>The rest of a packet as bytes, for a host that relays without reading.</summary>
        protected static byte[] Rest(BinaryReader reader)
        {
            var s = reader.BaseStream;
            return reader.ReadBytes((int)Math.Max(0, s.Length - s.Position));
        }
    }

    /// <summary>
    /// (v0.7.0) The list of modules on the shared ModCompat packet, and the one place Plugin and the item
    /// tick call into them. A module that throws is switched off; it never takes the others or the caller
    /// down with it.
    /// </summary>
    public static class CompatModules
    {
        private static readonly List<CompatModule> _all = new List<CompatModule>();
        private static readonly Dictionary<byte, CompatModule> _byId = new Dictionary<byte, CompatModule>();

        public static IEnumerable<CompatModule> All => _all;

        public static T Get<T>() where T : CompatModule
        {
            foreach (var m in _all) if (m is T t) return t;
            return null;
        }

        private static void Add(CompatModule m)
        {
            if (_byId.ContainsKey(m.Id))
            {
                Plugin.Log.LogError($"[ModCompat] Two modules share id {m.Id}; {m.Name} is left out.");
                return;
            }
            _all.Add(m);
            _byId[m.Id] = m;
        }

        public static void InitAll(ConfigFile config)
        {
            _all.Clear();
            _byId.Clear();
            // Ids are the wire format. Add at the end; never renumber.
            Add(new TimeScaleCompat());            // 1
            Add(new BetterStormCompat());          // 2
            Add(new AlarmClockCompat());           // 3
            Add(new SailCustomizationCompat());    // 4
            Add(new HangingHammocksCompat());      // 5
            Add(new KeepsakesCompat());            // 6
            Add(new ThrowingHooksCompat());        // 7
            Add(new ShipShuffleCompat());          // 8
            Add(new BetterFishingCompat());        // 9
            Add(new ShatteredSeasCompat());        // 10
            Add(new TerraIncognitaCompat());       // 11
            Add(new SeaLifeCompat());              // 12
            Add(new HelmVRCompat());               // 13
            Add(new ShatteredSeasSmallCompat());   // 14
            Add(new HandOverHandCompat());         // 15
            foreach (var m in _all) m.Init(config);
        }

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            foreach (var m in _all) m.ApplyPatches(harmony);
        }

        /// <summary>Gate segments of every enabled module, in list order.</summary>
        public static IEnumerable<string> Segments()
        {
            foreach (var m in _all)
            {
                if (!m.Gated) continue;
                string s = null;
                try { s = m.Segment; }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} segment threw: {e.Message}"); }
                if (!string.IsNullOrEmpty(s)) yield return s;
            }
        }

        public static void WriteLobbyData(Action<string, string> set)
        {
            foreach (var m in _all)
            {
                if (!m.Enabled) continue;
                try { m.WriteLobbyData(set); }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} lobby data threw: {e.Message}"); }
            }
        }

        public static bool AnyWantsHostDataBeforeLoad
        {
            get { foreach (var m in _all) if (m.Enabled && m.WantsHostDataBeforeLoad) return true; return false; }
        }

        public static void BeforeJoinLoad(Func<string, string> hostData)
        {
            foreach (var m in _all)
            {
                if (!m.Enabled) continue;
                try { m.BeforeJoinLoad(hostData); }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} threw before the join load: {e.Message}"); }
            }
        }

        public static List<string> JoinRefusalLines(Func<string, string> hostData)
        {
            var lines = new List<string>();
            foreach (var m in _all)
            {
                if (!m.Enabled) continue;
                try
                {
                    var own = m.JoinRefusal(hostData);
                    if (own != null) lines.AddRange(own);
                }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} join check threw: {e.Message}"); }
            }
            return lines;
        }

        public static void RestoreSettings()
        {
            foreach (var m in _all)
            {
                try { m.RestoreSettings(); }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} could not put its settings back: {e.Message}"); }
            }
        }

        public static string FriendlyName(string segmentKey)
        {
            foreach (var m in _all) if (m.SegmentKey == segmentKey) return m.Name;
            return null;
        }

        public static void Tick()
        {
            for (int i = 0; i < _all.Count; i++)
            {
                var m = _all[i];
                if (!m.Enabled) continue;
                try { m.Tick(); }
                catch (Exception e) { Fail(m, "tick", e); }
            }
        }

        public static void Reset()
        {
            foreach (var m in _all)
            {
                // Reset also runs for a module that failed mid-session, so what it changed is put back.
                if (!m.Installed && !m.Enabled) continue;
                try { m.Reset(); }
                catch (Exception e) { Plugin.Log.LogWarning($"[ModCompat] {m.Name} reset threw: {e.Message}"); }
            }
        }

        public static void ResyncTo(SteamId peer)
        {
            if (!Plugin.IsHost) return;
            foreach (var m in _all)
            {
                if (!m.Enabled) continue;
                try { m.ResyncTo(peer); }
                catch (Exception e) { Fail(m, "resync", e); }
            }
        }

        public static void OnPacket(SteamId sender, BinaryReader reader)
        {
            byte id = reader.ReadByte();
            byte kind = reader.ReadByte();
            if (!_byId.TryGetValue(id, out var m) || !m.Enabled)
            {
                // A crewmate has a mod, or a module, this machine does not. Nothing to do with it here, but
                // the host still passes it on so the rest of the crew is not cut off by one machine.
                if (Plugin.IsHost)
                {
                    var rest = reader.ReadBytes((int)Math.Max(0, reader.BaseStream.Length - reader.BaseStream.Position));
                    Plugin.NetworkManager?.SendToAllExcept(sender, PacketType.ModCompat, w =>
                    {
                        w.Write(id); w.Write(kind); w.Write(rest);
                    });
                }
                return;
            }
            try { m.OnPacket(sender, kind, reader); }
            catch (Exception e) { Fail(m, $"packet kind {kind}", e); }
        }

        // One bad packet or one odd frame should not end a module for the session, but a module that keeps
        // throwing would fill the log. Three strikes inside a minute switches it off.
        private static readonly Dictionary<byte, List<float>> _fails = new Dictionary<byte, List<float>>();

        private static void Fail(CompatModule m, string where, Exception e)
        {
            Plugin.Log.LogWarning($"[ModCompat] {m.Name} threw in {where}: {e}");
            if (!_fails.TryGetValue(m.Id, out var times)) _fails[m.Id] = times = new List<float>();
            float now = UnityEngine.Time.unscaledTime;
            times.RemoveAll(t => now - t > 60f);
            times.Add(now);
            if (times.Count >= 3)
            {
                times.Clear();
                m.Disable("it failed three times in a minute");
            }
        }
    }
}
