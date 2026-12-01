using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Serialization;

public class SteamTransport : NetworkTransport
{
    public ulong hostId { get; set; }
    
    [SerializeField] private int MaxPacketQueueSize = 32;
    [SerializeField] private int MaxPayloadSize = 6144;
    private NetworkManager networkManager;
    private bool isServer = false;
    private bool isClient = false;

    private Dictionary<ulong, HSteamNetConnection> peerConnections = new();
    private Callback<SteamNetConnectionStatusChangedCallback_t> connectionStatusChanged;
    private HSteamListenSocket listenSocket = new HSteamListenSocket { m_HSteamListenSocket = 0 };

    // Used to map the very long steamIDs with NGO's single digit system
    private Dictionary<ulong, ulong> steamToNGO = new Dictionary<ulong, ulong>();
    private Dictionary<ulong, ulong> ngoToSteam = new Dictionary<ulong, ulong>();
    private ulong nextNGOId = 1; // RESERVE 0 FOR THE SERVER -- NGO WILL BREAK IF NOT
    private ulong localSteamId;
    
    private readonly Queue<(ulong steamPeerId, byte[] data, float receiveTime)> incomingMessages = new Queue<(ulong, byte[], float)>();
    private IntPtr[] messageBuffer = null;
    [FormerlySerializedAs("maxMessagesPerPoll")] [SerializeField] private int MaxMessagesPerPoll = 512;
    
    private enum SteamSendFlags
    {
        Unreliable = 0,
        UnreliableNoNagle = 1,
        Reliable = 8,
        ReliableNoNagle = 9
    }
    
    private enum MessageType : byte
    {
        Mapping = 1,
        Normal = 2
    }
    
    // Queue ALL connection changes -- not just connects and disconnects
    private Queue<SteamNetConnectionStatusChangedCallback_t> connectionChangeQueue = new Queue<SteamNetConnectionStatusChangedCallback_t>();
    public SteamNetworkingConfigValue_t[] options = new SteamNetworkingConfigValue_t[0];
    
    /* ------ MAPPING STRUCT ------ */

    public struct SteamIDMappingMessage : INetworkSerializable
    {
        public ulong[] SteamIds;
        public ulong[] NGOIds;
        
        public SteamIDMappingMessage(ulong[] steamIds, ulong[] ngoIds)
        {
            SteamIds = steamIds;
            NGOIds = ngoIds;
        }

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            if (SteamIds == null) SteamIds = Array.Empty<ulong>();
            if (NGOIds == null) NGOIds = Array.Empty<ulong>();
            
            int length = SteamIds.Length;
            serializer.SerializeValue(ref length);

            if (serializer.IsReader)
            {
                SteamIds = new ulong[length];
                NGOIds = new ulong[length];
            }
            
            for (int i = 0; i < length; i++)
                serializer.SerializeValue(ref SteamIds[i]);
            for (int i = 0; i < length; i++)
                serializer.SerializeValue(ref NGOIds[i]);
        }
    }
    
    /* ------ MAPPING FUNCTIONS ------ */
    
    private ulong MapSteamIDToNGO(ulong steamId)
    {
        if (steamId == localSteamId && isServer)
            return 0; // RESERVE 0 FOR SERVER

        if (steamToNGO.TryGetValue(steamId, out ulong ngo))
        {
            return ngo;
        }

        if (isServer)
        {
            ngo = nextNGOId++;
            steamToNGO[steamId] = ngo;
            ngoToSteam[ngo] = steamId;
            return ngo;
        }
        
        Debug.LogWarning("[SteamTransport] Unknown SteamID on client: " + steamId);
        return ulong.MaxValue;
    }

    private ulong MapNGOToSteam(ulong ngoId)
    {
        // MAKE SURE THIS STAYS RESERVES FOR SERVER
        if (ngoId == 0)
        {
            if (isClient)
                return hostId;
            return localSteamId;
        }
        
        if (ngoToSteam.TryGetValue(ngoId, out ulong steamId))
            return steamId;
        
        Debug.LogWarning($"NGO ID {ngoId} not found in mapping.");
        return ulong.MaxValue;
    }

    private void SendMappingToClient(ulong steamPeerId)
    {
        // Build payload
        using FastBufferWriter writer = new FastBufferWriter(MaxPayloadSize, Allocator.Temp);
        writer.WriteValueSafe((byte)MessageType.Mapping);
        
        // Isolate the ids from the dictionary
        ulong[] steamIds = new ulong[steamToNGO.Count];
        ulong[] ngoIds = new ulong[steamToNGO.Count];
        int index = 0;
        foreach (KeyValuePair<ulong, ulong> entry in steamToNGO)
        {
            steamIds[index] = entry.Key;
            ngoIds[index] = entry.Value;
            index++;
        }

        writer.WriteValueSafe(steamIds.Length);
        for (int i = 0; i < steamIds.Length; i++)
            writer.WriteValueSafe(steamIds[i]);
        for (int i = 0; i < ngoIds.Length; i++)
            writer.WriteValueSafe(ngoIds[i]);
        
        // send bytes through Steam
        byte[] data = writer.ToArray();

        if (peerConnections.TryGetValue(steamPeerId, out var connection))
        {
            GCHandle pinnedData = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr pointer = pinnedData.AddrOfPinnedObject();

                long messageNumber;
                EResult result = SteamNetworkingSockets.SendMessageToConnection(
                    connection,
                    pointer,
                    (uint)data.Length,
                    (int)SteamSendFlags.Reliable,
                    out messageNumber
                );
            }
            finally
            {
                pinnedData.Free();
            }
        }
        
        Debug.Log($"[SteamTransport] Sent mapping packet to {steamPeerId}");
    }

    private void HandleMapping(byte[] data)
    {
        // Check for empty data
        if (data == null || data.Length == 0)
        {
            Debug.LogWarning("[SteamTransport] Received empty mapping packet.");
            return;
        }
        
        // Read the first byte to determine message type
        using var reader = new FastBufferReader(data, Allocator.Temp);
        reader.ReadValueSafe(out byte type);
        
        // Exit early if not a mapping message
        if (type != (byte)MessageType.Mapping)
        {
            Debug.LogWarning($"[SteamTransport] Unexpected message type {type} in mapping handler.");
            return;
        }
        
        // Read the mapping data
        reader.ReadValueSafe(out int length);
        ulong[] steamIds = new ulong[length];
        ulong[] ngoIds = new ulong[length];
        for (int i = 0; i < length; i++)
            reader.ReadValueSafe(out steamIds[i]);
        for (int i = 0; i < length; i++)
            reader.ReadValueSafe(out ngoIds[i]);
        
        // Make sure dictionaries are empty before populating
        steamToNGO.Clear();
        ngoToSteam.Clear();
        // Populate the dictionaries
        for (int i = 0; i < length; i++)
        {
            steamToNGO[steamIds[i]] = ngoIds[i];
            ngoToSteam[ngoIds[i]] = steamIds[i];
        }
        
        Debug.Log($"[SteamTransport] Received mapping packet with {length} entries:");
        for (int i = 0; i < length; i++)
        {
            Debug.Log($"[SteamTransport] SteamID {steamIds[i]} => NGO ID {ngoIds[i]}");
        }
    }

    
    /* ------ NORMAL UNITY FUNCTIONS ------ */

    private void Awake()
    {
        connectionStatusChanged = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnConnectionStatusChanged);
    }
    
    /* ------ STEAM CALLBACK FUNCTIONS ------ */
    
    // Called when there's a change in the players connected
    private void OnConnectionStatusChanged(SteamNetConnectionStatusChangedCallback_t callback)
    {
        connectionChangeQueue.Enqueue(callback);
    }
    
    
    /* ------ HELPER FUNCTIONS ------ */
    
    // Helper function to check if the SteamManager script is initialized
    private bool CheckSteamInit()
    {
        if (!SteamManager.Initialized)
        {
            Debug.LogError("Steam is not initialized. Make sure an instance of SteamManager.cs is active and running.");
            return false;
        }
        
        return true;
    }

    private NetworkEvent ProcessConnectionChange(out ulong steamId, out float receiveTime)
    {
        steamId = 0;
        receiveTime = 0f;
        
        while (connectionChangeQueue.Count > 0)
        {
            SteamNetConnectionStatusChangedCallback_t callback = connectionChangeQueue.Dequeue();
            HSteamNetConnection connection = callback.m_hConn;
            ESteamNetworkingConnectionState state = callback.m_info.m_eState;

            // Checks the state of the connection -- just joined, disconnected, etc.
            SteamNetConnectionInfo_t info;
            SteamNetworkingSockets.GetConnectionInfo(connection, out info);
            // The player that is connecting -- this could be you if you're joining a game
            // Or another player joining on you
            ulong connectedPeerId = info.m_identityRemote.GetSteamID().m_SteamID;

            // If somebody connected to a session...
            switch (state)
            {
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                    // Tell Steam that you want to accept client connections when you start listening
                    if (isServer && listenSocket.m_HSteamListenSocket != 0)
                    {
                        EResult result = SteamNetworkingSockets.AcceptConnection(callback.m_hConn);
                    }
                    
                    break;
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                    // Check for duplicate connections
                    if (peerConnections.ContainsKey(connectedPeerId))
                    {
                        Debug.LogWarning($"[SteamTransport] Duplicate connect for {connectedPeerId}, closing old connection.");
                        SteamNetworkingSockets.CloseConnection(peerConnections[connectedPeerId], 0, "Duplicate connect", false);
                        peerConnections.Remove(connectedPeerId);
                    }
                    
                    peerConnections.Add(connectedPeerId, connection);
                    
                    if (isServer)
                    {
                        MapSteamIDToNGO(connectedPeerId);
                        // Force host to be reserved as 0
                        steamToNGO[localSteamId] = 0;
                        ngoToSteam[0] = localSteamId;
                        SendMappingToClient(connectedPeerId);
                    }
                        
                    steamId = connectedPeerId;  // Return raw SteamID here
                    receiveTime = Time.realtimeSinceStartup;
                        
                    return NetworkEvent.Connect;
                
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                    // If somebody disconnected from a session...
                    // Remove them from player list & add to queue of players trying to disconnect
                    if (peerConnections.Remove(connectedPeerId))
                    {
                        steamId = connectedPeerId;
                        receiveTime = Time.realtimeSinceStartup;
                        return NetworkEvent.Disconnect;
                    }

                    // Close outgoing connection
                    SteamNetworkingSockets.CloseConnection(connection, 0, null, false);
                    Debug.LogError(
                        $"Connection {connectedPeerId} closed or problem detected. Reason: {callback.m_info.m_eEndReason}, Description: {callback.m_info.m_szEndDebug}");
                    break;

            }
        }

        return NetworkEvent.Nothing;
    }
    
    /* ------ UNITY TRANSPORT FUNCTIONS ------ */
    
    public override void Initialize(NetworkManager networkManager)
    {
        if (!CheckSteamInit()) 
            return;
        
        // Register handler in network BEFORE any network activity can occur
        this.networkManager = networkManager ?? NetworkManager.Singleton;
        
        localSteamId = SteamUser.GetSteamID().m_SteamID;
    }
    
    public override void Send(ulong ngoClientId, ArraySegment<byte> payload, NetworkDelivery networkDelivery)
    {
        if (payload.Count > MaxPayloadSize)
        {
            Debug.LogError("[SteamTransport] Payload exceeds Unity Transport max size (64 KB)");
            return;
        }
        
        ulong steamId = MapNGOToSteam(ngoClientId);
        // Get the peer that you're trying to send data to
        if (!peerConnections.TryGetValue(steamId, out HSteamNetConnection connection))
            return;
        
        // convert Unity Network Delivery flags into best approximate Steam Send flags
        int sendFlags = 0;
        switch (networkDelivery)
        {
            case NetworkDelivery.Unreliable:
                sendFlags = (int)SteamSendFlags.Unreliable;
                break;
            case NetworkDelivery.Reliable: case NetworkDelivery.ReliableFragmentedSequenced:
                sendFlags = (int)SteamSendFlags.Reliable;
                break;
            case NetworkDelivery.ReliableSequenced:
                sendFlags = (int)SteamSendFlags.ReliableNoNagle;
                break;
            case NetworkDelivery.UnreliableSequenced:
                sendFlags = (int)SteamSendFlags.UnreliableNoNagle;
                break;
        }
        
        // safely handles any potential garbage from Unity when sending to Steam
        byte[] rawData = payload.Array;
        int offset = payload.Offset;
        int count = payload.Count;

        byte[] safeData;
        //Buffer.BlockCopy(rawData, offset, safeData, 0, count);
        // If the payload is the exact size of the array, no need for unnecessary copying
        if (payload.Offset == 0 && payload.Count == rawData.Length)
        {
            safeData = rawData;
        }
        else
        {
            safeData = new byte[count];
            Buffer.BlockCopy(rawData, offset, safeData, 0, count);
        }
        
        GCHandle pinnedData = GCHandle.Alloc(safeData, GCHandleType.Pinned);
        try
        {
            IntPtr pointer = pinnedData.AddrOfPinnedObject();

            long messageNumber;
            EResult result = SteamNetworkingSockets.SendMessageToConnection(
                connection,
                pointer,
                (uint)count,
                sendFlags,
                out messageNumber
            );
        }
        finally
        {
            pinnedData.Free();
        }
    }

    public override NetworkEvent PollEvent(out ulong ngoClientId, out ArraySegment<byte> payload, out float receiveTime)
    {
        // set default out values so this compiles
        ngoClientId = 0;
        payload = default;
        receiveTime = 0f;
        
        // First -- process any messages in the incoming queue
        if (incomingMessages.Count > 0)
        {
            var message = incomingMessages.Dequeue();
            ngoClientId = MapSteamIDToNGO(message.steamPeerId);
            payload = new ArraySegment<byte>(message.data);
            receiveTime = message.receiveTime;
            return NetworkEvent.Data;
        }
        
        // Then process connection changes
        ulong steamId;
        NetworkEvent connectionEvent = ProcessConnectionChange(out steamId, out receiveTime);
        if (connectionEvent != NetworkEvent.Nothing)
        {
            ngoClientId = MapSteamIDToNGO(steamId);
            payload = default;
            return connectionEvent;
        }
        
        // If nobody is connected, skip message processing
        if (peerConnections.Count == 0)
            return NetworkEvent.Nothing;
        
        // Reuse message buffer to avoid allocations
        if (messageBuffer == null || messageBuffer.Length != MaxPacketQueueSize)
            messageBuffer = new IntPtr[MaxPacketQueueSize];
        
        // Finally -- check incoming messages from EACH peer
        foreach (KeyValuePair<ulong, HSteamNetConnection> pair in peerConnections)
        {
            HSteamNetConnection connection = pair.Value;
            ulong steamPeerId = pair.Key;

            int messageCount =
                SteamNetworkingSockets.ReceiveMessagesOnConnection(connection, messageBuffer, MaxPacketQueueSize);

            if (messageCount <= 0)
                continue; // no messages found -- ignore peer

            for (int i = 0; i < messageCount; ++i)
            {
                IntPtr currPointer = messageBuffer[i];
                // No message -- skip
                if (currPointer == IntPtr.Zero)
                    continue;

                try
                {
                    SteamNetworkingMessage_t message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(currPointer);
                    int messageSize = message.m_cbSize;
                    byte[] data = new byte[messageSize];
                    Marshal.Copy(message.m_pData, data, 0, messageSize);

                    if (data.Length > 0 && data[0] == (byte)MessageType.Mapping)
                    {
                        HandleMapping(data);
                        continue; // Don't pass mapping messages to NGO
                    }

                    float currentTime = Time.realtimeSinceStartup;
                    if (incomingMessages.Count >= MaxMessagesPerPoll)
                    {
                        incomingMessages.Dequeue(); // Drop the oldest message to make room
                    }

                    incomingMessages.Enqueue((steamPeerId, data, currentTime));
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(currPointer); // VERY IMPORTANT TO AVOID MEMORY LEAK
                }
            }

            // After processing messages from this peer, check if we have any to return
            if (incomingMessages.Count > 0)
            {
                var message = incomingMessages.Dequeue();
                ngoClientId = MapSteamIDToNGO(message.steamPeerId);
                payload = new ArraySegment<byte>(message.data);
                receiveTime = message.receiveTime;
                return NetworkEvent.Data;
            }
        }

        return NetworkEvent.Nothing; // Tell NGO there's nothing left to process
    }

    public override bool StartClient()
    {
        if (!CheckSteamInit())
            return false;
        
        // Prevent duplicate connection attempts
        if (peerConnections.ContainsKey(hostId))
        {
            Debug.LogWarning("[SteamTransport] Client is already connected to host.");
            return false;
        }
        
        // Initialize the relay network 
        SteamNetworkingUtils.InitRelayNetworkAccess(); 
        isClient = true;
        
        // Steamworks describes identity as "An abstract way to represent the identity of a network host."
        // https://partner.steamgames.com/doc/api/steamnetworkingtypes
        SteamNetworkingIdentity identity = new SteamNetworkingIdentity();
        identity.SetSteamID(new CSteamID(hostId));
        SteamNetworkingConfigValue_t[] options = new SteamNetworkingConfigValue_t[0];
        HSteamNetConnection connection = SteamNetworkingSockets.ConnectP2P(ref identity, 0, options.Length, options);
        
        // Check if failed to connect
        if (connection == HSteamNetConnection.Invalid)
        {
            Debug.LogError("SteamTransport: Failed to connect to host.");
            return false;
        }
        
        return true;
    }

    public override bool StartServer()
    {
        if (!CheckSteamInit()) return false;
        
        // Initialize the relay network 
        SteamNetworkingUtils.InitRelayNetworkAccess(); 
        
        isServer = true;
        
        // Create a listen socket
        // This little bit of code is what prevents port-forwarding tomfoolery -- DO NOT DELETE
        // Passing a valid empty SteamNetworkingConfigValue_t array to avoid undefined behavior with Steamworks
        listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(0, options.Length, options);
        if (listenSocket.m_HSteamListenSocket == 0)
        {
            Debug.LogError("SteamTransport: Failed to create P2P listen socket.");
            return false;
        }        
        
        // ENSURE host mapping is correct
        steamToNGO[localSteamId] = 0;
        ngoToSteam[0] = localSteamId;
        
        return true;
    }

    public override void DisconnectRemoteClient(ulong ngoClientId)
    {
        ulong steamId = MapNGOToSteam(ngoClientId);
        if (peerConnections.TryGetValue(steamId, out HSteamNetConnection connection))
        {
            SteamNetworkingSockets.CloseConnection(connection, 0, null, false);
            peerConnections.Remove(steamId);
        }
    }

    public override void DisconnectLocalClient()
    {
        foreach (KeyValuePair<ulong, HSteamNetConnection> pair in peerConnections)
        {
            SteamNetworkingSockets.CloseConnection(pair.Value, 0, "SteamTransport: Disconnected", false);
        }
        peerConnections.Clear();
    }

    // Rtt stands for Round Trip Time
    public override ulong GetCurrentRtt(ulong ngoClientId)
    {
        ulong steamId = MapNGOToSteam(ngoClientId);
        if (peerConnections.TryGetValue(steamId, out HSteamNetConnection connection))
        {
            SteamNetConnectionRealTimeStatus_t status = new SteamNetConnectionRealTimeStatus_t();
            // `laneStatus` is required by API but unused by this transport
            SteamNetConnectionRealTimeLaneStatus_t laneStatus = new SteamNetConnectionRealTimeLaneStatus_t();

            EResult result = SteamNetworkingSockets.GetConnectionRealTimeStatus(
                connection,
                ref status,
                0,
                ref laneStatus
            );

            if (result == EResult.k_EResultOK)
                return (ulong)status.m_nPing;
        }

        return 0;
    }

    public override void Shutdown()
    {
        // Get rid of all peers
        foreach (KeyValuePair<ulong, HSteamNetConnection> pair in peerConnections)
        {
            HSteamNetConnection connection = pair.Value;
            SteamNetworkingSockets.CloseConnection(connection, 0, "SteamTransport: Shutting down", false);
        }
        peerConnections.Clear();
 
        // Clean up callbacks
        if (connectionStatusChanged != null)
            connectionStatusChanged.Dispose();
        connectionStatusChanged = null;
        
        // If listen socket is open -- close it
        if (listenSocket.m_HSteamListenSocket != 0)
        {
            SteamNetworkingSockets.CloseListenSocket(listenSocket);
            listenSocket = new HSteamListenSocket { m_HSteamListenSocket = 0 };
        }
        
        // Reset networking variables
        isServer = false;
        isClient = false;
        hostId = 0;
        
        networkManager = null;
    }

    public override ulong ServerClientId => 0; // NGO SERVER ID IS ALWAYS 0
}
