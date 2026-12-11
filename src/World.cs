using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Yarn.Unity;

namespace RentalCoop
{
    /// <summary>
    /// Shared world state. Rental keeps its story in Yarn Spinner: flags live in one variable store and
    /// the world changes through dialogue commands. So the mod mirrors three things between players:
    /// scene changes, story flags, and the dialogue commands that alter the world. The monster's timer
    /// runs only on the host.
    /// </summary>
    public static class World
    {
        public static bool ApplyingRemote;
        static bool applyingBeast;

        // Scenes each player moves through on their own (menus).
        static readonly HashSet<string> LocalScenes = new HashSet<string> { "Language", "Splash", "TitleScreen" };

        // Dialogue commands that change the world for everybody. Everything else (camera close-ups,
        // sounds, freezing the reader's movement, achievements) stays with the player in the dialogue.
        public static readonly HashSet<string> WorldCommands = new HashSet<string>
        {
            "ToggleVisible", "EnableMeshRenderer", "DeactiveObject", "SetSpecialMaterial",
            "EnableHidingSpot", "GotItem", "ActivateBigRoomInteractables", "MoveMonster", "StartEndingCutscene",
        };

        static readonly List<KeyValuePair<string, string>> pendingCommands = new List<KeyValuePair<string, string>>();
        static int sceneLoadFrame;

        static string wantedScene;
        static float wantedSince;
        static string lastSceneRequest;
        static float lastSceneRequestTime = -100f;

        // The conversation this player is in (named by the node it started from) and the world commands it
        // has run so far; plus, per node, when this player's last run ended and what it ran.
        static string runNode;
        static float runStart;
        static readonly List<string> runCommands = new List<string>();
        class PastRun { public float Ended; public List<string> Commands; }
        static readonly Dictionary<string, PastRun> pastRuns = new Dictionary<string, PastRun>();
        // Commands from another player in the same conversation, held until this player's run ends.
        static readonly List<KeyValuePair<string, string>> heldCommands = new List<KeyValuePair<string, string>>();

        public static void OnDialogueStart(string node)
        {
            OnDialogueEnd();
            runNode = node;
            runStart = Time.unscaledTime;
            runCommands.Clear();
        }

        public static void OnDialogueEnd()
        {
            if (runNode == null) return;
            var past = new PastRun { Ended = Time.unscaledTime, Commands = new List<string>(runCommands) };
            pastRuns[runNode] = past;
            runNode = null;
            // Anything the other player's run did that ours did not (a different branch of the same
            // conversation, such as the one that starts the ending) still has to happen here.
            foreach (var held in heldCommands)
            {
                if (past.Commands.Remove(held.Value))
                    Plugin.Log("Skipped remote <<" + held.Value + ">>: this player's own conversation already did it");
                else
                    pendingCommands.Add(held);
            }
            heldCommands.Clear();
        }

        static bool beastPending;
        static Vector3 beastPos;

        static MethodInfo tryExecuteCommand;

        static Session S { get { return Plugin.S; } }
        static bool Live { get { return Plugin.S != null && Plugin.S.Ready; } }
        public static string SceneName { get { return SceneManager.GetActiveScene().name; } }

        // ---------------------------------------------------------------- scenes

        public static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single) return;
            runNode = null;
            pastRuns.Clear();
            heldCommands.Clear();
            beastPending = false;
            wantedScene = null;
            sceneLoadFrame = Time.frameCount;
            SaveStates.OnSceneLoaded(scene);
        }

        public static void OnLocalSceneTransition(GameManager gm, string target, bool immediate)
        {
            if (!Live || ApplyingRemote || LocalScenes.Contains(target)) return;
            if (!immediate && Traverse.Create(gm).Field("transitionOnGoing").GetValue<bool>()) return;
            lastSceneRequest = target;
            lastSceneRequestTime = Time.unscaledTime;
            S.Send(Msg.SceneChange, w => { w.Write(target); w.Write(immediate); });
        }

        public static void OnRemoteScene(string target, bool immediate)
        {
            if (target == lastSceneRequest && Time.unscaledTime - lastSceneRequestTime < 4f) return;
            GoToScene(target, immediate);
        }

        static void GoToScene(string target, bool immediate)
        {
            if (GameManager.Instance == null) return;
            lastSceneRequest = target;
            lastSceneRequestTime = Time.unscaledTime;
            wantedScene = target;
            wantedSince = Time.unscaledTime;
            Plugin.Log("Following to scene " + target);
            ApplyingRemote = true;
            try
            {
                if (immediate) GameManager.Instance.TransitionToSceneImmediate(target);
                else GameManager.Instance.TransitionToScene(target);
            }
            finally { ApplyingRemote = false; }
        }

        // ---------------------------------------------------------------- story flags

        public static void OnLocalVar(string name, byte kind, object value)
        {
            if (!Live || ApplyingRemote) return;
            S.Send(Msg.VarSet, w => WriteVar(w, name, kind, value));
        }

        static void WriteVar(BinaryWriter w, string name, byte kind, object value)
        {
            w.Write(name);
            w.Write(kind);
            if (kind == 0) w.Write((string)value ?? "");
            else if (kind == 1) w.Write((float)value);
            else w.Write((bool)value);
        }

        public static void OnRemoteVar(BinaryReader r)
        {
            string name = r.ReadString();
            byte kind = r.ReadByte();
            object value = kind == 0 ? (object)r.ReadString() : kind == 1 ? (object)r.ReadSingle() : (object)r.ReadBoolean();
            if (GameManager.Instance == null || GameManager.Instance.VariableStorage == null) return;
            var store = GameManager.Instance.VariableStorage;
            ApplyingRemote = true;
            try
            {
                if (kind == 0) store.SetValue(name, (string)value);
                else if (kind == 1) store.SetValue(name, (float)value);
                else store.SetValue(name, (bool)value);
            }
            catch (Exception ex) { Plugin.Log("Var " + name + ": " + ex.Message); }
            finally { ApplyingRemote = false; }
        }

        // ---------------------------------------------------------------- dialogue commands

        public static void OnLocalCommand(string text)
        {
            if (!Live || ApplyingRemote || string.IsNullOrEmpty(text)) return;
            string name = text.Trim().Split(' ')[0];
            if (!WorldCommands.Contains(name)) return;
            if (name == "SetSpecialMaterial") PlayerSync.RebuildAtFrame = Time.frameCount + 3;
            if (runNode != null) runCommands.Add(text);
            string scene = SceneName;
            string node = runNode ?? "";
            float elapsed = runNode != null ? Time.unscaledTime - runStart : 0f;
            S.Send(Msg.Command, w => { w.Write(scene); w.Write(text); w.Write(node); w.Write(elapsed); });
        }

        public static void OnRemoteCommand(string scene, string text, string node, float elapsed)
        {
            // Two players can be in the same conversation at overlapping times. Each game runs the
            // conversation's commands itself, so the other player's copy of a command is only applied
            // here if this player's own run did not (or will not) do the same thing.
            if (node.Length > 0 && scene == SceneName)
            {
                if (runNode == node)
                {
                    heldCommands.Add(new KeyValuePair<string, string>(scene, text));
                    return;
                }
                PastRun past;
                if (pastRuns.TryGetValue(node, out past) && past.Ended >= Time.unscaledTime - elapsed - 1f && past.Commands.Remove(text))
                {
                    Plugin.Log("Skipped remote <<" + text + ">>: this player's own conversation already did it");
                    return;
                }
            }
            pendingCommands.Add(new KeyValuePair<string, string>(scene, text));
        }

        static void RunCommand(string text)
        {
            if (text.StartsWith(InteractPrefix)) { RunInteract(text.Substring(InteractPrefix.Length)); return; }
            if (text.StartsWith("SetSpecialMaterial")) PlayerSync.RebuildAtFrame = Time.frameCount + 3;
            if (tryExecuteCommand == null)
                tryExecuteCommand = AccessTools.Method(AccessTools.TypeByName("Yarn.Unity.ActionManager"), "TryExecuteCommand");
            var args = new object[] { DialogueRunner.SplitCommandText(text).ToArray(), null };
            ApplyingRemote = true;
            try
            {
                var result = tryExecuteCommand.Invoke(null, args);
                Plugin.Log("Remote command <<" + text + ">>: " + result);
                var routine = args[1] as IEnumerator;
                if (routine != null) Plugin.Runner.StartCoroutine(routine);
            }
            catch (Exception ex)
            {
                Plugin.Log("Remote command <<" + text + ">> failed: " + (ex.InnerException ?? ex).Message);
            }
            finally { ApplyingRemote = false; }
        }

        // ---------------------------------------------------------------- direct interactions

        // A few interactions (placing the ritual objects in the shrine) change the world straight from
        // the interaction instead of through a dialogue command. Those are mirrored as "@interact <path>"
        // entries on the same channel, and the other players run only the world-changing part.
        const string InteractPrefix = "@interact ";
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly HashSet<string> WorldTargets = new HashSet<string>
        {
            "MeshRenderer", "SkinnedMeshRenderer", "BoxCollider", "Interactable", "AudioSource",
            "CheckWheterAllRitualObjectsAreReady", "GameObject",
        };

        struct EventCall { public UnityEngine.Object Target; public string Method; public object[] Args; }

        static List<EventCall> WorldCalls(Interactable it)
        {
            var result = new List<EventCall>();
            var ev = Traverse.Create(it).Field("onInteract").GetValue<UnityEngine.Events.UnityEvent>();
            if (ev == null) return result;
            var group = typeof(UnityEngine.Events.UnityEventBase).GetField("m_PersistentCalls", Any).GetValue(ev);
            var calls = group.GetType().GetField("m_Calls", Any).GetValue(group) as IList;
            int n = ev.GetPersistentEventCount();
            for (int i = 0; i < n && i < calls.Count; i++)
            {
                var target = ev.GetPersistentTarget(i);
                string method = ev.GetPersistentMethodName(i);
                if (target == null || !WorldTargets.Contains(target.GetType().Name)) continue;
                if (target is Interactable && method != "set_enabled") continue;
                var call = calls[i];
                string mode = call.GetType().GetField("m_Mode", Any).GetValue(call).ToString();
                var args = call.GetType().GetField("m_Arguments", Any).GetValue(call);
                object[] argv;
                if (mode == "Void") argv = new object[0];
                else if (mode == "Bool") argv = new object[] { args.GetType().GetField("m_BoolArgument", Any).GetValue(args) };
                else if (mode == "String") argv = new object[] { args.GetType().GetField("m_StringArgument", Any).GetValue(args) };
                else if (mode == "Float") argv = new object[] { args.GetType().GetField("m_FloatArgument", Any).GetValue(args) };
                else if (mode == "Int") argv = new object[] { args.GetType().GetField("m_IntArgument", Any).GetValue(args) };
                else continue;
                result.Add(new EventCall { Target = target, Method = method, Args = argv });
            }
            return result;
        }

        public static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent) parts.Insert(0, t.name);
            return string.Join("/", parts.ToArray());
        }

        public static void OnLocalInteract(Interactable it)
        {
            if (!Live || ApplyingRemote) return;
            try
            {
                if (WorldCalls(it).Count == 0) return;
                string text = InteractPrefix + PathOf(it.transform);
                string scene = SceneName;
                S.Send(Msg.Command, w => { w.Write(scene); w.Write(text); w.Write(""); w.Write(0f); });
            }
            catch (Exception ex) { Plugin.Log("Interact: " + ex.Message); }
        }

        public static Interactable FindInteractable(string path)
        {
            foreach (var it in Resources.FindObjectsOfTypeAll<Interactable>())
                if (it != null && it.gameObject.scene.IsValid() && PathOf(it.transform) == path) return it;
            return null;
        }

        static void RunInteract(string path)
        {
            var it = FindInteractable(path);
            if (it == null) { Plugin.Log("Remote interaction: no object at " + path); return; }
            ApplyingRemote = true;
            try
            {
                int ran = 0;
                foreach (var c in WorldCalls(it))
                {
                    var types = new Type[c.Args.Length];
                    for (int i = 0; i < types.Length; i++) types[i] = c.Args[i].GetType();
                    var m = c.Target.GetType().GetMethod(c.Method, Any, null, types, null);
                    if (m == null) continue;
                    m.Invoke(c.Target, c.Args);
                    ran++;
                }
                it.visited = true;
                Plugin.Log("Remote interaction " + path + ": " + ran + " world effects");
            }
            catch (Exception ex) { Plugin.Log("Remote interaction " + path + " failed: " + (ex.InnerException ?? ex).Message); }
            finally { ApplyingRemote = false; }
        }

        // ---------------------------------------------------------------- joining

        public static void WriteVars(BinaryWriter w)
        {
            var floats = new Dictionary<string, float>();
            var strings = new Dictionary<string, string>();
            var bools = new Dictionary<string, bool>();
            if (GameManager.Instance != null && GameManager.Instance.VariableStorage != null)
            {
                var all = GameManager.Instance.VariableStorage.GetAllVariables();
                floats = all.Item1; strings = all.Item2; bools = all.Item3;
            }
            w.Write(floats.Count);
            foreach (var kv in floats) { w.Write(kv.Key); w.Write(kv.Value); }
            w.Write(strings.Count);
            foreach (var kv in strings) { w.Write(kv.Key); w.Write(kv.Value ?? ""); }
            w.Write(bools.Count);
            foreach (var kv in bools) { w.Write(kv.Key); w.Write(kv.Value); }
        }

        /// <summary>Read story flags into the game. With clear, flags not in the data are forgotten.</summary>
        public static void ReadVars(BinaryReader r, bool clear)
        {
            var floats = new Dictionary<string, float>();
            var strings = new Dictionary<string, string>();
            var bools = new Dictionary<string, bool>();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { string k = r.ReadString(); floats[k] = r.ReadSingle(); }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) { string k = r.ReadString(); strings[k] = r.ReadString(); }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) { string k = r.ReadString(); bools[k] = r.ReadBoolean(); }
            var store = GameManager.Instance != null ? GameManager.Instance.VariableStorage : null;
            if (store == null) return;
            ApplyingRemote = true;
            try { store.SetAllVariables(floats, strings, bools, clear); }
            finally { ApplyingRemote = false; }
        }

        public static void WriteWelcome(BinaryWriter w)
        {
            string scene = SceneName;
            w.Write(scene);
            // A player joining mid-game receives the host's world as a save state.
            byte[] state = null;
            if (!LocalScenes.Contains(scene) && GameManager.Instance != null)
            {
                try { state = SaveStates.Capture(); }
                catch (Exception ex) { Plugin.Log("Welcome state: " + ex.Message); }
            }
            w.Write(state != null);
            if (state != null) { w.Write(state.Length); w.Write(state); }
            else WriteVars(w);
        }

        public static void ReadWelcome(BinaryReader r)
        {
            string scene = r.ReadString();
            if (r.ReadBoolean())
            {
                byte[] state = r.ReadBytes(r.ReadInt32());
                try { SaveStates.LoadBytes(state, true); }
                catch (Exception ex) { Plugin.Log("Welcome state: " + ex.Message); }
            }
            else ReadVars(r, false);
        }

        // ---------------------------------------------------------------- monster

        /// <summary>Prefix for BeastManager.ActivateBeast. Only the host's timer may summon the monster.</summary>
        public static bool OnActivateBeast(BeastManager bm)
        {
            if (!Live || applyingBeast) return true;
            if (!S.IsHost) return false;
            var beast = Traverse.Create(bm).Field("beast").GetValue<BeastAI>();
            Vector3 p = beast != null ? beast.transform.position : Vector3.zero;
            S.Send(Msg.BeastActivate, w => { w.Write(p.x); w.Write(p.y); w.Write(p.z); });
            return true;
        }

        /// <summary>Postfix for BeastManager.ResetTimer. Clients never count down on their own.</summary>
        public static void OnResetTimer(BeastManager bm)
        {
            if (Live && !S.IsHost) bm.randomSpawnTime = float.MaxValue;
        }

        public static void OnRemoteBeast(Vector3 pos)
        {
            beastPending = true;
            beastPos = pos;
        }

        static void TickBeast()
        {
            if (!beastPending) return;
            var bm = UnityEngine.Object.FindObjectOfType<BeastManager>();
            if (bm == null) return;
            var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
            // Wait until this player is free: the monster's entrance starts its own dialogue.
            if (bm.IsBeastActive() || (runner != null && runner.IsDialogueRunning)) return;
            beastPending = false;
            var beast = Traverse.Create(bm).Field("beast").GetValue<BeastAI>();
            if (beast != null) beast.transform.position = beastPos;
            applyingBeast = true;
            try { AccessTools.Method(typeof(BeastManager), "ActivateBeast").Invoke(bm, null); }
            catch (Exception ex) { Plugin.Log("Beast: " + (ex.InnerException ?? ex).Message); }
            finally { applyingBeast = false; }
        }

        // ---------------------------------------------------------------- per-frame

        public static void Update()
        {
            if (!Live)
            {
                pendingCommands.Clear();
                beastPending = false;
                wantedScene = null;
                return;
            }

            // Commands wait for their scene to finish loading (one frame so Awake/Start have run).
            if (pendingCommands.Count > 0 && Time.frameCount > sceneLoadFrame + 1)
            {
                string scene = SceneName;
                for (int i = 0; i < pendingCommands.Count; i++)
                {
                    if (pendingCommands[i].Key != scene) continue;
                    string text = pendingCommands[i].Value;
                    pendingCommands.RemoveAt(i--);
                    RunCommand(text);
                }
                if (pendingCommands.Count > 64) pendingCommands.RemoveRange(0, pendingCommands.Count - 64);
            }

            TickBeast();

            // If a follow-the-group scene change was swallowed (we were mid-transition), try again.
            if (wantedScene != null && Time.unscaledTime - wantedSince > 6f)
            {
                string target = wantedScene;
                wantedScene = null;
                if (SceneName != target) GoToScene(target, true);
            }
        }
    }

    public static class Patches
    {
        public static void Apply(Harmony h)
        {
            var self = typeof(Patches);
            Patch(h, AccessTools.Method(typeof(GameManager), "TransitionToScene"), self, "ScenePrefix", null);
            Patch(h, AccessTools.Method(typeof(GameManager), "TransitionToSceneImmediate"), self, "SceneImmediatePrefix", null);
            Patch(h, AccessTools.Method(typeof(InMemoryVariableStorage), "SetValue", new[] { typeof(string), typeof(string) }), self, null, "VarStringPostfix");
            Patch(h, AccessTools.Method(typeof(InMemoryVariableStorage), "SetValue", new[] { typeof(string), typeof(float) }), self, null, "VarFloatPostfix");
            Patch(h, AccessTools.Method(typeof(InMemoryVariableStorage), "SetValue", new[] { typeof(string), typeof(bool) }), self, null, "VarBoolPostfix");
            Patch(h, AccessTools.Method(typeof(DialogueRunner), "HandleCommand"), self, "CommandPrefix", null);
            Patch(h, AccessTools.Method(typeof(DialogueRunner), "StartDialogue"), self, "DialogueStartPrefix", null);
            Patch(h, AccessTools.Method(typeof(DialogueRunner), "HandleDialogueComplete"), self, null, "DialogueCompletePostfix");
            Patch(h, AccessTools.Method(typeof(DialogueRunner), "DispatchCommandToGameObject", new[] { typeof(string), typeof(Action) }), self, null, "DispatchPostfix");
            Patch(h, AccessTools.Method(typeof(BeastManager), "ActivateBeast"), self, "BeastPrefix", null);
            Patch(h, AccessTools.Method(typeof(BeastManager), "ResetTimer"), self, null, "BeastTimerPostfix");
            Patch(h, AccessTools.Method(typeof(ChangeUmiMaterial), "ChangeFaceMaterial"), self, null, "FacePostfix");
            Patch(h, AccessTools.Method(typeof(Interactable), "invokeInteractionDelayed"), self, "InteractPrefix", null);
        }

        static void Patch(Harmony h, MethodBase target, Type self, string prefix, string postfix)
        {
            try
            {
                if (target == null) { Plugin.Log("Patch target missing for " + (prefix ?? postfix)); return; }
                h.Patch(target,
                    prefix != null ? new HarmonyMethod(AccessTools.Method(self, prefix)) : null,
                    postfix != null ? new HarmonyMethod(AccessTools.Method(self, postfix)) : null);
            }
            catch (Exception ex)
            {
                Plugin.Log("Patch " + (prefix ?? postfix) + " failed: " + ex.Message);
            }
        }

        static void ScenePrefix(GameManager __instance, string __0) { World.OnLocalSceneTransition(__instance, __0, false); }
        static void SceneImmediatePrefix(GameManager __instance, string __0) { World.OnLocalSceneTransition(__instance, __0, true); }
        static void VarStringPostfix(string __0, string __1) { World.OnLocalVar(__0, 0, __1); }
        static void VarFloatPostfix(string __0, float __1) { World.OnLocalVar(__0, 1, __1); }
        static void VarBoolPostfix(string __0, bool __1) { World.OnLocalVar(__0, 2, __1); }
        static void CommandPrefix(Yarn.Command __0) { World.OnLocalCommand(__0.Text); }
        static void DialogueStartPrefix(string __0) { World.OnDialogueStart(__0); }
        static void DialogueCompletePostfix() { World.OnDialogueEnd(); }

        // The game's dialogue runner never continues after a command that fails (for example one aimed at
        // an object another player already removed), which would leave the player stuck in the conversation.
        static void DispatchPostfix(object __result, string __0, Action __1)
        {
            if (__result == null || __result.ToString() != "Failed" || __1 == null) return;
            Plugin.Log("Dialogue command <<" + __0 + ">> failed here; continuing the conversation");
            try { __1(); }
            catch (Exception ex) { Plugin.Log("Continue after failed command: " + ex.Message); }
        }
        static void InteractPrefix(Interactable __instance) { World.OnLocalInteract(__instance); }
        static bool BeastPrefix(BeastManager __instance) { return World.OnActivateBeast(__instance); }
        static void BeastTimerPostfix(BeastManager __instance) { World.OnResetTimer(__instance); }

        static void FacePostfix(ChangeUmiMaterial __instance, string __0)
        {
            // Only the real Umi counts, not avatar copies.
            if (PlayerController.Instance == null || !__instance.transform.IsChildOf(PlayerController.Instance.transform)) return;
            PlayerSync.LocalFace = __0;
            if (Plugin.S != null && Plugin.S.Ready) Plugin.S.Send(Msg.Face, w => w.Write(__0));
        }
    }
}
