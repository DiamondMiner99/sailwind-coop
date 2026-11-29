using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Steamworks;
using UnityEngine;

namespace SailwindCoop.Compat
{
    /// <summary>
    /// Sail Customization (FluffyJesus, plugin "Sail Emblems", fluffyjesus.sailwind.sailemblems) paints emblems
    /// and patterns on sails at the shipyard. One short record per sail, kept under the same key Sail Damage
    /// uses (boat scene index, mast, sail prefab, ordinal), which names the same sail on every machine.
    ///
    /// Built the way SailDamageCompat is. Every machine compares each installed sail's paint against the last
    /// synced value; a change goes to the host, which passes it on. A sail object seen for the first time takes
    /// the synced paint for its key instead of counting as a change, because the shipyard rebuilds every sail
    /// and the machine that did not place the order rebuilds them plain. At the shipyard the paint that counts
    /// is what was paid for, not the open order, so a preview stays on the machine that is looking at it.
    ///
    /// A joiner takes the host's paint and drops its own save's. Paint for a sail this machine has not built
    /// yet goes into the mod's own pending table, which it retries by itself.
    ///
    /// Custom pictures are files in the owner's config folder. The first time one is used in a session its PNG
    /// is sent along; receivers register it in memory for the session and write nothing to disk. A picture over
    /// the size cap is not sent, and that sail stays plain for the rest of the crew.
    ///
    /// A crewmate without the mod sees plain sails. No join gate. Read at 1.1.1 source, 1.2.1 release.
    /// </summary>
    public sealed class SailCustomizationCompat : CompatModule
    {
        public override byte Id => 4;
        public override string Name => "Sail Customization";
        public override string Guid => "fluffyjesus.sailwind.sailemblems";
        protected override string Summary => "Sail paint is shared with the crew, including custom pictures.";

        private const byte KindSet = 0;       // one or more sails changed
        private const byte KindAll = 1;       // host -> joiner: all paint, replacing the joiner's
        private const byte KindPicture = 2;   // a custom picture's PNG

        private const int MaxPictureBytes = 600 * 1024;
        private const int MaxEntries = 4096;

        private MethodInfo _of, _set, _encode, _tryDecode, _saveKey, _libGet, _libAdd;
        private FieldInfo _fState, _fCommitted, _pending;
        private PropertyInfo _customDir;
        private Type _stateType, _kindType;

        private readonly Dictionary<string, string> _synced = new Dictionary<string, string>();
        private readonly HashSet<Sail> _known = new HashSet<Sail>();
        // Custom pictures this machine has sent or received this session, by id. The host keeps the bytes so a
        // later joiner gets pictures whose owner is another guest.
        private readonly Dictionary<string, byte[]> _pictures = new Dictionary<string, byte[]>();
        private Sail[] _sails = new Sail[0];
        private float _nextScan, _nextRefresh;
        private bool _baselined;

        protected override bool Resolve()
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var asm = ModAssembly;
            var emblem = asm.GetType("SailEmblems.SailEmblem");
            var store = asm.GetType("SailEmblems.EmblemStore");
            var library = asm.GetType("SailEmblems.EmblemLibrary");
            _stateType = asm.GetType("SailEmblems.EmblemState");
            _kindType = asm.GetType("SailEmblems.EmblemKind");
            if (emblem == null || store == null || library == null || _stateType == null || _kindType == null) return false;

            _of = emblem.GetMethod("Of", Any, null, new[] { typeof(Sail), typeof(bool) }, null);
            _set = emblem.GetMethod("Set", Any, null, new[] { typeof(Sail), _stateType, typeof(bool) }, null);
            _fState = emblem.GetField("State", Any);
            _fCommitted = emblem.GetField("Committed", Any);
            _encode = _stateType.GetMethod("Encode", Any, null, Type.EmptyTypes, null);
            _tryDecode = _stateType.GetMethod("TryDecode", Any);
            _saveKey = store.GetMethod("SaveKey", Any, null, new[] { typeof(Sail) }, null);
            _pending = store.GetField("pending", Any);
            _libGet = library.GetMethod("Get", Any, null, new[] { typeof(string) }, null);
            _libAdd = library.GetMethod("Add", Any, null, new[] { _kindType, typeof(string), typeof(byte[]), typeof(bool) }, null);
            _customDir = library.GetProperty("CustomDir", Any);

            bool core = _of != null && _set != null && _fState != null && _fCommitted != null && _encode != null &&
                        _tryDecode != null && _saveKey != null && _pending != null &&
                        _fState.FieldType == _stateType && _fCommitted.FieldType == _stateType &&
                        typeof(IDictionary).IsAssignableFrom(_pending.FieldType);
            if (core && (_libGet == null || _libAdd == null || _customDir == null))
                Plugin.Log.LogWarning($"{Tag} The picture library did not resolve. Paint is shared, custom pictures are not.");
            return core;
        }

        private bool PicturesOk => _libGet != null && _libAdd != null && _customDir != null;

        // === Reading and writing one sail ===

        private string Key(Sail sail)
        {
            try { return _saveKey.Invoke(null, new object[] { sail }) as string; }
            catch { return null; }
        }

        /// <summary>The paint that counts for this sail, encoded; empty for a plain sail.</summary>
        private string Read(Sail sail)
        {
            object emblem = _of.Invoke(null, new object[] { sail, false });
            if (emblem == null || (emblem is UnityEngine.Object uo && uo == null)) return "";
            // An order that is not paid for yet is not the boat's paint (the mod's own save makes the same call).
            object state = GameState.currentShipyard != null ? _fCommitted.GetValue(emblem) : _fState.GetValue(emblem);
            return (string)_encode.Invoke(state, null) ?? "";
        }

        private object Decode(string encoded)
        {
            if (string.IsNullOrEmpty(encoded)) return Activator.CreateInstance(_stateType);
            var args = new object[] { encoded, null };
            return (bool)_tryDecode.Invoke(null, args) ? args[1] : null;
        }

        private void Apply(Sail sail, string encoded)
        {
            try
            {
                object state = Decode(encoded);
                if (state == null) return;
                _set.Invoke(null, new object[] { sail, state, false });
                object emblem = _of.Invoke(null, new object[] { sail, false });
                if (emblem != null && !(emblem is UnityEngine.Object uo && uo == null)) _fCommitted.SetValue(emblem, state);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"{Tag} Could not paint {sail.sailName}: {e.Message}");
            }
        }

        private static string IdOf(string encoded)
        {
            if (string.IsNullOrEmpty(encoded)) return null;
            int bar = encoded.IndexOf('|');
            return bar > 0 ? encoded.Substring(0, bar) : encoded;
        }

        private static bool IsCustom(string id) =>
            id != null && (id.StartsWith("e:custom/", StringComparison.Ordinal) || id.StartsWith("p:custom/", StringComparison.Ordinal));

        // === Scanning ===

        public override void Tick()
        {
            if (!InSession) return;
            if (!IsHost && !_baselined) return;
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + 0.5f;
            if (now >= _nextRefresh)
            {
                _nextRefresh = now + 1f;
                _sails = UnityEngine.Object.FindObjectsOfType<Sail>();
                _known.RemoveWhere(s => s == null);
            }

            List<KeyValuePair<string, string>> changed = null;
            foreach (var sail in _sails)
            {
                if (sail == null || !sail.IsInstalled()) continue;
                string key = Key(sail);
                if (key == null) continue;
                string paint = Read(sail);
                bool hasSynced = _synced.TryGetValue(key, out string synced);

                if (_known.Add(sail))
                {
                    if (!hasSynced)
                    {
                        // The host takes what it has as the starting point for a key it has never seen.
                        if (IsHost) { _synced[key] = paint; continue; }
                        synced = "";
                    }
                    if (paint != synced) Apply(sail, synced);
                    continue;
                }

                if (paint == (hasSynced ? synced : "")) continue;
                _synced[key] = paint;
                (changed ?? (changed = new List<KeyValuePair<string, string>>())).Add(new KeyValuePair<string, string>(key, paint));
            }
            if (changed == null) return;

            foreach (var kvp in changed) SharePicture(IdOf(kvp.Value));
            SendToAll(KindSet, w => WriteEntries(w, changed));
            Verbose("SEND", $"{changed.Count} sail(s) repainted");
        }

        private static void WriteEntries(BinaryWriter w, List<KeyValuePair<string, string>> entries)
        {
            w.Write(entries.Count);
            foreach (var kvp in entries) { w.Write(kvp.Key); w.Write(kvp.Value ?? ""); }
        }

        private static List<KeyValuePair<string, string>> ReadEntries(BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxEntries) throw new InvalidDataException($"sail paint count {count}");
            var list = new List<KeyValuePair<string, string>>(count);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                list.Add(new KeyValuePair<string, string>(key, r.ReadString()));
            }
            return list;
        }

        public override void ResyncTo(SteamId peer)
        {
            var entries = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
            {
                if (sail == null || !sail.IsInstalled()) continue;
                string key = Key(sail);
                if (key == null || !seen.Add(key)) continue;
                string paint = Read(sail);
                _synced[key] = paint;
                if (paint.Length > 0) entries.Add(new KeyValuePair<string, string>(key, paint));
            }
            // Paint for boats the host has not built yet.
            if (_pending.GetValue(null) is IDictionary pending)
                foreach (DictionaryEntry e in pending)
                {
                    string key = e.Key as string;
                    if (key == null || !seen.Add(key)) continue;
                    string paint = (string)_encode.Invoke(e.Value, null) ?? "";
                    if (paint.Length > 0) entries.Add(new KeyValuePair<string, string>(key, paint));
                }

            var sent = new HashSet<string>();
            foreach (var kvp in entries)
            {
                string id = IdOf(kvp.Value);
                if (!IsCustom(id) || !sent.Add(id)) continue;
                byte[] png = PictureBytes(id);
                if (png != null) SendTo(peer, KindPicture, w => WritePicture(w, id, png));
            }
            SendTo(peer, KindAll, w => WriteEntries(w, entries));
            Verbose("RESYNC", $"{entries.Count} painted sail(s) to {peer}");
        }

        // === Custom pictures ===

        private void SharePicture(string id)
        {
            if (!IsCustom(id) || !PicturesOk || _pictures.ContainsKey(id)) return;
            byte[] png = PictureBytes(id);
            if (png == null) return;
            SendToAll(KindPicture, w => WritePicture(w, id, png));
            Verbose("SEND", $"picture {id}, {png.Length} bytes");
        }

        /// <summary>The PNG behind a custom id: from this session's table, else from this machine's config folder.</summary>
        private byte[] PictureBytes(string id)
        {
            if (!PicturesOk) return null;
            if (_pictures.TryGetValue(id, out var have)) return have;
            try
            {
                bool pattern = id.StartsWith("p:", StringComparison.Ordinal);
                string name = id.Substring("e:custom/".Length);
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                string dir = _customDir.GetValue(null, null) as string;
                if (dir == null) return null;
                string path = Path.Combine(Path.Combine(dir, pattern ? "patterns" : "emblems"), name + ".png");
                if (!File.Exists(path)) return null;
                var info = new FileInfo(path);
                if (info.Length > MaxPictureBytes)
                {
                    Plugin.Log.LogInfo($"{Tag} The picture {name} is {info.Length / 1024} KB, over the {MaxPictureBytes / 1024} KB that is sent to the crew. They will see that sail plain.");
                    _pictures[id] = null;
                    return null;
                }
                byte[] png = File.ReadAllBytes(path);
                _pictures[id] = png;
                return png;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"{Tag} Could not read the picture for {id}: {e.Message}");
                return null;
            }
        }

        // Signature, then the IHDR chunk: width and height are big-endian at bytes 16 and 20.
        private static bool PngSizeOk(byte[] png)
        {
            if (png == null || png.Length < 24) return false;
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return false;
            long w = ((long)png[16] << 24) | ((long)png[17] << 16) | ((long)png[18] << 8) | png[19];
            long h = ((long)png[20] << 24) | ((long)png[21] << 16) | ((long)png[22] << 8) | png[23];
            return w > 0 && h > 0 && w <= 8192 && h <= 8192;
        }

        private static void WritePicture(BinaryWriter w, string id, byte[] png)
        {
            w.Write(id);
            w.Write(png.Length);
            w.Write(png);
        }

        private void OnPicture(SteamId sender, BinaryReader reader)
        {
            string id = reader.ReadString();
            int length = reader.ReadInt32();
            if (length <= 0 || length > MaxPictureBytes) throw new InvalidDataException($"picture size {length}");
            byte[] png = reader.ReadBytes(length);
            if (png.Length != length || !IsCustom(id)) return;
            string name = id.Substring("e:custom/".Length);
            if (name.Length == 0 || name.IndexOfAny(new[] { ';', '=', '|' }) >= 0) return;
            // A small file can still unpack to a picture too large to hold. The size is in the PNG header.
            if (!PngSizeOk(png))
            {
                Plugin.Log.LogWarning($"{Tag} The picture {name} from {sender} is not a PNG of a usable size; left out.");
                return;
            }

            if (IsHost) SendToAllExcept(sender, KindPicture, w => WritePicture(w, id, png));
            _pictures[id] = png;
            if (!PicturesOk || _libGet.Invoke(null, new object[] { id }) != null) return;

            object kind = Enum.Parse(_kindType, id.StartsWith("p:", StringComparison.Ordinal) ? "Pattern" : "Emblem");
            _libAdd.Invoke(null, new object[] { kind, name, png, true });
            Verbose("RECV", $"picture {id}, {png.Length} bytes");

            // A sail that was told to wear this picture before it arrived gave up; ask it again.
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
            {
                if (sail == null) continue;
                string key = Key(sail);
                if (key != null && _synced.TryGetValue(key, out string paint) && IdOf(paint) == id) Apply(sail, paint);
            }
        }

        // === Receiving ===

        public override void OnPacket(SteamId sender, byte kind, BinaryReader reader)
        {
            if (kind == KindPicture) { OnPicture(sender, reader); return; }
            if (kind != KindSet && kind != KindAll) return;
            bool all = kind == KindAll;
            if (IsHost && all) return;
            var entries = ReadEntries(reader);

            if (IsHost) SendToAllExcept(sender, KindSet, w => WriteEntries(w, entries));
            else if (all)
            {
                // This machine's save put its own paint on these boats; the host's replaces all of it.
                if (_pending.GetValue(null) is IDictionary pendingAll) pendingAll.Clear();
                _synced.Clear();
                _known.Clear();
                _baselined = true;
            }
            else if (!_baselined) return;   // the full list is on its way

            Dictionary<string, Sail> byKey = SailsByKey();
            foreach (var entry in entries)
            {
                if (entry.Key == null) continue;
                _synced[entry.Key] = entry.Value ?? "";
                if (byKey.TryGetValue(entry.Key, out var sail))
                {
                    _known.Add(sail);
                    if (Read(sail) != _synced[entry.Key]) Apply(sail, _synced[entry.Key]);
                }
                else if (_pending.GetValue(null) is IDictionary pending)
                {
                    // Not built here yet: the mod's own table paints it when it appears.
                    object state = Decode(entry.Value);
                    if (string.IsNullOrEmpty(entry.Value)) pending.Remove(entry.Key);
                    else if (state != null) pending[entry.Key] = state;
                }
            }

            if (all)
            {
                // Every sail here that the host did not name is plain on the host.
                foreach (var kvp in byKey)
                {
                    if (_synced.ContainsKey(kvp.Key)) continue;
                    _known.Add(kvp.Value);
                    if (Read(kvp.Value).Length > 0) Apply(kvp.Value, "");
                }
                Verbose("RECV", $"{entries.Count} painted sail(s) from the host");
            }
        }

        private Dictionary<string, Sail> SailsByKey()
        {
            var map = new Dictionary<string, Sail>();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
            {
                if (sail == null || !sail.IsInstalled()) continue;
                string key = Key(sail);
                if (key != null && !map.ContainsKey(key)) map[key] = sail;
            }
            return map;
        }

        public override void Reset()
        {
            _synced.Clear();
            _known.Clear();
            _pictures.Clear();
            _sails = new Sail[0];
            _baselined = false;
        }
    }
}
