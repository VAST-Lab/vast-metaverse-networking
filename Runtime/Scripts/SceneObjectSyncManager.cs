using System;
using System.Collections.Generic;
using System.Text;
using Unity.Netcode;
using UnityEngine;
using VastMetaverseTools.Networking;
using VastMetaverseTools.Player;

namespace VastMetaverseNetworking
{
    public struct SceneSyncEntryState : INetworkSerializable, IEquatable<SceneSyncEntryState>
    {
        public int Index;
        public ulong OwnerClientId;
        public Vector3 Position;
        public Quaternion Rotation;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref Index);
            serializer.SerializeValue(ref OwnerClientId);
            serializer.SerializeValue(ref Position);
            serializer.SerializeValue(ref Rotation);
        }

        public bool Equals(SceneSyncEntryState other) =>
            Index == other.Index &&
            OwnerClientId == other.OwnerClientId &&
            Position.Equals(other.Position) &&
            Rotation.Equals(other.Rotation);
    }

    [RequireComponent(typeof(NetworkObject))]
    public class SceneObjectSyncManager : NetworkBehaviour
    {
        public static SceneObjectSyncManager Instance { get; private set; }

        [SerializeField] private float _syncRate = 20f;

        private readonly List<NetworkSyncedObject> _sceneObjects = new List<NetworkSyncedObject>();
        private readonly Dictionary<NetworkSyncedObject, int> _objectToIndex = new Dictionary<NetworkSyncedObject, int>();
        private readonly List<SceneSyncEntryState> _syncedStates = new List<SceneSyncEntryState>();
        private readonly HashSet<ulong> _serverVoicePeers = new HashSet<ulong>();
        private readonly Dictionary<int, ulong> _serverLockedObjects = new Dictionary<int, ulong>();
        private float _nextSyncTime;

        public event Action<ulong> OnVoicePeerJoined;
        public event Action<ulong> OnVoicePeerLeft;
        public event Action<ulong, string, string> OnVoiceSignalReceived;

        private void Awake()
        {
            Instance = this;
        }

        public override void OnNetworkSpawn()
        {
            CollectSceneObjects();
            _syncedStates.Clear();
            _serverLockedObjects.Clear();

            ulong defaultOwnerId = NetworkManager.Singleton.LocalClientId;
            for (int i = 0; i < _sceneObjects.Count; i++)
            {
                NetworkSyncedObject obj = _sceneObjects[i];
                bool isAuthority = HasAuthority || IsServer;
                _syncedStates.Add(new SceneSyncEntryState
                {
                    Index = i,
                    OwnerClientId = isAuthority ? defaultOwnerId : ulong.MaxValue,
                    Position = obj.transform.position,
                    Rotation = obj.transform.rotation
                });
                obj.SetNetworkState(true, isAuthority);

                if (obj.IsLockedByLocal)
                {
                    if (IsServer) _serverLockedObjects[i] = defaultOwnerId;
                    else ClaimLockServerRpc(i);
                }
            }

            NetworkManager.Singleton.OnClientConnectedCallback += HandleClientConnected;
            NetworkManager.Singleton.OnClientDisconnectCallback += HandleClientDisconnected;
        }

        public override void OnNetworkDespawn()
        {
            if (NetworkManager.Singleton != null)
            {
                NetworkManager.Singleton.OnClientConnectedCallback -= HandleClientConnected;
                NetworkManager.Singleton.OnClientDisconnectCallback -= HandleClientDisconnected;
            }

            _serverVoicePeers.Clear();
            _serverLockedObjects.Clear();

            foreach (NetworkSyncedObject obj in _sceneObjects)
            {
                if (obj != null)
                {
                    obj.OnOwnershipRequested -= HandleOwnershipRequested;
                    obj.OnStateSyncRequested -= HandleStateSyncRequested;
                    obj.OnEventBroadcastRequested -= HandleEventBroadcastRequested;
                    obj.OnLockRequested -= HandleLockRequested;
                    obj.OnUnlockRequested -= HandleUnlockRequested;
                    if (obj.IsLocked && !obj.IsLockedByLocal)
                    {
                        obj.ApplyLockState(false, false);
                    }
                    obj.SetNetworkState(false, true);
                }
            }
        }

        private void HandleClientConnected(ulong clientId)
        {
            if (clientId == NetworkManager.Singleton.LocalClientId) return;

            ulong localId = NetworkManager.Singleton.LocalClientId;
            for (int i = 0; i < _syncedStates.Count; i++)
            {
                SceneSyncEntryState state = _syncedStates[i];
                if (state.OwnerClientId == localId && i < _sceneObjects.Count && _sceneObjects[i] != null)
                {
                    state.Position = _sceneObjects[i].transform.position;
                    state.Rotation = _sceneObjects[i].transform.rotation;
                    _syncedStates[i] = state;
                    SyncEntryStateRpc(state.Index, state.OwnerClientId, state.Position, state.Rotation);
                }
            }

            if (IsServer)
            {
                for (int i = 0; i < _sceneObjects.Count; i++)
                {
                    NetworkSyncedObject obj = _sceneObjects[i];
                    if (obj == null || obj.SyncedState.Count == 0) continue;

                    foreach (KeyValuePair<string, string> kvp in obj.SyncedState)
                    {
                        SyncObjectStateToClientRpc(i, kvp.Key, kvp.Value, RpcTarget.Single(clientId, RpcTargetUse.Temp));
                    }
                }

                foreach (KeyValuePair<int, ulong> kvp in _serverLockedObjects)
                {
                    SetLockStateToClientRpc(kvp.Key, true, kvp.Value, RpcTarget.Single(clientId, RpcTargetUse.Temp));
                }
            }
        }

        private void HandleClientDisconnected(ulong clientId)
        {
            if (!IsServer || !IsSpawned) return;

            for (int i = 0; i < _syncedStates.Count; i++)
            {
                if (_syncedStates[i].OwnerClientId == clientId)
                {
                    RequestOwnershipRpc(i, NetworkManager.ServerClientId);
                }
            }

            List<int> locksToRelease = null;
            foreach (KeyValuePair<int, ulong> kvp in _serverLockedObjects)
            {
                if (kvp.Value == clientId)
                {
                    if (locksToRelease == null) locksToRelease = new List<int>();
                    locksToRelease.Add(kvp.Key);
                }
            }
            if (locksToRelease != null)
            {
                for (int i = 0; i < locksToRelease.Count; i++)
                {
                    int index = locksToRelease[i];
                    _serverLockedObjects.Remove(index);
                    SetLockStateClientRpc(index, false, ulong.MaxValue);
                }
            }

            if (_serverVoicePeers.Remove(clientId))
            {
                VoicePeerLeftClientRpc(clientId);
            }
        }

        public void AnnounceVoiceReady()
        {
            if (!IsSpawned) return;
            VoicePeerReadyServerRpc();
        }

        public void AnnounceVoiceLeft()
        {
            if (!IsSpawned) return;
            VoicePeerLeftServerRpc();
        }

        public void SendVoiceSignal(ulong targetClientId, string signalType, string payload)
        {
            if (!IsSpawned) return;
            RelayVoiceSignalServerRpc(targetClientId, signalType ?? string.Empty, payload ?? string.Empty);
        }

        [Rpc(SendTo.Server)]
        private void VoicePeerReadyServerRpc(RpcParams rpcParams = default)
        {
            ulong senderId = rpcParams.Receive.SenderClientId;

            foreach (ulong existingPeerId in _serverVoicePeers)
            {
                if (existingPeerId != senderId)
                {
                    VoicePeerJoinedClientRpc(existingPeerId, RpcTarget.Single(senderId, RpcTargetUse.Temp));
                }
            }

            _serverVoicePeers.Add(senderId);
            VoicePeerJoinedAllClientRpc(senderId);
        }

        [Rpc(SendTo.Server)]
        private void VoicePeerLeftServerRpc(RpcParams rpcParams = default)
        {
            ulong senderId = rpcParams.Receive.SenderClientId;
            if (_serverVoicePeers.Remove(senderId))
            {
                VoicePeerLeftClientRpc(senderId);
            }
        }

        [Rpc(SendTo.Everyone)]
        private void VoicePeerJoinedAllClientRpc(ulong clientId)
        {
            OnVoicePeerJoined?.Invoke(clientId);
        }

        [Rpc(SendTo.SpecifiedInParams)]
        private void VoicePeerJoinedClientRpc(ulong clientId, RpcParams rpcParams = default)
        {
            OnVoicePeerJoined?.Invoke(clientId);
        }

        [Rpc(SendTo.Everyone)]
        private void VoicePeerLeftClientRpc(ulong clientId)
        {
            OnVoicePeerLeft?.Invoke(clientId);
        }

        [Rpc(SendTo.Server)]
        private void RelayVoiceSignalServerRpc(ulong targetClientId, string signalType, string payload, RpcParams rpcParams = default)
        {
            ulong senderId = rpcParams.Receive.SenderClientId;
            DeliverVoiceSignalClientRpc(senderId, signalType, payload, RpcTarget.Single(targetClientId, RpcTargetUse.Temp));
        }

        [Rpc(SendTo.SpecifiedInParams)]
        private void DeliverVoiceSignalClientRpc(ulong fromClientId, string signalType, string payload, RpcParams rpcParams = default)
        {
            OnVoiceSignalReceived?.Invoke(fromClientId, signalType, payload);
        }

        private void CollectSceneObjects()
        {
            _sceneObjects.Clear();
            _objectToIndex.Clear();
            NetworkSyncedObject[] allObjects = FindObjectsByType<NetworkSyncedObject>(FindObjectsInactive.Include);
            foreach (NetworkSyncedObject obj in allObjects)
            {
                if (obj.GetComponent<PlayerController>() != null) continue;
                if (obj.GetComponent<NetworkObject>() != null) continue;
                _sceneObjects.Add(obj);
            }
            _sceneObjects.Sort((a, b) => string.CompareOrdinal(GetHierarchyPath(a.transform), GetHierarchyPath(b.transform)));
            for (int i = 0; i < _sceneObjects.Count; i++)
            {
                _objectToIndex[_sceneObjects[i]] = i;
                _sceneObjects[i].OnOwnershipRequested -= HandleOwnershipRequested;
                _sceneObjects[i].OnOwnershipRequested += HandleOwnershipRequested;
                _sceneObjects[i].OnStateSyncRequested -= HandleStateSyncRequested;
                _sceneObjects[i].OnStateSyncRequested += HandleStateSyncRequested;
                _sceneObjects[i].OnEventBroadcastRequested -= HandleEventBroadcastRequested;
                _sceneObjects[i].OnEventBroadcastRequested += HandleEventBroadcastRequested;
                _sceneObjects[i].OnLockRequested -= HandleLockRequested;
                _sceneObjects[i].OnLockRequested += HandleLockRequested;
                _sceneObjects[i].OnUnlockRequested -= HandleUnlockRequested;
                _sceneObjects[i].OnUnlockRequested += HandleUnlockRequested;
            }
        }

        private static string GetHierarchyPath(Transform current)
        {
            StringBuilder sb = new StringBuilder(current.name);
            while (current.parent != null)
            {
                current = current.parent;
                sb.Insert(0, '/');
                sb.Insert(0, current.name);
            }
            return sb.ToString();
        }

        private void HandleOwnershipRequested(NetworkSyncedObject obj)
        {
            if (!IsSpawned || !_objectToIndex.TryGetValue(obj, out int index)) return;
            RequestOwnershipRpc(index, NetworkManager.Singleton.LocalClientId);
        }

        private void HandleStateSyncRequested(NetworkSyncedObject obj, string key, string value)
        {
            if (!IsSpawned || !_objectToIndex.TryGetValue(obj, out int index)) return;
            SyncObjectStateRpc(index, key, value);
        }

        private void HandleEventBroadcastRequested(NetworkSyncedObject obj, string eventName, string payload)
        {
            if (!IsSpawned || !_objectToIndex.TryGetValue(obj, out int index)) return;
            BroadcastObjectEventRpc(index, eventName, payload);
        }

        private void HandleLockRequested(NetworkSyncedObject obj)
        {
            if (!IsSpawned || !_objectToIndex.TryGetValue(obj, out int index)) return;
            ClaimLockServerRpc(index);
        }

        private void HandleUnlockRequested(NetworkSyncedObject obj)
        {
            if (!IsSpawned || !_objectToIndex.TryGetValue(obj, out int index)) return;
            ReleaseLockServerRpc(index);
        }

        [Rpc(SendTo.Server)]
        private void ClaimLockServerRpc(int index, RpcParams rpcParams = default)
        {
            if (index < 0 || index >= _sceneObjects.Count) return;
            ulong senderId = rpcParams.Receive.SenderClientId;

            if (_serverLockedObjects.TryGetValue(index, out ulong currentLocker) && currentLocker != senderId)
            {
                // Already locked by another player; inform the requester so they release any optimistic local state.
                SetLockStateToClientRpc(index, true, currentLocker, RpcTarget.Single(senderId, RpcTargetUse.Temp));
                return;
            }

            _serverLockedObjects[index] = senderId;
            SetLockStateClientRpc(index, true, senderId);
        }

        [Rpc(SendTo.Server)]
        private void ReleaseLockServerRpc(int index, RpcParams rpcParams = default)
        {
            if (index < 0 || index >= _sceneObjects.Count) return;
            ulong senderId = rpcParams.Receive.SenderClientId;

            if (_serverLockedObjects.TryGetValue(index, out ulong currentLocker) &&
                (currentLocker == senderId || senderId == NetworkManager.ServerClientId))
            {
                _serverLockedObjects.Remove(index);
                SetLockStateClientRpc(index, false, ulong.MaxValue);
            }
        }

        [Rpc(SendTo.Everyone)]
        private void SetLockStateClientRpc(int index, bool isLocked, ulong lockerClientId)
        {
            ApplyLockStateLocally(index, isLocked, lockerClientId);
        }

        [Rpc(SendTo.SpecifiedInParams)]
        private void SetLockStateToClientRpc(int index, bool isLocked, ulong lockerClientId, RpcParams rpcParams = default)
        {
            ApplyLockStateLocally(index, isLocked, lockerClientId);
        }

        private void ApplyLockStateLocally(int index, bool isLocked, ulong lockerClientId)
        {
            if (index < 0 || index >= _sceneObjects.Count || NetworkManager.Singleton == null) return;
            NetworkSyncedObject obj = _sceneObjects[index];
            if (obj == null) return;

            bool isLocal = isLocked && lockerClientId == NetworkManager.Singleton.LocalClientId;
            obj.ApplyLockState(isLocked, isLocal);
        }

        [Rpc(SendTo.Everyone)]
        private void SyncObjectStateRpc(int index, string key, string value)
        {
            if (index < 0 || index >= _sceneObjects.Count) return;
            NetworkSyncedObject obj = _sceneObjects[index];
            if (obj != null) obj.ApplySyncedState(key, value);
        }

        [Rpc(SendTo.SpecifiedInParams)]
        private void SyncObjectStateToClientRpc(int index, string key, string value, RpcParams rpcParams = default)
        {
            if (index < 0 || index >= _sceneObjects.Count) return;
            NetworkSyncedObject obj = _sceneObjects[index];
            if (obj != null) obj.ApplySyncedState(key, value);
        }

        [Rpc(SendTo.Everyone)]
        private void BroadcastObjectEventRpc(int index, string eventName, string payload)
        {
            if (index < 0 || index >= _sceneObjects.Count) return;
            NetworkSyncedObject obj = _sceneObjects[index];
            if (obj != null) obj.ApplyReceivedEvent(eventName, payload);
        }

        [Rpc(SendTo.Everyone)]
        private void RequestOwnershipRpc(int index, ulong requesterClientId)
        {
            if (index < 0 || index >= _syncedStates.Count || index >= _sceneObjects.Count) return;

            SceneSyncEntryState state = _syncedStates[index];
            state.OwnerClientId = requesterClientId;
            _syncedStates[index] = state;

            NetworkSyncedObject obj = _sceneObjects[index];
            if (obj != null) obj.SetNetworkState(true, requesterClientId == NetworkManager.Singleton.LocalClientId);
        }

        [Rpc(SendTo.Everyone)]
        private void SyncEntryStateRpc(int index, ulong ownerClientId, Vector3 position, Quaternion rotation)
        {
            if (index < 0 || index >= _syncedStates.Count || index >= _sceneObjects.Count) return;
            SceneSyncEntryState state = _syncedStates[index];
            state.OwnerClientId = ownerClientId;
            state.Position = position;
            state.Rotation = rotation;
            _syncedStates[index] = state;
            NetworkSyncedObject obj = _sceneObjects[index];

            if (obj != null)
            {
                bool isLocalOwner = ownerClientId == NetworkManager.Singleton.LocalClientId;
                obj.SetNetworkState(true, isLocalOwner);
                if (!isLocalOwner) obj.transform.SetPositionAndRotation(position, rotation);
            }
        }

        private void Update()
        {
            if (!IsSpawned || NetworkManager.Singleton == null) return;
            ulong localClientId = NetworkManager.Singleton.LocalClientId;

            if (Time.time >= _nextSyncTime)
            {
                _nextSyncTime = Time.time + (1f / _syncRate);
                for (int i = 0; i < _syncedStates.Count && i < _sceneObjects.Count; i++)
                {
                    NetworkSyncedObject obj = _sceneObjects[i];
                    if (obj == null || !obj.SyncTransform) continue;

                    SceneSyncEntryState state = _syncedStates[i];
                    if (state.OwnerClientId == localClientId)
                    {
                        if (Vector3.SqrMagnitude(obj.transform.position - state.Position) > 0.0001f ||
                            Quaternion.Angle(obj.transform.rotation, state.Rotation) > 0.1f)
                        {
                            state.Position = obj.transform.position;
                            state.Rotation = obj.transform.rotation;
                            _syncedStates[i] = state;
                            UpdateTransformServerRpc(i, state.Position, state.Rotation);
                        }
                    }
                }
            }
            for (int i = 0; i < _syncedStates.Count && i < _sceneObjects.Count; i++)
            {
                NetworkSyncedObject obj = _sceneObjects[i];
                if (obj == null || !obj.SyncTransform) continue;
                SceneSyncEntryState state = _syncedStates[i];
                if (state.OwnerClientId != localClientId && state.OwnerClientId != ulong.MaxValue)
                {
                    Vector3 pos = Vector3.Lerp(obj.transform.position, state.Position, Time.deltaTime * 15f);
                    Quaternion rot = Quaternion.Slerp(obj.transform.rotation, state.Rotation, Time.deltaTime * 15f);
                    obj.transform.SetPositionAndRotation(pos, rot);
                }
            }
        }

        [Rpc(SendTo.Server)]
        private void UpdateTransformServerRpc(int index, Vector3 position, Quaternion rotation)
        {
            UpdateTransformClientRpc(index, position, rotation);
        }

        [Rpc(SendTo.ClientsAndHost)]
        private void UpdateTransformClientRpc(int index, Vector3 position, Quaternion rotation)
        {
            if (index < 0 || index >= _syncedStates.Count) return;
            SceneSyncEntryState state = _syncedStates[index];
            if (state.OwnerClientId == NetworkManager.Singleton.LocalClientId) return;
            state.Position = position;
            state.Rotation = rotation;
            _syncedStates[index] = state;
        }
    }
}