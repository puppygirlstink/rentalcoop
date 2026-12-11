using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace RentalCoop
{
    public static class Protocol
    {
        public const int Version = 3;
    }

    public enum Msg : byte
    {
        Hello = 1,      // client -> host: version, name
        Welcome,        // host -> client: your id, players, scene, story flags, command log
        Refused,        // host -> client: reason
        PlayerJoined,   // host -> clients
        PlayerLeft,     // host -> clients
        PlayerState,    // everyone, unreliable, 20 Hz
        SceneChange,    // everyone
        VarSet,         // everyone
        Command,        // everyone: a world-changing dialogue command
        BeastActivate,  // host -> clients
        Face,           // everyone: Umi's face material changed
        LoadState,      // host -> clients: load this save state
    }

    public class RemotePlayer
    {
        public byte Id;
        public string Name = "Player";
        public int Scene = -1;
        public bool HasBody;
        public bool Visible = true;
        public Vector3 Pos;
        public float RotY;
        public float Speed;
        public bool Reversed;
        public string Face;
        public bool Fresh;
        public RemoteAvatar Avatar;
    }

    /// <summary>One co-op session. The host is player 0 and relays everything between clients.</summary>
    public class Session
    {
        public readonly ITransport T;
        public readonly bool IsHost;
        public byte LocalId;
        public bool Ready;
        public readonly Dictionary<byte, RemotePlayer> Players = new Dictionary<byte, RemotePlayer>();

        readonly Dictionary<int, byte> peerIds = new Dictionary<int, byte>();
        readonly List<NetEvent> events = new List<NetEvent>();
        byte nextId = 1;

        public Session(ITransport transport, bool host)
        {
            T = transport;
            IsHost = host;
            if (host) { LocalId = 0; Ready = true; }
        }

        public string Describe()
        {
            if (!Ready) return T.Describe() + " - connecting...";
            return T.Describe() + " - " + (Players.Count + 1) + " player" + (Players.Count == 0 ? "" : "s");
        }

        public void Update()
        {
            events.Clear();
            T.Poll(events);
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                switch (e.Type)
                {
                    case NetEventType.Connected:
                        if (!IsHost)
                            SendRaw(0, Build(Msg.Hello, 0, w => { w.Write(Protocol.Version); w.Write(Plugin.LocalName()); }), true);
                        break;
                    case NetEventType.Disconnected:
                        if (IsHost)
                        {
                            byte id;
                            if (peerIds.TryGetValue(e.Peer, out id))
                            {
                                peerIds.Remove(e.Peer);
                                RemovePlayer(id);
                                Send(Msg.PlayerLeft, w => w.Write(id));
                            }
                        }
                        else
                        {
                            Plugin.Disconnect("The host left the game.");
                            return;
                        }
                        break;
                    case NetEventType.Failed:
                        Plugin.Disconnect(e.Text);
                        return;
                    case NetEventType.Data:
                        try { OnData(e.Peer, e.Data); }
                        catch (Exception ex) { Plugin.Log("Bad packet: " + ex); }
                        if (Plugin.S != this) return;
                        break;
                }
            }
        }

        static byte[] Build(Msg m, byte sender, Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)m);
                w.Write(sender);
                if (write != null) write(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        void SendRaw(int peer, byte[] data, bool reliable)
        {
            T.Send(peer, data, reliable);
        }

        /// <summary>Send to every other player (clients go through the host).</summary>
        public void Send(Msg m, Action<BinaryWriter> write, bool reliable = true)
        {
            if (!Ready) return;
            var d = Build(m, LocalId, write);
            if (IsHost) { foreach (int p in peerIds.Keys) SendRaw(p, d, reliable); }
            else SendRaw(0, d, reliable);
        }

        void OnData(int peer, byte[] d)
        {
            if (d.Length < 2) return;
            var m = (Msg)d[0];
            using (var r = new BinaryReader(new MemoryStream(d, 2, d.Length - 2)))
            {
                if (IsHost)
                {
                    if (m == Msg.Hello) { HandleHello(peer, r); return; }
                    byte id;
                    if (!peerIds.TryGetValue(peer, out id)) return;
                    // Clients may only send gameplay messages; the host stamps the real sender.
                    if (m != Msg.PlayerState && m != Msg.SceneChange && m != Msg.VarSet && m != Msg.Command && m != Msg.Face) return;
                    d[1] = id;
                    foreach (int p in peerIds.Keys)
                        if (p != peer) SendRaw(p, d, m != Msg.PlayerState);
                    Handle(m, id, r);
                }
                else
                {
                    Handle(m, d[1], r);
                }
            }
        }

        void HandleHello(int peer, BinaryReader r)
        {
            int version = r.ReadInt32();
            string name = r.ReadString();
            if (version != Protocol.Version)
            {
                SendRaw(peer, Build(Msg.Refused, 0, w => w.Write("Different Rental Co-op mod versions (host " + Protocol.Version + ", you " + version + ").")), true);
                return;
            }
            if (peerIds.ContainsKey(peer)) return;
            byte id = nextId++;
            var others = new List<RemotePlayer>(Players.Values);
            SendRaw(peer, Build(Msg.Welcome, 0, w =>
            {
                w.Write(id);
                w.Write(Plugin.LocalName());
                w.Write(others.Count);
                foreach (var o in others) { w.Write(o.Id); w.Write(o.Name); }
                World.WriteWelcome(w);
            }), true);
            Send(Msg.PlayerJoined, w => { w.Write(id); w.Write(name); });
            peerIds[peer] = id;
            AddPlayer(id, name);
        }

        void AddPlayer(byte id, string name)
        {
            Players[id] = new RemotePlayer { Id = id, Name = name };
            Plugin.Log("Player joined: " + name + " (#" + id + ")");
            Plugin.Toast(name + " joined");
        }

        void RemovePlayer(byte id)
        {
            RemotePlayer p;
            if (!Players.TryGetValue(id, out p)) return;
            Players.Remove(id);
            if (p.Avatar != null) p.Avatar.Destroy();
            Plugin.Log("Player left: " + p.Name + " (#" + id + ")");
            Plugin.Toast(p.Name + " left");
        }

        void Handle(Msg m, byte sender, BinaryReader r)
        {
            switch (m)
            {
                case Msg.Welcome:
                {
                    if (IsHost || Ready) return;
                    LocalId = r.ReadByte();
                    string hostName = r.ReadString();
                    AddPlayer(0, hostName);
                    int n = r.ReadInt32();
                    for (int i = 0; i < n; i++) { byte id = r.ReadByte(); AddPlayer(id, r.ReadString()); }
                    Ready = true;
                    World.ReadWelcome(r);
                    Plugin.Log("Joined as player #" + LocalId);
                    break;
                }
                case Msg.Refused:
                    if (!IsHost) Plugin.Disconnect(r.ReadString());
                    break;
                case Msg.PlayerJoined:
                {
                    if (IsHost) return;
                    byte id = r.ReadByte();
                    string name = r.ReadString();
                    if (id != LocalId) AddPlayer(id, name);
                    break;
                }
                case Msg.PlayerLeft:
                    if (!IsHost) RemovePlayer(r.ReadByte());
                    break;
                case Msg.PlayerState:
                {
                    RemotePlayer p;
                    if (!Players.TryGetValue(sender, out p)) return;
                    p.Scene = r.ReadInt32();
                    p.HasBody = r.ReadBoolean();
                    p.Visible = r.ReadBoolean();
                    p.Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    p.RotY = r.ReadSingle();
                    p.Speed = r.ReadSingle();
                    p.Reversed = r.ReadBoolean();
                    p.Fresh = true;
                    break;
                }
                case Msg.Face:
                {
                    RemotePlayer p;
                    if (!Players.TryGetValue(sender, out p)) return;
                    p.Face = r.ReadString();
                    if (p.Avatar != null) p.Avatar.ApplyFace(p.Face);
                    break;
                }
                case Msg.SceneChange:
                    World.OnRemoteScene(r.ReadString(), r.ReadBoolean());
                    break;
                case Msg.LoadState:
                    if (!IsHost && sender == 0)
                    {
                        Plugin.Toast("The host loaded a save");
                        SaveStates.LoadBytes(r.ReadBytes(r.ReadInt32()), true);
                    }
                    break;
                case Msg.VarSet:
                    World.OnRemoteVar(r);
                    break;
                case Msg.Command:
                    World.OnRemoteCommand(r.ReadString(), r.ReadString(), r.ReadString(), r.ReadSingle());
                    break;
                case Msg.BeastActivate:
                    if (!IsHost && sender == 0)
                        World.OnRemoteBeast(new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
                    break;
            }
        }

        public void Close()
        {
            foreach (var p in Players.Values)
                if (p.Avatar != null) p.Avatar.Destroy();
            Players.Clear();
            try { T.Close(); } catch (Exception ex) { Plugin.Log("Close: " + ex.Message); }
        }
    }
}
