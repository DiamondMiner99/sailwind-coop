using System.IO;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// TimeScale (NANDbrew, com.nandbrew.SWTimeScale) sets Sun.initialTimescale from the player's config, which
    /// changes the length of the day and with it needs and spoilage. Sun.Update copies that value into the
    /// running timescale every frame, so a crew with different settings ran different clocks between the
    /// host's time corrections, and drained needs at different rates.
    ///
    /// The host's value is the crew's. It goes to each joiner and again whenever it changes. A guest takes it
    /// for the session and gets its own back on leaving. This also runs on a machine without the mod, so a
    /// guest who lacks it still follows a host who has it. Read at 1.0.2; nothing of the mod is reflected.
    /// </summary>
    public sealed class TimeScaleCompat : CompatModule
    {
        public override byte Id => 1;
        public override string Name => "TimeScale";
        public override string Guid => "com.nandbrew.SWTimeScale";
        protected override bool NeedsMod => false;
        protected override string Summary => "Guests take the host's day speed for the session.";

        private const byte KindScale = 0;
        private const float Same = 0.0000001f;

        private float _sent = -1f;       // host: last value broadcast
        private float _hostScale = -1f;  // guest: the host's value, -1 before it arrives
        private float _own = -1f;        // guest: this machine's value from before the session

        protected override bool Resolve() => true;

        public override void Tick()
        {
            if (!InSession || Sun.sun == null) return;
            if (IsHost)
            {
                float now = Sun.sun.initialTimescale;
                if (_sent >= 0f && Mathf.Abs(now - _sent) > Same) Broadcast(now);
                else if (_sent < 0f) _sent = now;
                return;
            }
            // The mod's own config change, or its Sun.Start postfix, can put this machine's value back.
            if (_hostScale > 0f && Mathf.Abs(Sun.sun.initialTimescale - _hostScale) > Same)
                Sun.sun.initialTimescale = _hostScale;
        }

        private void Broadcast(float scale)
        {
            _sent = scale;
            SendToAll(KindScale, w => w.Write(scale));
            Verbose("SEND", $"day speed {scale:F5} to the crew");
        }

        public override void ResyncTo(SteamId peer)
        {
            if (Sun.sun == null) return;
            float scale = Sun.sun.initialTimescale;
            _sent = scale;
            SendTo(peer, KindScale, w => w.Write(scale));
        }

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind != KindScale || IsHost) return;
            float scale = reader.ReadSingle();
            // A day shorter than about two real minutes or longer than about two real days is not a setting.
            if (float.IsNaN(scale) || scale < 0.00001f || scale > 1f || Sun.sun == null) return;
            if (_own < 0f) _own = Sun.sun.initialTimescale;
            _hostScale = scale;
            Sun.sun.initialTimescale = scale;
            if (Mathf.Abs(_own - scale) > Same)
                Plugin.Log.LogInfo($"{Tag} Day speed set to the host's ({scale:F5}; this machine's is {_own:F5}).");
        }

        public override void Reset()
        {
            if (_own > 0f && Sun.sun != null) Sun.sun.initialTimescale = _own;
            _own = -1f;
            _hostScale = -1f;
            _sent = -1f;
        }
    }
}
