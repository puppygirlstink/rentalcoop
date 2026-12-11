using System;
using System.Diagnostics;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RentalCoop
{
    [BepInPlugin("rentalcoop", "Rental Co-op", "0.2.1")]
    public class Plugin : BaseUnityPlugin
    {
        public static Plugin I;
        public static CoopRunner Runner;
        public static Session S;

        public static ConfigEntry<string> PlayerName;
        public static ConfigEntry<int> Port;
        public static ConfigEntry<string> LastAddress;
        public static ConfigEntry<KeyCode> MenuKey;
        public static ConfigEntry<KeyCode> QuickSaveKey;
        public static ConfigEntry<KeyCode> QuickLoadKey;

        static StreamWriter logFile;
        static string toast;
        static float toastUntil;
        public static string LastError;

        void Awake()
        {
            I = this;
            PlayerName = Config.Bind("General", "PlayerName", "", "Name shown to other players. Empty = your Steam name.");
            Port = Config.Bind("Direct", "Port", 27420, "TCP port used when hosting or joining a direct connection.");
            LastAddress = Config.Bind("Direct", "LastAddress", "127.0.0.1", "Last address joined.");
            MenuKey = Config.Bind("General", "MenuKey", KeyCode.F6, "Opens the co-op menu.");
            QuickSaveKey = Config.Bind("Saves", "QuickSaveKey", KeyCode.F5, "Saves to the quick slot.");
            QuickLoadKey = Config.Bind("Saves", "QuickLoadKey", KeyCode.F9, "Loads the quick slot.");

            try
            {
                string dir = Path.Combine(Path.GetDirectoryName(Info.Location), "logs");
                Directory.CreateDirectory(dir);
                logFile = new StreamWriter(Path.Combine(dir, "coop-" + Process.GetCurrentProcess().Id + ".log"), false) { AutoFlush = true };
            }
            catch (Exception) { }

            Patches.Apply(new Harmony("rentalcoop"));
            SceneManager.sceneLoaded += World.OnSceneLoaded;

            // The mod lives on its own object so nothing in the game can disable it.
            var go = new GameObject("RentalCoop");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            Runner = go.AddComponent<CoopRunner>();
            Log("Rental Co-op 0.2.1 loaded");
        }

        public static void Log(string s)
        {
            if (I != null) I.Logger.LogInfo(s);
            try { if (logFile != null) logFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s); }
            catch (Exception) { }
        }

        public static void Toast(string s)
        {
            toast = s;
            toastUntil = Time.unscaledTime + 5f;
        }

        public static string ToastText { get { return Time.unscaledTime < toastUntil ? toast : null; } }

        public static bool SteamReady
        {
            get
            {
                try { return SteamManager.Initialized; }
                catch (Exception) { return false; }
            }
        }

        public static string LocalName()
        {
            if (!string.IsNullOrEmpty(PlayerName.Value)) return PlayerName.Value;
            try { if (SteamReady) return SteamFriends.GetPersonaName(); }
            catch (Exception) { }
            return "Player";
        }

        public static void HostDirect(int port)
        {
            Disconnect(null);
            try
            {
                S = new Session(new TcpTransport(port), true);
                Log("Hosting direct on port " + port);
            }
            catch (Exception ex) { Fail("Could not host on port " + port + ": " + ex.Message); }
        }

        public static void JoinDirect(string address, int port)
        {
            Disconnect(null);
            try
            {
                S = new Session(new TcpTransport(address, port), false);
                Log("Joining " + address + ":" + port);
            }
            catch (Exception ex) { Fail("Could not join " + address + ": " + ex.Message); }
        }

        public static void HostSteam()
        {
            Disconnect(null);
            if (!SteamReady) { Fail("Steam is not running."); return; }
            try
            {
                S = new Session(new SteamTransport(true, CSteamID.Nil), true);
                Log("Hosting through Steam");
            }
            catch (Exception ex) { Fail("Steam hosting failed: " + ex.Message); }
        }

        public static void JoinSteam(CSteamID lobby)
        {
            Disconnect(null);
            if (!SteamReady) { Fail("Steam is not running."); return; }
            try
            {
                S = new Session(new SteamTransport(false, lobby), false);
                Log("Joining Steam lobby " + lobby.m_SteamID);
            }
            catch (Exception ex) { Fail("Steam join failed: " + ex.Message); }
        }

        static void Fail(string message)
        {
            S = null;
            LastError = message;
            Log(message);
            Toast(message);
        }

        public static void Disconnect(string reason)
        {
            if (S != null)
            {
                var old = S;
                S = null;
                old.Close();
                Log("Disconnected" + (reason != null ? ": " + reason : ""));
            }
            if (reason != null)
            {
                LastError = reason;
                Toast(reason);
            }
        }
    }

    public class CoopRunner : MonoBehaviour
    {
        bool menuOpen;
        Rect window = new Rect(40, 40, 380, 0);
        string addressField;
        string nameField;
        bool steamHooked;
        float steamCheckAt = 5f;
        Callback<GameLobbyJoinRequested_t> cbJoinRequested;
        bool cursorSaved, prevVisible;
        CursorLockMode prevLock;
        GUIStyle tagStyle;

        void Start()
        {
            addressField = Plugin.LastAddress.Value + ":" + Plugin.Port.Value;
            nameField = Plugin.PlayerName.Value;
            Dev.Start(this);
            Plugin.Toast("Rental Co-op: " + Plugin.MenuKey.Value + " menu, " + Plugin.QuickSaveKey.Value + " quick save, " + Plugin.QuickLoadKey.Value + " quick load");
        }

        void Update()
        {
            HookSteam();
            if (Plugin.S != null)
            {
                try { Plugin.S.Update(); }
                catch (Exception ex) { Plugin.Log("Session: " + ex); }
            }
            if (Plugin.S != null)
            {
                try { PlayerSync.Update(Plugin.S); }
                catch (Exception ex) { Plugin.Log("PlayerSync: " + ex); }
            }
            try { World.Update(); }
            catch (Exception ex) { Plugin.Log("World: " + ex); }

            if (Input.GetKeyDown(Plugin.MenuKey.Value)) SetMenu(!menuOpen);
            if (Input.GetKeyDown(Plugin.QuickSaveKey.Value)) SaveStates.Save(0);
            if (Input.GetKeyDown(Plugin.QuickLoadKey.Value)) SaveStates.Load(0);
            if (menuOpen)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
        }

        void SetMenu(bool open)
        {
            menuOpen = open;
            if (open)
            {
                prevVisible = Cursor.visible;
                prevLock = Cursor.lockState;
                cursorSaved = true;
            }
            else if (cursorSaved)
            {
                Cursor.visible = prevVisible;
                Cursor.lockState = prevLock;
            }
        }

        /// <summary>Steam invites: accepting one (or joining through the friends list) lands here.</summary>
        void HookSteam()
        {
            if (steamHooked || Time.unscaledTime < steamCheckAt) return;
            steamCheckAt = Time.unscaledTime + 2f;
            if (!Plugin.SteamReady) return;
            steamHooked = true;
            try
            {
                cbJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(r =>
                {
                    Plugin.Log("Steam invite accepted");
                    Plugin.JoinSteam(r.m_steamIDLobby);
                });
                // Steam starts the game with "+connect_lobby <id>" when an invite is accepted while it is closed.
                var args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    ulong id;
                    if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out id))
                        Plugin.JoinSteam(new CSteamID(id));
                }
            }
            catch (Exception ex) { Plugin.Log("Steam hook: " + ex.Message); }
        }

        void OnApplicationQuit()
        {
            Plugin.Disconnect(null);
        }

        void OnGUI()
        {
            DrawNameTags();
            string toast = Plugin.ToastText;
            if (toast != null)
                GUI.Label(new Rect(12, Screen.height - 34, Screen.width - 24, 24), toast);
            if (menuOpen)
                window = GUILayout.Window(0x52434F, window, DrawWindow, "Rental Co-op");
        }

        void DrawNameTags()
        {
            var s = Plugin.S;
            if (s == null || s.Players.Count == 0) return;
            var cam = GameCamera();
            if (cam == null) return;
            if (tagStyle == null)
                tagStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            foreach (var p in s.Players.Values)
            {
                if (p.Avatar == null || !p.Avatar.Alive || !p.Visible) continue;
                // The game draws to a small render texture shown on a UI image, so go through
                // viewport coordinates and map them onto wherever that image sits on screen.
                Vector3 vp = cam.WorldToViewportPoint(p.Avatar.Root.transform.position + Vector3.up * (p.Avatar.Height + 0.15f));
                if (vp.z <= 0f || vp.x < 0f || vp.x > 1f || vp.y < 0f || vp.y > 1f) continue;
                Rect view = GameViewRect(cam);
                // Keep the label inside the game picture: the black bars beside it are never redrawn.
                float x = Mathf.Clamp(view.x + vp.x * view.width - 100f, view.x, Mathf.Max(view.x, view.xMax - 200f));
                float y = Mathf.Clamp(view.y + (1f - vp.y) * view.height - 22f, view.y, Mathf.Max(view.y, view.yMax - 22f));
                var rect = new Rect(x, y, 200, 22);
                GUI.color = Color.black;
                GUI.Label(new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height), p.Name, tagStyle);
                GUI.color = Color.white;
                GUI.Label(rect, p.Name, tagStyle);
            }
        }

        Camera gameCamera;

        /// <summary>The camera the player looks through. Mirrors have cameras too, so go by name first.</summary>
        Camera GameCamera()
        {
            if (gameCamera != null && gameCamera.isActiveAndEnabled) return gameCamera;
            var go = GameObject.Find("Main Camera");
            gameCamera = go != null ? go.GetComponent<Camera>() : null;
            if (gameCamera == null || !gameCamera.isActiveAndEnabled) gameCamera = Camera.main;
            return gameCamera;
        }

        RenderTexture viewFor;
        UnityEngine.UI.RawImage viewImage;
        readonly Vector3[] corners = new Vector3[4];

        /// <summary>Screen rectangle (GUI coordinates, y down) that shows the game camera's picture.</summary>
        Rect GameViewRect(Camera cam)
        {
            var full = new Rect(0, 0, Screen.width, Screen.height);
            var rt = cam.targetTexture;
            if (rt == null) return full;
            if (viewFor != rt || viewImage == null)
            {
                viewFor = rt;
                viewImage = null;
                foreach (var img in FindObjectsOfType<UnityEngine.UI.RawImage>())
                    if (img.texture == rt) { viewImage = img; break; }
            }
            if (viewImage == null || viewImage.canvas == null || viewImage.canvas.renderMode != RenderMode.ScreenSpaceOverlay) return full;
            viewImage.rectTransform.GetWorldCorners(corners);
            float w = corners[2].x - corners[0].x, h = corners[2].y - corners[0].y;
            if (w < 8f || h < 8f) return full;
            return new Rect(corners[0].x, Screen.height - corners[2].y, w, h);
        }

        void DrawWindow(int id)
        {
            var s = Plugin.S;
            if (s == null)
            {
                GUILayout.Label("Your name (empty = Steam name)");
                string n = GUILayout.TextField(nameField ?? "", 24);
                if (n != nameField) { nameField = n; Plugin.PlayerName.Value = n; }

                GUILayout.Space(8);
                GUI.enabled = Plugin.SteamReady;
                if (GUILayout.Button("Host with Steam (invite friends)")) Plugin.HostSteam();
                GUI.enabled = true;
                if (GUILayout.Button("Host direct connection (port " + Plugin.Port.Value + ")")) Plugin.HostDirect(Plugin.Port.Value);

                GUILayout.Space(8);
                GUILayout.Label("Join a direct host (address:port)");
                addressField = GUILayout.TextField(addressField ?? "", 64);
                if (GUILayout.Button("Join"))
                {
                    string host = addressField.Trim();
                    int port = Plugin.Port.Value;
                    int colon = host.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(host.Substring(colon + 1), out port)) host = host.Substring(0, colon);
                    else port = Plugin.Port.Value;
                    Plugin.LastAddress.Value = host;
                    Plugin.JoinDirect(host, port);
                }
                GUILayout.Space(4);
                GUILayout.Label("To join a Steam host, accept their invite or use Join Game on your friends list.");
                if (!string.IsNullOrEmpty(Plugin.LastError)) GUILayout.Label("Last message: " + Plugin.LastError);
            }
            else
            {
                GUILayout.Label(s.Describe());
                GUILayout.Label("You: " + Plugin.LocalName() + (s.IsHost ? " (host)" : ""));
                foreach (var p in s.Players.Values)
                    GUILayout.Label("  " + p.Name + (p.Id == 0 ? " (host)" : ""));
                var steam = s.T as SteamTransport;
                if (steam != null && s.IsHost)
                {
                    GUI.enabled = steam.LobbyReady;
                    if (GUILayout.Button("Invite friends...")) SteamFriends.ActivateGameOverlayInviteDialog(steam.Lobby);
                    GUI.enabled = true;
                }
                GUILayout.Space(8);
                if (GUILayout.Button(s.IsHost ? "Stop hosting" : "Leave")) Plugin.Disconnect(null);
            }
            GUILayout.Space(10);
            GUILayout.Label("Save states  (" + Plugin.QuickSaveKey.Value + " quick save, " + Plugin.QuickLoadKey.Value + " quick load)");
            string noSave = SaveStates.WhyNotSave();
            string noLoad = SaveStates.WhyNotLoad();
            for (int slot = 0; slot < SaveStates.SlotCount; slot++)
            {
                string info = SaveStates.Info(slot);
                GUILayout.BeginHorizontal();
                GUILayout.Label((slot == 0 ? "Quick" : "Slot " + slot) + ": " + (info ?? "empty"), GUILayout.Width(250));
                GUI.enabled = noSave == null;
                if (GUILayout.Button("Save")) SaveStates.Save(slot);
                GUI.enabled = noLoad == null && info != null;
                if (GUILayout.Button("Load")) { SaveStates.Load(slot); SetMenu(false); }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
            if (noSave != null) GUILayout.Label(noSave);
            else if (noLoad != null) GUILayout.Label(noLoad);
            GUILayout.Space(4);
            GUILayout.Label(Plugin.MenuKey.Value + " closes this menu.");
            GUI.DragWindow();
        }
    }
}
