using System;
using HarmonyLib;

namespace SailwindCoop.Patches
{
    /// <summary>
    /// Keeps a vanilla notification off this screen while the host runs vanilla code for a crewmate's action, so
    /// the note meant for the crewmate does not pop up for the host. The crewmate gets its own copy in the reply.
    /// Main thread only; scopes nest.
    /// </summary>
    [HarmonyPatch(typeof(NotificationUi), nameof(NotificationUi.ShowNotification), new[] { typeof(string), typeof(float) })]
    public static class NotificationSilence
    {
        private static int _depth;

        public static IDisposable Scope()
        {
            _depth++;
            return new Lease();
        }

        [HarmonyPrefix]
        public static bool Prefix() => _depth <= 0;

        private sealed class Lease : IDisposable
        {
            private bool _done;

            public void Dispose()
            {
                if (_done) return;
                _done = true;
                if (_depth > 0) _depth--;
            }
        }
    }
}
