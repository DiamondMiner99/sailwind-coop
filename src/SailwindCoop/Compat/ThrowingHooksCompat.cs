using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Throwing Hooks (Viking-D-Mike, vikingdmike.grapplinghook, namespace GarfioMod) adds four tools thrown on a
    /// rope. A tool bites a floating item and the rope pulls it in with physics on the thrower's machine; F grabs
    /// it. The tools are items and travel by item sync, with their prefab slots covered by the item list segment
    /// of the join gate.
    ///
    /// The pull. A loose item is simulated by every machine for itself, so only the thrower saw it come in, and
    /// for everyone else it jumped into the thrower's hands at the grab. While a tool is biting, the thrower
    /// sends the item's pose five times a second and the rest of the crew move their copy to it. A pull that ends
    /// without a grab sends one last pose, reliably, so the item rests in the same place for everyone. A grab is
    /// an ordinary pickup and needs nothing here.
    ///
    /// Harpoon fish. A harpoon thrown into open water sometimes comes back with a fish, created on the thrower's
    /// machine. It is announced to the crew as a new item.
    ///
    /// Not shown to the crew: the flying tool and the rope. They see the item being pulled, not what pulls it.
    /// Read at 1.0.0.
    /// </summary>
    public sealed class ThrowingHooksCompat : CompatModule
    {
        public override byte Id => 7;
        public override string Name => "Throwing Hooks";
        public override string Guid => "vikingdmike.grapplinghook";
        protected override string Summary => "An item pulled in on a thrown hook moves for the whole crew, and a harpooned fish exists for everyone.";

        private const byte KindPose = 0;

        private static ThrowingHooksCompat _self;

        private FieldInfo _instance, _phase, _target;
        private MethodInfo _hookFish;
        private object _biting;

        private ShipItem _pulling;
        private int _pullingId;
        private float _nextPose;

        protected override bool Resolve()
        {
            _self = this;
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var plugin = ModAssembly.GetType("GarfioMod.Plugin");
            if (plugin == null) return false;
            _instance = plugin.GetField("Instancia", Any);
            _phase = plugin.GetField("fase", Any);
            _target = plugin.GetField("objetivo", Any);
            _hookFish = plugin.GetMethod("EngancharPez", Any, null, new[] { typeof(ShipItem) }, null);   // optional
            if (_instance == null || _phase == null || _target == null || !_phase.FieldType.IsEnum ||
                _target.FieldType != typeof(ShipItem)) return false;
            try { _biting = Enum.Parse(_phase.FieldType, "Clavada"); }
            catch { return false; }
            return true;
        }

        protected override void Patch(HarmonyLib.Harmony harmony)
        {
            if (_hookFish != null)
                harmony.Patch(_hookFish, prefix: new HarmonyMethod(typeof(ThrowingHooksCompat), nameof(HookFishPrefix)));
            else Plugin.Log.LogWarning($"{Tag} The harpoon fish code did not resolve; a harpooned fish will exist only for the thrower until they drop it.");
        }

        // Called with the fish right after the mod created and registered it.
        private static void HookFishPrefix(object[] __args)
        {
            var self = _self;
            if (self == null || !self.InSession || __args == null || __args.Length == 0) return;
            try
            {
                var fish = __args[0] as ShipItem;
                var saveable = fish != null ? fish.GetComponent<SaveablePrefab>() : null;
                if (saveable == null || saveable.instanceId <= 0) return;
                ItemSyncManager.Instance?.OnLocalItemSpawned(fish);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"{self.Tag} Could not tell the crew about a harpooned fish: {e.Message}"); }
        }

        public override void Tick()
        {
            if (!InSession) return;
            object plugin = _instance.GetValue(null);
            ShipItem target = null;
            if (plugin != null && !(plugin is UnityEngine.Object uo && uo == null) && Equals(_phase.GetValue(plugin), _biting))
                target = _target.GetValue(plugin) as ShipItem;

            if (target != _pulling)
            {
                // The pull on the last item is over. Grabbed, the pickup tells the crew; let go, they need its
                // resting place.
                if (_pulling != null && _pullingId > 0 && _pulling.held == null) SendPose(_pulling, _pullingId, true);
                _pulling = target;
                var saveable = target != null ? target.GetComponent<SaveablePrefab>() : null;
                _pullingId = saveable != null ? saveable.instanceId : 0;
                _nextPose = 0f;
            }
            if (_pulling == null || _pullingId <= 0) return;

            float now = Time.unscaledTime;
            if (now < _nextPose) return;
            _nextPose = now + 0.2f;
            SendPose(_pulling, _pullingId, false);
        }

        private void SendPose(ShipItem item, int id, bool last)
        {
            var offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            Vector3 real = item.transform.position - offset;
            Quaternion rot = item.transform.rotation;
            SendToAll(KindPose, w => WritePose(w, id, real, rot, last), reliable: last);
        }

        private static void WritePose(BinaryWriter w, int id, Vector3 real, Quaternion rot, bool last)
        {
            w.Write(id);
            w.Write(real.x); w.Write(real.y); w.Write(real.z);
            w.Write(rot.x); w.Write(rot.y); w.Write(rot.z); w.Write(rot.w);
            w.Write(last);
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind != KindPose) return;
            int id = reader.ReadInt32();
            var real = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var rot = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            bool last = reader.ReadBoolean();
            if (IsHost) SendToAllExcept(sender, KindPose, w => WritePose(w, id, real, rot, last), reliable: last);

            if (float.IsNaN(real.x) || float.IsNaN(real.y) || float.IsNaN(real.z)) return;
            var item = ItemSyncManager.FindItemByInstanceId(id);
            if (item == null || item.held != null || item == _pulling) return;
            var irb = item.GetItemRigidbody();
            var body = irb != null ? irb.GetBody() : null;
            if (body == null || body.isKinematic) return;   // nailed, hung, or carried by someone here

            var offset = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            Vector3 world = real + offset;
            // An item inside a boat has its physics in the boat's walk copy, somewhere else. This is the same
            // conversion the mod uses to pull such an item.
            Matrix4x4 toPhysics = body.transform.localToWorldMatrix * item.transform.worldToLocalMatrix;
            Vector3 position = toPhysics.MultiplyPoint3x4(world);
            Quaternion rotation = body.transform.rotation * Quaternion.Inverse(item.transform.rotation) * rot;
            if ((position - body.position).sqrMagnitude > 200f * 200f) return;   // not the same item, or not loaded the same way
            body.position = position;
            body.rotation = rotation;
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
            if (!last) body.WakeUp();
        }

        public override void Reset()
        {
            _pulling = null;
            _pullingId = 0;
        }
    }
}
