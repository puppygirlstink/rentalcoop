using System;
using System.Collections.Generic;
using Steamworks;

namespace RentalCoop
{
    /// <summary>Steam lobby + Steam peer-to-peer packets. No ports to open; friends join through Steam.</summary>
    public class SteamTransport : ITransport
    {
        const int Channel = 7;
        const uint LeftMask = 0x2 | 0x4 | 0x8 | 0x10; // left, disconnected, kicked, banned

        readonly bool host;
        CSteamID lobby;
        readonly Dictionary<ulong, int> peerOf = new Dictionary<ulong, int>();
        readonly Dictionary<int, CSteamID> idOf = new Dictionary<int, CSteamID>();
        readonly List<NetEvent> queued = new List<NetEvent>();
        int nextPeer = 1;
        byte[] buf = new byte[65536];
        string status;

        Callback<LobbyCreated_t> cbCreated;
        Callback<LobbyEnter_t> cbEnter;
        Callback<P2PSessionRequest_t> cbRequest;
        Callback<LobbyChatUpdate_t> cbChat;
        Callback<P2PSessionConnectFail_t> cbFail;

        public CSteamID Lobby { get { return lobby; } }
        public bool LobbyReady { get { return lobby.IsValid(); } }

        public SteamTransport(bool asHost, CSteamID lobbyToJoin)
        {
            host = asHost;
            cbCreated = Callback<LobbyCreated_t>.Create(OnCreated);
            cbEnter = Callback<LobbyEnter_t>.Create(OnEnter);
            cbRequest = Callback<P2PSessionRequest_t>.Create(OnRequest);
            cbChat = Callback<LobbyChatUpdate_t>.Create(OnChat);
            cbFail = Callback<P2PSessionConnectFail_t>.Create(OnFail);
            if (host)
            {
                status = "Creating Steam lobby...";
                SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 8);
            }
            else
            {
                status = "Joining Steam lobby...";
                SteamMatchmaking.JoinLobby(lobbyToJoin);
            }
        }

        public string Describe() { return status; }

        void OnCreated(LobbyCreated_t r)
        {
            if (!host) return;
            if (r.m_eResult != EResult.k_EResultOK)
            {
                queued.Add(new NetEvent { Type = NetEventType.Failed, Text = "Steam could not create a lobby (" + r.m_eResult + ")" });
                return;
            }
            lobby = new CSteamID(r.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(lobby, "rentalcoop", Protocol.Version.ToString());
            status = "Steam lobby open";
        }

        void OnEnter(LobbyEnter_t r)
        {
            if (host) return;
            if (r.m_EChatRoomEnterResponse != 1)
            {
                queued.Add(new NetEvent { Type = NetEventType.Failed, Text = "Could not enter the Steam lobby (code " + r.m_EChatRoomEnterResponse + ")" });
                return;
            }
            lobby = new CSteamID(r.m_ulSteamIDLobby);
            var owner = SteamMatchmaking.GetLobbyOwner(lobby);
            peerOf[owner.m_SteamID] = 0;
            idOf[0] = owner;
            status = "In Steam lobby";
            queued.Add(new NetEvent { Type = NetEventType.Connected, Peer = 0 });
        }

        bool InLobby(CSteamID user)
        {
            if (!lobby.IsValid()) return false;
            int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == user) return true;
            return false;
        }

        void OnRequest(P2PSessionRequest_t r)
        {
            if (InLobby(r.m_steamIDRemote)) SteamNetworking.AcceptP2PSessionWithUser(r.m_steamIDRemote);
        }

        void OnChat(LobbyChatUpdate_t r)
        {
            if (r.m_ulSteamIDLobby != lobby.m_SteamID) return;
            if ((r.m_rgfChatMemberStateChange & LeftMask) == 0) return;
            DropUser(r.m_ulSteamIDUserChanged);
        }

        void OnFail(P2PSessionConnectFail_t r)
        {
            DropUser(r.m_steamIDRemote.m_SteamID);
        }

        void DropUser(ulong user)
        {
            int peer;
            if (!peerOf.TryGetValue(user, out peer)) return;
            peerOf.Remove(user);
            idOf.Remove(peer);
            SteamNetworking.CloseP2PSessionWithUser(new CSteamID(user));
            queued.Add(new NetEvent { Type = NetEventType.Disconnected, Peer = peer });
        }

        public void Poll(List<NetEvent> into)
        {
            if (queued.Count > 0)
            {
                into.AddRange(queued);
                queued.Clear();
            }
            uint size;
            while (SteamNetworking.IsP2PPacketAvailable(out size, Channel))
            {
                if (size > buf.Length) buf = new byte[size];
                uint read;
                CSteamID remote;
                if (!SteamNetworking.ReadP2PPacket(buf, size, out read, out remote, Channel)) break;
                int peer;
                if (!peerOf.TryGetValue(remote.m_SteamID, out peer))
                {
                    if (!host || !InLobby(remote)) continue;
                    peer = nextPeer++;
                    peerOf[remote.m_SteamID] = peer;
                    idOf[peer] = remote;
                    into.Add(new NetEvent { Type = NetEventType.Connected, Peer = peer });
                }
                var d = new byte[read];
                Buffer.BlockCopy(buf, 0, d, 0, (int)read);
                into.Add(new NetEvent { Type = NetEventType.Data, Peer = peer, Data = d });
            }
        }

        public void Send(int peer, byte[] data, bool reliable)
        {
            CSteamID id;
            if (!idOf.TryGetValue(peer, out id)) return;
            SteamNetworking.SendP2PPacket(id, data, (uint)data.Length,
                reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliableNoDelay, Channel);
        }

        public void Close()
        {
            foreach (var id in idOf.Values) SteamNetworking.CloseP2PSessionWithUser(id);
            idOf.Clear();
            peerOf.Clear();
            if (lobby.IsValid()) SteamMatchmaking.LeaveLobby(lobby);
            lobby = CSteamID.Nil;
            if (cbCreated != null) cbCreated.Dispose();
            if (cbEnter != null) cbEnter.Dispose();
            if (cbRequest != null) cbRequest.Dispose();
            if (cbChat != null) cbChat.Dispose();
            if (cbFail != null) cbFail.Dispose();
        }
    }
}
