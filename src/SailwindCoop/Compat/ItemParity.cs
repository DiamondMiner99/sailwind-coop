using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// (v0.7.0) One join gate segment for every mod that adds items. Items travel between machines as an index
    /// into PrefabsDirectory.directory, so a slot that is empty, or holds something else, on the receiving
    /// machine means an item that cannot appear there or appears as the wrong thing. Instead of a segment per
    /// item mod, this hashes the stock part of the directory (index and prefab name) and groups the slots mods
    /// added by the plugin that owns them.
    ///
    /// Segment: ITEMS=&lt;hash of the stock slots&gt;/&lt;plugin name&gt;:&lt;slot count&gt;:&lt;hash of its slots&gt;:&lt;its slot ranges&gt;/...
    ///
    /// Two machines can sail together (see Compatible) when the stock part is the same, every mod group both
    /// have is the same, and no group only one of them has takes a slot that a group only the other has also
    /// takes. So a mod one side lacks is let through with a warning, its items simply missing there, and the
    /// join is refused only when one index would mean two different things.
    ///
    /// A slot counts as added by a mod when it was empty, or held another prefab, before any mod's
    /// PrefabsDirectory.Start patch ran. The owner is the plugin whose assembly defines a component on the
    /// prefab; a mod that copies a stock item without adding a component of its own lands in "other mods".
    /// </summary>
    public static class ItemParity
    {
        public const string Key = "ITEMS";
        private const string OtherGroup = "other mods";

        // Slot names before mods touched the directory. Null when the capture never ran.
        private static string[] _stock;

        [HarmonyPatch(typeof(PrefabsDirectory), "Start")]
        private static class CaptureStock
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix(PrefabsDirectory __instance)
            {
                try
                {
                    var dir = __instance.directory;
                    if (dir == null) return;
                    var names = new string[dir.Length];
                    for (int i = 0; i < dir.Length; i++) names[i] = dir[i] != null ? dir[i].name : null;
                    _stock = names;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("[ITEMS] Could not record the stock item list: " + e.Message);
                }
            }
        }

        /// <summary>
        /// Built on every read, not cached: mods add their items at different points of the load, and the
        /// token is only read when a lobby is made or joined.
        /// </summary>
        public static string Segment
        {
            get
            {
                try
                {
                    if (Plugin.ItemParityGateConfig != null && !Plugin.ItemParityGateConfig.Value) return "";
                    var pd = PrefabsDirectory.instance;
                    if (pd == null || pd.directory == null) return Key + "=?";
                    var dir = pd.directory;

                    uint stock = FnvStart;
                    var groups = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
                    for (int i = 0; i < dir.Length; i++)
                    {
                        if (dir[i] == null) continue;
                        string owner = OwnerOf(i, dir[i]);
                        if (owner == null) { stock = Fnv(stock, i + ":" + dir[i].name); continue; }
                        if (!groups.TryGetValue(owner, out var list)) groups[owner] = list = new List<int>();
                        list.Add(i);
                    }

                    var sb = new StringBuilder(Key).Append('=').Append(stock.ToString("x8"));
                    foreach (var g in groups)
                    {
                        uint h = FnvStart;
                        foreach (int i in g.Value) h = Fnv(h, i + ":" + dir[i].name);
                        sb.Append('/').Append(g.Key).Append(':').Append(g.Value.Count).Append(':').Append(h.ToString("x8"))
                          .Append(':').Append(Ranges(g.Value));
                    }
                    return sb.ToString();
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("[ITEMS] Could not read the item list: " + e.Message);
                    return Key + "=?";
                }
            }
        }

        private static Dictionary<Assembly, string> _plugins;

        private static string OwnerOf(int index, GameObject prefab)
        {
            // A stock slot stays out of the groups even when a mod hangs a component on it: the slot is the
            // same on a machine without that mod, and grouping it would refuse a crew over nothing.
            if (_stock != null && index < _stock.Length && _stock[index] == prefab.name) return null;
            foreach (var c in prefab.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                string plugin = PluginOf(c.GetType().Assembly);
                if (plugin != null) return plugin;
            }
            // No capture: only what carries a mod's component can be told apart from stock. The rest lands in
            // the stock hash, where a difference refuses.
            return _stock == null ? null : OtherGroup;
        }

        private static string PluginOf(Assembly asm)
        {
            if (_plugins == null)
            {
                _plugins = new Dictionary<Assembly, string>();
                foreach (var kvp in BepInEx.Bootstrap.Chainloader.PluginInfos)
                {
                    var inst = kvp.Value?.Instance;
                    if (inst == null) continue;
                    var a = inst.GetType().Assembly;
                    if (a == typeof(Plugin).Assembly) continue;
                    string name = kvp.Value.Metadata?.Name ?? kvp.Key;
                    _plugins[a] = Clean(name);
                }
            }
            return _plugins.TryGetValue(asm, out var n) ? n : null;
        }

        // The token's own separators, and the ones CompatRegistry splits on.
        private static string Clean(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(c == ';' || c == '=' || c == '/' || c == ':' ? ' ' : c);
            return sb.ToString().Trim();
        }

        private const uint FnvStart = 2166136261;

        private static uint Fnv(uint h, string s)
        {
            foreach (char c in s)
            {
                h = (h ^ (byte)c) * 16777619;
                h = (h ^ (byte)(c >> 8)) * 16777619;
            }
            return (h ^ 0x1f) * 16777619;   // slot separator
        }

        // Ascending indices as "700-712,715".
        private static string Ranges(List<int> slots)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < slots.Count; i++)
            {
                int from = slots[i], to = from;
                while (i + 1 < slots.Count && slots[i + 1] == to + 1) to = slots[++i];
                if (sb.Length > 0) sb.Append(',');
                sb.Append(from);
                if (to != from) sb.Append('-').Append(to);
            }
            return sb.ToString();
        }

        private sealed class Group
        {
            public string Name, Chunk;
            public List<int[]> Spans = new List<int[]>();

            public bool Overlaps(Group other)
            {
                foreach (var a in Spans)
                    foreach (var b in other.Spans)
                        if (a[0] <= b[1] && b[0] <= a[1]) return true;
                return false;
            }
        }

        private static bool Unread(string segment) => segment.EndsWith("=?", StringComparison.Ordinal);

        private static string StockPart(string segment)
        {
            int slash = segment.IndexOf('/');
            return slash < 0 ? segment : segment.Substring(0, slash);
        }

        private static Dictionary<string, Group> Groups(string segment)
        {
            var map = new Dictionary<string, Group>(StringComparer.Ordinal);
            var chunks = segment.Split('/');
            for (int i = 1; i < chunks.Length; i++)
            {
                var f = chunks[i].Split(':');
                if (f.Length < 4 || f[0].Length == 0) continue;
                var g = new Group { Name = f[0], Chunk = chunks[i] };
                foreach (var r in f[3].Split(','))
                {
                    int dash = r.IndexOf('-');
                    int from, to;
                    if (dash < 0) { if (!int.TryParse(r, out from)) continue; to = from; }
                    else if (!int.TryParse(r.Substring(0, dash), out from) || !int.TryParse(r.Substring(dash + 1), out to)) continue;
                    g.Spans.Add(new[] { from, to });
                }
                map[g.Name] = g;
            }
            return map;
        }

        // For a group only one side has: the group only the other side has that takes one of its slots, or null.
        private static Group Clash(Group g, Dictionary<string, Group> otherSide, Dictionary<string, Group> ownSide)
        {
            foreach (var o in otherSide.Values)
                if (!ownSide.ContainsKey(o.Name) && g.Overlaps(o)) return o;
            return null;
        }

        /// <summary>
        /// Whether two machines with these segments can share items. Either may be null (the check is off on
        /// that side); both sides must have it on or both off. A side whose item list was not loaded when it
        /// was asked is let through: nothing is known against the join, and refusing would turn away crews
        /// that sail together today.
        /// </summary>
        public static bool Compatible(string a, string b)
        {
            if (a == b) return true;
            if (a == null || b == null) return false;
            try
            {
                if (Unread(a) || Unread(b))
                {
                    Plugin.Log.LogWarning("[ITEMS] The item list was not loaded on one side when it was asked for, so the item check was skipped for this join.");
                    return true;
                }
                if (StockPart(a) != StockPart(b)) return false;
                var ga = Groups(a);
                var gb = Groups(b);
                foreach (var g in ga.Values)
                {
                    if (gb.TryGetValue(g.Name, out var same)) { if (same.Chunk != g.Chunk) return false; }
                    else if (Clash(g, gb, ga) != null) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// One line per difference, for the refusal panel and for the warning on a join that was let through.
        /// Either segment may be null (the check is off on that side).
        /// </summary>
        public static List<string> DescribeDiffLines(string hostSeg, string ourSeg, bool weAreTheHost)
        {
            var lines = new List<string>();
            if (hostSeg == null || ourSeg == null)
            {
                bool hostOff = hostSeg == null;
                lines.Add(weAreTheHost
                    ? (hostOff ? "Item check: you have Coop.ItemParityGate off and they have it on. Both must match."
                               : "Item check: they have Coop.ItemParityGate off and you have it on. Both must match.")
                    : (hostOff ? "Item check: the host has Coop.ItemParityGate off and you have it on. Both must match."
                               : "Item check: you have Coop.ItemParityGate off and the host has it on. Both must match."));
                return lines;
            }
            // Not compared, so nothing to say (see Compatible).
            if (Unread(hostSeg) || Unread(ourSeg)) return lines;

            // The callers pass the host's segment first whoever is asking, so "mine" depends on the flag.
            string other = weAreTheHost ? "they" : "the host";
            string otherObj = weAreTheHost ? "them" : "the host";
            var host = Groups(hostSeg);
            var guest = Groups(ourSeg);
            var mine = weAreTheHost ? host : guest;
            var theirs = weAreTheHost ? guest : host;

            if (StockPart(hostSeg) != StockPart(ourSeg))
                lines.Add($"Items: the game's own item list differs between you and {otherObj}. " +
                          "A mod changes stock items on one side, or the game versions differ.");

            var names = new List<string>(host.Keys);
            foreach (var n in guest.Keys) if (!names.Contains(n)) names.Add(n);
            var paired = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in names)
            {
                mine.TryGetValue(n, out var m);
                theirs.TryGetValue(n, out var t);
                if (m != null && t != null)
                {
                    if (m.Chunk != t.Chunk)
                        lines.Add(weAreTheHost
                            ? $"{Label(n)}: its items differ between you and them. They need your version of it."
                            : $"{Label(n)}: its items differ between you and the host. Match their version of it.");
                    continue;
                }
                if (paired.Contains(n)) continue;
                var clash = m != null ? Clash(m, theirs, mine) : Clash(t, mine, theirs);
                if (clash != null)
                {
                    paired.Add(clash.Name);
                    string yours = m != null ? n : clash.Name, others = m != null ? clash.Name : n;
                    lines.Add($"{Label(yours)} (yours) and {Label(others)} ({(weAreTheHost ? "theirs" : "the host's")}) " +
                              "use the same item slots. One of the two has to be removed.");
                }
                else if (m != null)
                    lines.Add($"{Label(n)}: you have its items, {other} {(weAreTheHost ? "do" : "does")} not. Its items will not appear for {otherObj}.");
                else
                    lines.Add($"{Label(n)}: {other} {(weAreTheHost ? "have" : "has")} its items, you do not. Its items will not appear for you.");
            }
            return lines;
        }

        private static string Label(string group) => group == OtherGroup ? "Items added by a mod" : group;
    }
}
