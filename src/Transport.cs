using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RentalCoop
{
    public enum NetEventType { Connected, Disconnected, Failed, Data }

    public struct NetEvent
    {
        public NetEventType Type;
        public int Peer;
        public byte[] Data;
        public string Text;
    }

    /// <summary>A star-topology link. Clients only ever talk to peer 0 (the host).</summary>
    public interface ITransport
    {
        void Poll(List<NetEvent> into);
        void Send(int peer, byte[] data, bool reliable);
        void Close();
        string Describe();
    }

    /// <summary>Direct TCP link, for LAN / port-forwarded / VPN play and for local testing.</summary>
    public class TcpTransport : ITransport
    {
        class Conn
        {
            public TcpClient Client;
            public NetworkStream Stream;
            public byte[] Buf = new byte[8192];
            public int Have;
        }

        readonly bool host;
        readonly int port;
        readonly string address;
        TcpListener listener;
        readonly Dictionary<int, Conn> conns = new Dictionary<int, Conn>();
        int nextPeer = 1;
        TcpClient pending;
        Task pendingTask;
        bool failed;
        readonly List<int> dead = new List<int>();

        public TcpTransport(int listenPort)
        {
            host = true;
            port = listenPort;
            listener = new TcpListener(IPAddress.Any, listenPort);
            listener.Start();
        }

        public TcpTransport(string hostAddress, int hostPort)
        {
            host = false;
            address = hostAddress;
            port = hostPort;
            pending = new TcpClient();
            pending.NoDelay = true;
            pendingTask = pending.ConnectAsync(hostAddress, hostPort);
        }

        public string Describe()
        {
            return host ? "Hosting on port " + port : "Direct connection to " + address + ":" + port;
        }

        public void Poll(List<NetEvent> into)
        {
            if (failed) return;
            if (host)
            {
                while (listener != null && listener.Pending())
                {
                    var c = listener.AcceptTcpClient();
                    c.NoDelay = true;
                    int id = nextPeer++;
                    conns[id] = new Conn { Client = c, Stream = c.GetStream() };
                    into.Add(new NetEvent { Type = NetEventType.Connected, Peer = id });
                }
            }
            else if (pendingTask != null && pendingTask.IsCompleted)
            {
                var t = pendingTask;
                pendingTask = null;
                if (t.IsFaulted || !pending.Connected)
                {
                    failed = true;
                    into.Add(new NetEvent { Type = NetEventType.Failed, Text = "Could not connect to " + address + ":" + port });
                    return;
                }
                conns[0] = new Conn { Client = pending, Stream = pending.GetStream() };
                into.Add(new NetEvent { Type = NetEventType.Connected, Peer = 0 });
            }

            dead.Clear();
            foreach (var kv in conns)
            {
                var c = kv.Value;
                try
                {
                    var sock = c.Client.Client;
                    if (sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0) { dead.Add(kv.Key); continue; }
                    while (c.Stream.DataAvailable)
                    {
                        if (c.Have == c.Buf.Length) Array.Resize(ref c.Buf, c.Buf.Length * 2);
                        int n = c.Stream.Read(c.Buf, c.Have, c.Buf.Length - c.Have);
                        if (n <= 0) { dead.Add(kv.Key); break; }
                        c.Have += n;
                    }
                    int off = 0;
                    while (c.Have - off >= 4)
                    {
                        int len = BitConverter.ToInt32(c.Buf, off);
                        if (len < 0 || len > 4 * 1024 * 1024) { dead.Add(kv.Key); break; }
                        if (c.Have - off - 4 < len) break;
                        var d = new byte[len];
                        Buffer.BlockCopy(c.Buf, off + 4, d, 0, len);
                        into.Add(new NetEvent { Type = NetEventType.Data, Peer = kv.Key, Data = d });
                        off += 4 + len;
                    }
                    if (off > 0)
                    {
                        Buffer.BlockCopy(c.Buf, off, c.Buf, 0, c.Have - off);
                        c.Have -= off;
                    }
                }
                catch (Exception)
                {
                    dead.Add(kv.Key);
                }
            }
            foreach (int id in dead) Drop(id, into);
        }

        void Drop(int id, List<NetEvent> into)
        {
            Conn c;
            if (!conns.TryGetValue(id, out c)) return;
            conns.Remove(id);
            try { c.Client.Close(); } catch (Exception) { }
            if (into != null) into.Add(new NetEvent { Type = NetEventType.Disconnected, Peer = id });
        }

        public void Send(int peer, byte[] data, bool reliable)
        {
            Conn c;
            if (!conns.TryGetValue(peer, out c)) return;
            try
            {
                c.Stream.Write(BitConverter.GetBytes(data.Length), 0, 4);
                c.Stream.Write(data, 0, data.Length);
            }
            catch (Exception)
            {
                // The next Poll notices the dead socket and reports the disconnect.
            }
        }

        public void Close()
        {
            foreach (var c in conns.Values) { try { c.Client.Close(); } catch (Exception) { } }
            conns.Clear();
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
            try { if (pending != null) pending.Close(); } catch (Exception) { }
        }
    }
}
