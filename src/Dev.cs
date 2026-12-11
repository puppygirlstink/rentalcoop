using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using Yarn.Unity;

namespace RentalCoop
{
    /// <summary>
    /// Developer helpers, only active when environment variables ask for them:
    ///   RENTALCOOP_DUMP=1            write every scene's scripted objects and the dialogue program to dump.txt, then quit
    ///   RENTALCOOP_AUTO=host|join    host / join a direct session on RENTALCOOP_PORT at startup
    ///   RENTALCOOP_TEST=1            with AUTO: run a scripted sync check, log STATUS lines, then quit
    /// </summary>
    public static class Dev
    {
        public static void Start(MonoBehaviour runner)
        {
            if (Environment.GetEnvironmentVariable("RENTALCOOP_DUMP") == "1") runner.StartCoroutine(Dump());
            if (Environment.GetEnvironmentVariable("RENTALCOOP_SAVETEST") == "1") runner.StartCoroutine(SaveTest());
            string auto = Environment.GetEnvironmentVariable("RENTALCOOP_AUTO");
            if (!string.IsNullOrEmpty(auto)) runner.StartCoroutine(Auto(auto));
        }

        // ------------------------------------------------------------ scripted two-instance check

        static IEnumerator Auto(string mode)
        {
            int port = Plugin.Port.Value;
            int.TryParse(Environment.GetEnvironmentVariable("RENTALCOOP_PORT") ?? "", out port);
            if (port <= 0) port = Plugin.Port.Value;
            bool test = Environment.GetEnvironmentVariable("RENTALCOOP_TEST") == "1";
            string testScene = Environment.GetEnvironmentVariable("RENTALCOOP_SCENE") ?? "InsideHouse";
            string testCommand = Environment.GetEnvironmentVariable("RENTALCOOP_COMMAND");
            Plugin.PlayerName.Value = mode + "-" + System.Diagnostics.Process.GetCurrentProcess().Id;

            bool lateJoin = Environment.GetEnvironmentVariable("RENTALCOOP_LATEJOIN") == "1";
            yield return new WaitForSecondsRealtime(mode != "host" && lateJoin ? 24f : 4f);
            if (mode == "host") Plugin.HostDirect(port); else Plugin.JoinDirect("127.0.0.1", port);
            if (!test) yield break;
            if (lateJoin)
            {
                // The host plays on alone first; the client must arrive into the same world.
                Plugin.Runner.StartCoroutine(StatusLoop(Time.realtimeSinceStartup + 45f));
                if (mode == "host")
                {
                    GameManager.Instance.TransitionToScene(testScene);
                    yield return new WaitForSecondsRealtime(8f);
                    var r0 = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
                    if (r0.IsDialogueRunning) r0.Stop();
                    var me = PlayerController.Instance;
                    var body = me.GetComponent<CharacterController>();
                    body.enabled = false; me.transform.position += new Vector3(1.5f, 0f, 2f); body.enabled = true;
                    GameObject.Find("Banquito").SetActive(false);
                    GameManager.Instance.VariableStorage.SetValue("$coopTest", true);
                    Plugin.Log("TEST host: world changed before anyone joined");
                }
                yield return new WaitForSecondsRealtime(mode == "host" ? 34f : 20f);
                Plugin.Log("TEST done");
                Application.Quit();
                yield break;
            }

            string conv = Environment.GetEnvironmentVariable("RENTALCOOP_CONVTEST");
            if (!string.IsNullOrEmpty(conv) && mode != "host") Plugin.Runner.StartCoroutine(ConvClient(conv));
            float seconds = 50f;
            float.TryParse(Environment.GetEnvironmentVariable("RENTALCOOP_SECONDS") ?? "", out seconds);
            if (seconds <= 0f) seconds = 50f;
            float end = Time.realtimeSinceStartup + seconds;
            string shot = Environment.GetEnvironmentVariable("RENTALCOOP_SHOT");
            if (!string.IsNullOrEmpty(shot)) Plugin.Runner.StartCoroutine(Shot(shot, seconds - 5f));
            Plugin.Runner.StartCoroutine(StatusLoop(end));
            if (mode == "host")
            {
                while (Plugin.S == null || Plugin.S.Players.Count == 0)
                {
                    if (Time.realtimeSinceStartup > end) break;
                    yield return null;
                }
                yield return new WaitForSecondsRealtime(3f);
                Plugin.Log("TEST host: going to " + testScene);
                GameManager.Instance.TransitionToScene(testScene);
                yield return new WaitForSecondsRealtime(9f);
                Plugin.Log("TEST host: setting $coopTest");
                GameManager.Instance.VariableStorage.SetValue("$coopTest", true);
                if (PlayerController.Instance != null)
                {
                    var cc = PlayerController.Instance.GetComponent<CharacterController>();
                    if (cc != null) cc.Move(new Vector3(0.4f, 0f, 0.3f));
                }
                if (!string.IsNullOrEmpty(testCommand))
                {
                    yield return new WaitForSecondsRealtime(2f);
                    Plugin.Log("TEST host: running world command <<" + testCommand + ">>");
                    var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
                    var dispatch = HarmonyLib.AccessTools.Method(typeof(DialogueRunner), "DispatchCommandToGameObject", new[] { typeof(string), typeof(Action) });
                    try
                    {
                        if (testCommand.StartsWith("@interact "))
                        {
                            var target = World.FindInteractable(testCommand.Substring(10));
                            Plugin.Log("TEST interactable found: " + (target != null));
                            HarmonyLib.AccessTools.Method(typeof(Interactable), "invokeInteractionDelayed").Invoke(target, null);
                            throw new OperationCanceledException("interaction sent");
                        }
                        if (!string.IsNullOrEmpty(conv)) World.OnDialogueStart("testnode");
                        World.OnLocalCommand(testCommand);
                        if (!string.IsNullOrEmpty(conv)) Plugin.Runner.StartCoroutine(EndRunSoon());
                        dispatch.Invoke(runner, new object[] { testCommand, (Action)(() => { }) });
                        if (Environment.GetEnvironmentVariable("RENTALCOOP_REPEAT") == "1")
                            dispatch.Invoke(runner, new object[] { testCommand, (Action)(() => Plugin.Log("TEST conversation continued after the failed command")) });
                    }
                    catch (Exception ex) { Plugin.Log("TEST command failed: " + (ex.InnerException ?? ex).Message); }
                }
            }
            while (Time.realtimeSinceStartup < end) yield return null;
            Plugin.Log("TEST done");
            Application.Quit();
        }

        static IEnumerator EndRunSoon()
        {
            yield return new WaitForSecondsRealtime(1f);
            World.OnDialogueEnd();
        }

        /// <summary>Client side of the same-conversation test: be "in" the conversation while the host runs it.</summary>
        static IEnumerator ConvClient(string kind)
        {
            while (Plugin.S == null || !Plugin.S.Ready) yield return null;
            yield return new WaitForSecondsRealtime(10f);
            Plugin.Log("TEST client: entering conversation testnode (" + kind + ")");
            World.OnDialogueStart("testnode");
            yield return new WaitForSecondsRealtime(7f);
            if (kind == "dup")
            {
                Plugin.Log("TEST client: own conversation runs the same command");
                World.OnLocalCommand(Environment.GetEnvironmentVariable("RENTALCOOP_COMMAND"));
            }
            yield return new WaitForSecondsRealtime(3f);
            Plugin.Log("TEST client: conversation over");
            World.OnDialogueEnd();
        }

        static IEnumerator Shot(string path, float after)
        {
            yield return new WaitForSecondsRealtime(after);
            ScreenCapture.CaptureScreenshot(path);
            Plugin.Log("TEST screenshot -> " + path);
        }

        static IEnumerator StatusLoop(float end)
        {
            while (Time.realtimeSinceStartup < end)
            {
                yield return new WaitForSecondsRealtime(2f);
                var sb = new StringBuilder("STATUS scene=" + World.SceneName);
                var s = Plugin.S;
                sb.Append(s == null ? " session=none" : " ready=" + s.Ready + " id=" + s.LocalId);
                var pc = PlayerController.Instance;
                sb.Append(pc != null ? " me=" + pc.transform.position.ToString("F2") : " me=nobody");
                bool flag = false;
                if (GameManager.Instance != null && GameManager.Instance.VariableStorage != null)
                    GameManager.Instance.VariableStorage.TryGetValue<bool>("$coopTest", out flag);
                sb.Append(" $coopTest=" + flag + " banquito=" + (GameObject.Find("Banquito") != null));
                if (s != null)
                    foreach (var p in s.Players.Values)
                        sb.Append(" | " + p.Name + " scene=" + p.Scene + " body=" + p.HasBody + " at=" + p.Pos.ToString("F2") +
                                  " avatar=" + (p.Avatar != null && p.Avatar.Alive ? p.Avatar.Root.transform.position.ToString("F2") : "none"));
                Plugin.Log(sb.ToString());
            }
        }

        // ------------------------------------------------------------ save state round trip

        static string WorldSummary()
        {
            var pc = PlayerController.Instance;
            var banquito = GameObject.Find("Banquito");
            var bm = UnityEngine.Object.FindObjectOfType<BeastManager>();
            bool flag = false;
            GameManager.Instance.VariableStorage.TryGetValue<bool>("$coopTest", out flag);
            var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
            return "scene=" + World.SceneName + " me=" + (pc != null ? pc.transform.position.ToString("F2") : "nobody") +
                   " banquito=" + (banquito != null) + " items=" + (bm != null ? bm.currentItems.ToString() : "?") +
                   " $coopTest=" + flag + " dialogue=" + (runner != null && runner.IsDialogueRunning) +
                   " canMove=" + (pc != null && pc.IsMovementEnabled());
        }

        /// <summary>Change the world, save, wreck it, load, and log the state at each step.</summary>
        static IEnumerator SaveTest()
        {
            yield return new WaitForSecondsRealtime(4f);
            GameManager.Instance.TransitionToScene("InsideHouse");
            yield return new WaitForSecondsRealtime(7f);
            var runner = UnityEngine.Object.FindObjectOfType<DialogueRunner>();
            if (runner.IsDialogueRunning) runner.Stop();
            var pc = PlayerController.Instance;
            pc.EnableMovement(true);
            yield return null;
            var cc = pc.GetComponent<CharacterController>();
            cc.enabled = false; pc.transform.position += new Vector3(1.5f, 0f, 2f); cc.enabled = true;
            GameObject.Find("Banquito").SetActive(false);
            UnityEngine.Object.FindObjectOfType<BeastManager>().currentItems = 2;
            GameManager.Instance.VariableStorage.SetValue("$coopTest", true);
            yield return new WaitForSecondsRealtime(1f);
            Plugin.Log("SAVETEST before save: " + WorldSummary() + " why=" + SaveStates.WhyNotSave());
            SaveStates.Save(4);
            yield return new WaitForSecondsRealtime(1f);
            // wreck the state: other scene, flag off
            GameManager.Instance.VariableStorage.SetValue("$coopTest", false);
            GameManager.Instance.TransitionToScene("Shrine");
            yield return new WaitForSecondsRealtime(7f);
            Plugin.Log("SAVETEST after wrecking: " + WorldSummary());
            SaveStates.Load(4);
            yield return new WaitForSecondsRealtime(8f);
            Plugin.Log("SAVETEST after load: " + WorldSummary());
            Application.Quit();
        }

        // ------------------------------------------------------------ scene + dialogue dump

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static IEnumerator Dump()
        {
            yield return new WaitForSecondsRealtime(2f);
            string path = Path.Combine(Path.GetDirectoryName(Plugin.I.Info.Location), "dump.txt");
            var sb = new StringBuilder();
            var projects = new HashSet<int>();
            int count = SceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < count; i++)
            {
                SceneManager.LoadScene(i);
                yield return null;
                var scene = SceneManager.GetActiveScene();
                sb.AppendLine("######## SCENE " + i + " " + scene.name);
                try { DumpScene(scene, sb); } catch (Exception ex) { sb.AppendLine("!! " + ex); }
                foreach (var proj in Resources.FindObjectsOfTypeAll<YarnProject>())
                {
                    if (!projects.Add(proj.GetInstanceID())) continue;
                    sb.AppendLine("######## YARN PROJECT " + proj.name);
                    try { DumpYarn(proj, sb); } catch (Exception ex) { sb.AppendLine("!! " + ex); }
                }
                File.WriteAllText(path, sb.ToString());
            }
            Plugin.Log("Dump written to " + path);
            Application.Quit();
        }

        static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent) parts.Insert(0, t.name);
            return string.Join("/", parts.ToArray());
        }

        static void DumpScene(Scene scene, StringBuilder sb)
        {
            var gameAssembly = typeof(PlayerController).Assembly;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null || mb.gameObject.scene != scene) continue;
                var type = mb.GetType();
                bool ours = type.Assembly == gameAssembly && (type.Namespace == null || !type.Namespace.StartsWith("Rewired"));
                if (!ours && !(mb is DialogueRunner)) continue;
                sb.AppendLine("[" + type.Name + "] " + PathOf(mb.transform) + (mb.gameObject.activeInHierarchy ? "" : " (inactive)") + (mb.enabled ? "" : " (disabled)"));
                foreach (var f in type.GetFields(Any))
                {
                    if (f.IsStatic) continue;
                    if (!f.IsPublic && f.GetCustomAttribute<SerializeField>() == null) continue;
                    object v;
                    try { v = f.GetValue(mb); } catch (Exception) { continue; }
                    var ev = v as UnityEventBase;
                    if (ev != null) { DumpEvent(f.Name, ev, sb); continue; }
                    if (v == null) continue;
                    if (v is string || v is bool || v is int || v is float || v is Vector2 || v is Vector3)
                        sb.AppendLine("    " + f.Name + " = " + v);
                    else if (v is UnityEngine.Object)
                    {
                        var o = (UnityEngine.Object)v;
                        if (o == null) continue;
                        var comp = o as Component;
                        var go = o as GameObject;
                        sb.AppendLine("    " + f.Name + " -> " + (comp != null ? PathOf(comp.transform) : go != null ? PathOf(go.transform) : o.name) + " <" + o.GetType().Name + ">");
                    }
                    else if (v is Array)
                    {
                        var arr = (Array)v;
                        var names = new List<string>();
                        foreach (var item in arr)
                        {
                            var c = item as Component;
                            names.Add(c != null ? PathOf(c.transform) : item != null ? item.ToString() : "null");
                        }
                        sb.AppendLine("    " + f.Name + " = [" + string.Join(", ", names.ToArray()) + "]");
                    }
                }
            }
        }

        static void DumpEvent(string name, UnityEventBase ev, StringBuilder sb)
        {
            int n = ev.GetPersistentEventCount();
            if (n == 0) return;
            IList calls = null;
            try
            {
                var group = typeof(UnityEventBase).GetField("m_PersistentCalls", Any).GetValue(ev);
                calls = group.GetType().GetField("m_Calls", Any).GetValue(group) as IList;
            }
            catch (Exception) { }
            for (int i = 0; i < n; i++)
            {
                var target = ev.GetPersistentTarget(i);
                string method = ev.GetPersistentMethodName(i);
                string arg = "";
                try
                {
                    var call = calls[i];
                    string mode = call.GetType().GetField("m_Mode", Any).GetValue(call).ToString();
                    var args = call.GetType().GetField("m_Arguments", Any).GetValue(call);
                    Func<string, object> get = fn => args.GetType().GetField(fn, Any).GetValue(args);
                    if (mode == "String") arg = "\"" + get("m_StringArgument") + "\"";
                    else if (mode == "Bool") arg = get("m_BoolArgument").ToString();
                    else if (mode == "Float") arg = get("m_FloatArgument").ToString();
                    else if (mode == "Int") arg = get("m_IntArgument").ToString();
                    else if (mode == "Object") { var o = get("m_ObjectArgument") as UnityEngine.Object; arg = o != null ? o.name : "null"; }
                    else if (mode != "Void") arg = mode;
                }
                catch (Exception) { }
                var comp = target as Component;
                var go = target as GameObject;
                string where = comp != null ? PathOf(comp.transform) : go != null ? PathOf(go.transform) : target != null ? target.name : "null";
                sb.AppendLine("    " + name + " => " + (target != null ? target.GetType().Name : "?") + "." + method + "(" + arg + ") on " + where);
            }
        }

        static void DumpYarn(YarnProject proj, StringBuilder sb)
        {
            var program = proj.GetProgram();
            foreach (var kv in program.Nodes)
            {
                sb.AppendLine("== node " + kv.Key);
                foreach (var ins in kv.Value.Instructions)
                {
                    string op = ins.Opcode.ToString();
                    string a0 = ins.Operands.Count > 0 ? ins.Operands[0].StringValue : "";
                    switch (op)
                    {
                        case "RunCommand": sb.AppendLine("    <<" + a0 + ">>"); break;
                        case "StoreVariable": sb.AppendLine("    set " + a0); break;
                        case "PushVariable": sb.AppendLine("    read " + a0); break;
                        case "PushString": sb.AppendLine("    str \"" + a0 + "\""); break;
                        case "RunNode": sb.AppendLine("    -> jump (node named by last str)"); break;
                        case "CallFunc": sb.AppendLine("    call " + a0); break;
                        case "AddOption":
                        case "RunLine":
                        {
                            string text = "";
                            try { text = proj.baseLocalization != null ? proj.baseLocalization.GetLocalizedString(a0) : ""; } catch (Exception) { }
                            if (text != null && text.Length > 70) text = text.Substring(0, 70) + "...";
                            sb.AppendLine("    " + (op == "RunLine" ? "line" : "option") + " " + a0 + " " + text);
                            break;
                        }
                    }
                }
            }
        }
    }
}
