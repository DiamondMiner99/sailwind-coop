using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SailwindCoop.Networking;
using SailwindCoop.Networking.Packets;
using SailwindCoop.Sync;
using Steamworks;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Dizzy Clothesline (foxyv, com.dizzy.sailwind.clothesline) shares its lines in co-op by itself. Its
    /// CoopLink finds this plugin, reflects into the members below, takes the first packet id in 241 to 248 that
    /// PacketType does not define, and makes the host the owner of the lines. Co-op has nothing to build for it,
    /// but everything it reflects is a promise: a rename here switches line sharing off for every crew that runs
    /// the mod, with one warning in a log nobody reads.
    ///
    /// This resolves the same members the same way at startup, with or without the mod installed, so a rename
    /// fails here first. If one of these has to change, tell the author before it ships. Read at 0.3.23.
    /// </summary>
    public static class DizzyClotheslineContract
    {
        public const string Guid = "com.dizzy.sailwind.clothesline";

        public static void Check()
        {
            try
            {
                var missing = new List<string>();
                const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;
                Type plugin = typeof(Plugin);
                Assembly coop = plugin.Assembly;
                Type network = coop.GetType("SailwindCoop.Networking.P2PNetworkManager");
                Type packetType = coop.GetType("SailwindCoop.Networking.Packets.PacketType");
                Type itemSync = coop.GetType("SailwindCoop.Sync.ItemSyncManager");
                Type boatSync = coop.GetType("SailwindCoop.Sync.BoatSyncManager");
                Type coopSave = coop.GetType("SailwindCoop.CoopSave");
                if (network != typeof(P2PNetworkManager)) missing.Add("type P2PNetworkManager");
                if (packetType != typeof(PacketType)) missing.Add("type PacketType");
                if (itemSync != typeof(ItemSyncManager)) missing.Add("type ItemSyncManager");
                if (boatSync != typeof(BoatSyncManager)) missing.Add("type BoatSyncManager");
                if (coopSave != typeof(CoopSave)) missing.Add("type CoopSave");

                if (missing.Count == 0)
                {
                    Need(missing, plugin.GetProperty("IsMultiplayer", PublicStatic), "Plugin.IsMultiplayer");
                    Need(missing, plugin.GetProperty("IsHost", PublicStatic), "Plugin.IsHost");
                    Need(missing, plugin.GetProperty("NetworkManager", PublicStatic), "Plugin.NetworkManager");
                    Need(missing, network.GetField("_handlers", BindingFlags.NonPublic | BindingFlags.Instance), "P2PNetworkManager._handlers");
                    MethodInfo register = null;
                    try { register = network.GetMethod("RegisterHandler"); } catch (AmbiguousMatchException) { }
                    Need(missing, register, "P2PNetworkManager.RegisterHandler (one overload)");
                    Type handler = register != null && register.GetParameters().Length == 2 ? register.GetParameters()[1].ParameterType : null;
                    if (handler == null || !handler.IsGenericType || handler.GetGenericArguments()[0] != typeof(SteamId))
                        missing.Add("RegisterHandler(PacketType, Action<SteamId, BinaryReader>)");
                    Need(missing, network.GetMethod("SendToAllReliable", new[] { packetType, typeof(Action<BinaryWriter>) }), "SendToAllReliable(PacketType, Action<BinaryWriter>)");
                    Need(missing, network.GetMethod("SendReliable", new[] { typeof(SteamId), packetType, typeof(Action<BinaryWriter>) }), "SendReliable(SteamId, PacketType, Action<BinaryWriter>)");
                    Need(missing, network.GetMethod("SendToAllExcept", new[] { typeof(SteamId), packetType, typeof(Action<BinaryWriter>), typeof(bool) }), "SendToAllExcept(SteamId, PacketType, Action<BinaryWriter>, bool)");
                    Need(missing, itemSync.GetProperty("Instance", PublicStatic), "ItemSyncManager.Instance");
                    Need(missing, itemSync.GetMethod("OnLocalItemHung", new[] { typeof(ShipItem), typeof(ShipItem) }), "ItemSyncManager.OnLocalItemHung(ShipItem, ShipItem)");
                    var applying = itemSync.GetProperty("IsApplyingRemoteState", BindingFlags.Public | BindingFlags.Instance);
                    Need(missing, applying, "ItemSyncManager.IsApplyingRemoteState");
                    if (applying != null) Need(missing, applying.GetSetMethod(true), "ItemSyncManager.IsApplyingRemoteState setter");
                    Need(missing, itemSync.GetMethod("ResyncHungStateTo", new[] { typeof(SteamId) }), "ItemSyncManager.ResyncHungStateTo(SteamId)");
                    Need(missing, boatSync.GetProperty("IsJoinInProgress", PublicStatic), "BoatSyncManager.IsJoinInProgress");
                    Need(missing, boatSync.GetMethod("SendBoatWorldStateTo", new[] { typeof(SteamId) }), "BoatSyncManager.SendBoatWorldStateTo(SteamId)");
                    Need(missing, boatSync.GetMethod("SendBoatWorldState", Type.EmptyTypes), "BoatSyncManager.SendBoatWorldState()");
                    Need(missing, coopSave.GetProperty("ContextActive", PublicStatic), "CoopSave.ContextActive");
                }

                bool free = false;
                for (byte id = 241; id <= 248; id++)
                    if (!Enum.IsDefined(typeof(PacketType), id)) { free = true; break; }
                if (!free) missing.Add("an undefined PacketType id in 241 to 248");

                bool installed = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Guid);
                if (missing.Count == 0)
                {
                    if (installed) Plugin.Log.LogInfo("[Clothesline] Dizzy Clothesline is installed. It shares its lines with the crew by itself.");
                    return;
                }
                Plugin.Log.LogError("[Clothesline] Co-op no longer has what Dizzy Clothesline links to: " + string.Join("; ", missing.ToArray()) +
                                    (installed ? ". Its lines will not be shared with the crew." : "."));
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[Clothesline] The link check threw: " + e.Message);
            }
        }

        private static void Need(List<string> missing, object member, string name)
        {
            if (member == null) missing.Add(name);
        }
    }
}
