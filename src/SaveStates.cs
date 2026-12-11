using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Yarn.Unity;

namespace RentalCoop
{
    /// <summary>
    /// Save states. Rental has no saving of its own, so a state records everything that makes up progress:
    /// the scene, the story flags, which world objects are present / visible / usable, a few counters
    /// (items found, the monster's timer), the camera the scene was on and where Umi stands.
    /// Loading reloads the scene fresh and re-applies all of that.
    /// </summary>
    public static class SaveStates
    {
        const int Magic = 0x56534352; // "RCSV"
        const int FormatVersion = 1;
        public const int SlotCount = 5; // slot 0 is the quick save
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static readonly Assembly GameAssembly = typeof(PlayerController).Assembly;

        // Counters and switches that live in script fields rather than on the objects themselves.
        static readonly Dictionary<Type, string[]> TrackedFields = new Dictionary<Type, string[]>
        {
            { typeof(Interactable), new[] { "visited", "interactionEnabled" } },
            { typeof(HidingSpot), new[] { "isAvailable" } },
            { typeof(BeastManager), new[] { "currentItems", "timerSet", "currentTimer", "randomSpawnTime", "firstApparance" } },
        };

        class Pending
        {
            public byte[] Bytes;
            public int Offset;
            public string Scene;
            public string Label;
            public long ElapsedMs;
        }

        static Pending pending;
        static readonly string[] slotInfo = new string[SlotCount];
        static readonly bool[] slotKnown = new bool[SlotCount];

        // ------------------------------------------------------------ slots

        static string Dir
        {
            get
            {
                string d = Path.Combine(BepInEx.Paths.ConfigPath, "RentalCoop-saves");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        static string SlotPath(int slot) { return Path.Combine(Dir, slot == 0 ? "quick.sav" : "slot" + slot + ".sav"); }

        /// <summary>"Scene, date" for a used slot, null for an empty one.</summary>
        public static string Info(int slot)
        {
            if (!slotKnown[slot])
            {
                slotKnown[slot] = true;
                slotInfo[slot] = null;
                try
                {
                    string path = SlotPath(slot);
                    if (File.Exists(path))
                    {
                        using (var r = new BinaryReader(File.OpenRead(path)))
                        {
                            if (r.ReadInt32() == Magic && r.ReadInt32() == FormatVersion)
                            {
                                string scene = r.ReadString();
                                slotInfo[slot] = scene + ", " + r.ReadString();
                            }
                        }
                    }
                }
                catch (Exception) { }
            }
            return slotInfo[slot];
        }

        public static string WhyNotSave()
        {
            if (GameManager.Instance == null) return "Not in the game yet.";
            var pc = PlayerController.Instance;
            if (pc == null) return "Can't save here.";
            var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
            if (runner != null && runner.IsDialogueRunning) return "Can't save during a conversation.";
            if (!pc.IsMovementEnabled()) return "Can't save right now.";
            var bm = UnityEngine.Object.FindObjectOfType<BeastManager>();
            if (bm != null && bm.IsBeastActive()) return "Can't save while the monster is here.";
            return null;
        }

        public static string WhyNotLoad()
        {
            if (GameManager.Instance == null) return "Not in the game yet.";
            if (pending != null) return "Already loading.";
            if (Plugin.S != null && !Plugin.S.IsHost) return "Only the host can load a save in co-op.";
            return null;
        }

        public static void Save(int slot)
        {
            string why = WhyNotSave();
            if (why != null) { Plugin.Toast(why); return; }
            try
            {
                File.WriteAllBytes(SlotPath(slot), Capture());
                slotKnown[slot] = false;
                Plugin.Toast(slot == 0 ? "Quick saved" : "Saved to slot " + slot);
                Plugin.Log("Saved state to " + SlotPath(slot));
            }
            catch (Exception ex)
            {
                Plugin.Toast("Save failed: " + ex.Message);
                Plugin.Log("Save failed: " + ex);
            }
        }

        public static void Load(int slot)
        {
            string why = WhyNotLoad();
            if (why != null) { Plugin.Toast(why); return; }
            string path = SlotPath(slot);
            if (!File.Exists(path)) { Plugin.Toast(slot == 0 ? "No quick save yet" : "Slot " + slot + " is empty"); return; }
            try { LoadBytes(File.ReadAllBytes(path), false); }
            catch (Exception ex)
            {
                pending = null;
                Plugin.Toast("Load failed: " + ex.Message);
                Plugin.Log("Load failed: " + ex);
            }
        }

        // ------------------------------------------------------------ capture

        static int Hash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < s.Length; i++) h = (h ^ s[i]) * 16777619;
                return (int)h;
            }
        }

        static bool Excluded(Transform t)
        {
            // The player is restored separately; avatars, UI, cameras and the monster are never part of a state.
            return t.name.StartsWith("CoopPlayer_") || t.GetComponent<PlayerController>() != null ||
                   t.GetComponent<Canvas>() != null || t.GetComponent<Camera>() != null || t.GetComponent<BeastAI>() != null;
        }

        static void Tracked(Transform t, List<Component> into)
        {
            into.Clear();
            foreach (var c in t.GetComponents<Component>())
            {
                if (c == null) continue;
                if (c is Renderer || c is Collider) { into.Add(c); continue; }
                var type = c.GetType();
                if (c is MonoBehaviour && type.Assembly == GameAssembly && (type.Namespace == null || !type.Namespace.StartsWith("Rewired")))
                    into.Add(c);
            }
        }

        static bool GetEnabled(Component c)
        {
            var r = c as Renderer; if (r != null) return r.enabled;
            var col = c as Collider; if (col != null) return col.enabled;
            var b = c as Behaviour; return b == null || b.enabled;
        }

        static void SetEnabled(Component c, bool on)
        {
            var r = c as Renderer; if (r != null) { if (r.enabled != on) r.enabled = on; return; }
            var col = c as Collider; if (col != null) { if (col.enabled != on) col.enabled = on; return; }
            var b = c as Behaviour; if (b != null && b.enabled != on) b.enabled = on;
        }

        static void WritePath(BinaryWriter w, List<int> path)
        {
            w.Write((byte)path.Count);
            foreach (int i in path) w.Write((ushort)i);
        }

        static List<int> ReadPath(BinaryReader r)
        {
            int n = r.ReadByte();
            var p = new List<int>(n);
            for (int i = 0; i < n; i++) p.Add(r.ReadUInt16());
            return p;
        }

        static List<int> PathTo(Transform t)
        {
            var p = new List<int>();
            for (; t.parent != null; t = t.parent) p.Insert(0, t.GetSiblingIndex());
            var roots = t.gameObject.scene.GetRootGameObjects();
            p.Insert(0, Array.IndexOf(roots, t.gameObject));
            return p;
        }

        /// <summary>Follow a saved path, tolerating objects that have shifted position among their siblings.</summary>
        static Transform Resolve(Scene scene, List<int> path, List<int> nameHashes)
        {
            Transform cur = null;
            var roots = scene.GetRootGameObjects();
            for (int depth = 0; depth < path.Count; depth++)
            {
                int index = path[depth];
                int count = depth == 0 ? roots.Length : cur.childCount;
                Func<int, Transform> at = i => depth == 0 ? roots[i].transform : cur.GetChild(i);
                Transform next = index >= 0 && index < count ? at(index) : null;
                if (nameHashes != null && (next == null || Hash(next.name) != nameHashes[depth]))
                {
                    next = null;
                    for (int i = 0; i < count; i++)
                        if (Hash(at(i).name) == nameHashes[depth]) { next = at(i); break; }
                }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        public static byte[] Capture()
        {
            var scene = SceneManager.GetActiveScene();
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                w.Write(scene.name);
                w.Write(DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                var gm = GameManager.Instance;
                long now = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds();
                w.Write(gm != null && gm.StartTimeStamp > 0 ? now - gm.StartTimeStamp : 0L);
                World.WriteVars(w);

                // Player
                var pc = PlayerController.Instance;
                w.Write(pc != null);
                if (pc != null)
                {
                    var p = pc.transform.position;
                    w.Write(p.x); w.Write(p.y); w.Write(p.z);
                    w.Write(pc.transform.eulerAngles.y);
                    w.Write(pc.ThirdPersonMovement != null && pc.ThirdPersonMovement.enabled);
                    w.Write(pc.MazeMovement != null && pc.MazeMovement.enabled);
                    w.Write(PlayerSync.LocalFace ?? "");
                }

                // World objects
                var records = new List<Action>();
                var comps = new List<Component>();
                var path = new List<int>();
                var names = new List<int>();
                Action<Transform> walk = null;
                walk = t =>
                {
                    if (Excluded(t)) return;
                    names.Add(Hash(t.name));
                    var pathCopy = new List<int>(path);
                    var namesCopy = new List<int>(names);
                    bool active = t.gameObject.activeSelf;
                    Tracked(t, comps);
                    var compCopy = new List<Component>(comps);
                    records.Add(() =>
                    {
                        WritePath(w, pathCopy);
                        foreach (int h in namesCopy) w.Write(h);
                        w.Write(active);
                        w.Write((byte)Mathf.Min(compCopy.Count, 255));
                        for (int i = 0; i < compCopy.Count && i < 255; i++)
                        {
                            var c = compCopy[i];
                            w.Write(Hash(c.GetType().Name));
                            w.Write(GetEnabled(c));
                            string[] fields;
                            if (!TrackedFields.TryGetValue(c.GetType(), out fields)) { w.Write((byte)0); continue; }
                            w.Write((byte)fields.Length);
                            foreach (string f in fields)
                            {
                                object v = c.GetType().GetField(f, Any).GetValue(c);
                                if (v is bool) { w.Write((byte)0); w.Write((bool)v); }
                                else if (v is int) { w.Write((byte)1); w.Write((int)v); }
                                else { w.Write((byte)2); w.Write(Convert.ToSingle(v)); }
                            }
                        }
                    });
                    for (int i = 0; i < t.childCount; i++)
                    {
                        path.Add(i);
                        walk(t.GetChild(i));
                        path.RemoveAt(path.Count - 1);
                    }
                    names.RemoveAt(names.Count - 1);
                };
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                {
                    path.Add(i);
                    walk(roots[i].transform);
                    path.RemoveAt(path.Count - 1);
                }
                w.Write(records.Count);
                foreach (var rec in records) rec();
                int total = 0;
                foreach (var root in roots) total += root.GetComponentsInChildren<Transform>(true).Length;
                Plugin.Log("Captured " + records.Count + " of " + total + " objects in " + scene.name);

                // Which fixed camera the scene was on (the camera volumes drive an animator)
                var animators = new List<Animator>();
                foreach (var cv in UnityEngine.Object.FindObjectsOfType<CameraVolume>())
                {
                    var a = Traverse.Create(cv).Field("animator").GetValue<Animator>();
                    if (a != null && a.isActiveAndEnabled && !animators.Contains(a)) animators.Add(a);
                }
                w.Write(animators.Count);
                foreach (var a in animators)
                {
                    WritePath(w, PathTo(a.transform));
                    w.Write(a.GetCurrentAnimatorStateInfo(0).fullPathHash);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        // ------------------------------------------------------------ load

        /// <summary>Start loading a state. In co-op the host sends it to everyone so the whole group loads.</summary>
        public static void LoadBytes(byte[] bytes, bool fromNetwork)
        {
            var p = new Pending { Bytes = bytes };
            using (var r = new BinaryReader(new MemoryStream(bytes)))
            {
                if (r.ReadInt32() != Magic) throw new InvalidDataException("Not a Rental Co-op save.");
                if (r.ReadInt32() != FormatVersion) throw new InvalidDataException("Save is from a different mod version.");
                p.Scene = r.ReadString();
                p.Label = r.ReadString();
                p.ElapsedMs = r.ReadInt64();
                World.ReadVars(r, true);
                p.Offset = (int)r.BaseStream.Position;
            }
            if (GameManager.Instance == null) throw new InvalidOperationException("Not in the game yet.");

            if (!fromNetwork && Plugin.S != null && Plugin.S.Ready && Plugin.S.IsHost)
                Plugin.S.Send(Msg.LoadState, w => { w.Write(bytes.Length); w.Write(bytes); });

            var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
            if (runner != null && runner.IsDialogueRunning)
            {
                try { runner.Stop(); } catch (Exception) { }
            }
            pending = p;
            Plugin.Log("Loading state: " + p.Scene + ", " + p.Label);
            World.ApplyingRemote = true;
            try { GameManager.Instance.TransitionToSceneImmediate(p.Scene); }
            finally { World.ApplyingRemote = false; }
        }

        public static void OnSceneLoaded(Scene scene)
        {
            if (pending == null) return;
            if (scene.name != pending.Scene) { pending = null; return; }
            // A loaded state must not replay the scene's opening conversation.
            foreach (var starter in UnityEngine.Object.FindObjectsOfType<RunEventsOnSceneStart>())
                UnityEngine.Object.Destroy(starter);
            var p = pending;
            Plugin.Runner.StartCoroutine(ApplyRoutine(scene, p));
        }

        static IEnumerator ApplyRoutine(Scene scene, Pending p)
        {
            // Let every Start() in the fresh scene run first.
            yield return null;
            yield return null;
            try
            {
                Apply(scene, p);
                Plugin.Toast("Loaded: " + p.Scene + ", " + p.Label);
            }
            catch (Exception ex)
            {
                Plugin.Toast("Load failed part-way: " + ex.Message);
                Plugin.Log("Load apply failed: " + ex);
            }
            pending = null;
        }

        static void Apply(Scene scene, Pending p)
        {
            using (var r = new BinaryReader(new MemoryStream(p.Bytes, p.Offset, p.Bytes.Length - p.Offset)))
            {
                var gm = GameManager.Instance;
                if (gm != null && p.ElapsedMs > 0)
                    gm.StartTimeStamp = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds() - p.ElapsedMs;

                bool hasPlayer = r.ReadBoolean();
                Vector3 pos = Vector3.zero;
                float rotY = 0f;
                bool third = false, maze = false;
                string face = "";
                if (hasPlayer)
                {
                    pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    rotY = r.ReadSingle();
                    third = r.ReadBoolean();
                    maze = r.ReadBoolean();
                    face = r.ReadString();
                }

                // World objects
                int count = r.ReadInt32();
                var seen = new HashSet<Transform>();
                var comps = new List<Component>();
                int missing = 0;
                var activate = new List<KeyValuePair<GameObject, bool>>();
                for (int n = 0; n < count; n++)
                {
                    var path = ReadPath(r);
                    var names = new List<int>(path.Count);
                    for (int i = 0; i < path.Count; i++) names.Add(r.ReadInt32());
                    bool active = r.ReadBoolean();
                    int compCount = r.ReadByte();
                    var t = Resolve(scene, path, names);
                    if (t == null) missing++;
                    else
                    {
                        seen.Add(t);
                        if (t.gameObject.activeSelf != active) activate.Add(new KeyValuePair<GameObject, bool>(t.gameObject, active));
                        Tracked(t, comps);
                    }
                    int ci = 0;
                    for (int i = 0; i < compCount; i++)
                    {
                        int typeHash = r.ReadInt32();
                        bool enabled = r.ReadBoolean();
                        int fieldCount = r.ReadByte();
                        var values = new object[fieldCount];
                        for (int f = 0; f < fieldCount; f++)
                        {
                            byte kind = r.ReadByte();
                            values[f] = kind == 0 ? (object)r.ReadBoolean() : kind == 1 ? (object)r.ReadInt32() : (object)r.ReadSingle();
                        }
                        if (t == null) continue;
                        // Scripts that removed themselves before the save (one-shot triggers) are removed again.
                        while (ci < comps.Count && Hash(comps[ci].GetType().Name) != typeHash)
                        {
                            if (comps[ci] is MonoBehaviour) UnityEngine.Object.Destroy(comps[ci]);
                            ci++;
                        }
                        if (ci >= comps.Count) continue;
                        var c = comps[ci++];
                        SetEnabled(c, enabled);
                        string[] fields;
                        if (fieldCount > 0 && TrackedFields.TryGetValue(c.GetType(), out fields) && fields.Length == fieldCount)
                        {
                            for (int f = 0; f < fieldCount; f++)
                            {
                                var fi = c.GetType().GetField(fields[f], Any);
                                fi.SetValue(c, Convert.ChangeType(values[f], fi.FieldType));
                            }
                        }
                    }
                    if (t != null)
                        for (; ci < comps.Count; ci++)
                            if (comps[ci] is MonoBehaviour) UnityEngine.Object.Destroy(comps[ci]);
                }
                foreach (var kv in activate) kv.Key.SetActive(kv.Value);

                // Objects that no longer existed when the state was saved
                int removed = 0;
                Action<Transform> prune = null;
                prune = t =>
                {
                    if (Excluded(t)) return;
                    if (!seen.Contains(t)) { if (t.gameObject.activeSelf) { t.gameObject.SetActive(false); removed++; } return; }
                    for (int i = 0; i < t.childCount; i++) prune(t.GetChild(i));
                };
                foreach (var root in scene.GetRootGameObjects()) prune(root.transform);

                // Camera
                int animCount = r.ReadInt32();
                for (int i = 0; i < animCount; i++)
                {
                    var path = ReadPath(r);
                    int state = r.ReadInt32();
                    var t = Resolve(scene, path, null);
                    var a = t != null ? t.GetComponent<Animator>() : null;
                    if (a != null && a.isActiveAndEnabled && a.HasState(0, state)) a.Play(state, 0, 0f);
                }

                // In co-op only the host's monster timer runs.
                if (Plugin.S != null && Plugin.S.Ready && !Plugin.S.IsHost)
                {
                    var bm = UnityEngine.Object.FindObjectOfType<BeastManager>();
                    if (bm != null) bm.randomSpawnTime = float.MaxValue;
                }

                // Player
                var pc = PlayerController.Instance;
                if (hasPlayer && pc != null)
                {
                    var cc = pc.GetComponent<CharacterController>();
                    if (cc != null) cc.enabled = false;
                    pc.transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, rotY, 0f));
                    if (cc != null) cc.enabled = true;
                    if (pc.ThirdPersonMovement != null) pc.ThirdPersonMovement.enabled = third;
                    if (pc.MazeMovement != null) pc.MazeMovement.enabled = maze;
                    if (face.Length > 0)
                    {
                        var changer = pc.GetComponentInChildren<ChangeUmiMaterial>(true);
                        try { if (changer != null) changer.ChangeFaceMaterial(face); } catch (Exception) { }
                    }
                }
                Plugin.Log("State applied: " + count + " objects, " + missing + " not found, " + removed + " removed, player=" + hasPlayer);
            }
        }
    }
}
