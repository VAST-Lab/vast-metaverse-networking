using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Networking.Transport.Relay;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using VastMetaverseTools.Managers;
using VastMetaverseTools.Player;
using VastMetaverseTools.UI;

namespace VastMetaverseNetworking
{
    public class SceneNetworkManager : MonoBehaviour
    {
        public static SceneNetworkManager Instance { get; private set; }

        [SerializeField] private bool _startNetworked = false;
        [SerializeField] private string _sessionName = "GlobalLobby";
        [SerializeField] private int _maxPlayers = 16;

        [Header("Password Protected Lobby")]
        [SerializeField] private bool _requireLobbyPassword;
        [SerializeField] private string _lobbyPassword;

        [Header("References")]
        [SerializeField] private GameObject _joinButton;
        [SerializeField] private CanvasGroup _lobbyPasswordPanel;
        [SerializeField] private TMP_InputField _lobbyNameInput;
        [SerializeField] private TMP_InputField _lobbyPasswordInput;
        [SerializeField] private TMP_Text _lobbyPasswordErrorText;

        [Header("Prefabs")]
        [SerializeField] private NetworkObject _networkedPlayerPrefab;
        [SerializeField] private SceneObjectSyncManager _sceneSyncManagerPrefab;
        [SerializeField] private MetaverseVoiceManager _voiceManager;

        private string _lobbyId;
        private float _heartbeatTimer;
        private bool _isConnecting;
        private bool _isDisconnecting;
        private bool _servicesInitialized;
        private Vector3 _pendingSpawnPos;
        private Quaternion _pendingSpawnRot;
        private bool _hasPendingTransform;
        private GameObject _muteButton;
        private TMP_Text _muteLabel;

        public bool IsConnected => !string.IsNullOrEmpty(_lobbyId) && NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            EnsureNetworkManagerExists();
            if (_startNetworked) MetaverseManager.DeferInitialPlayerSpawn = true;
        }

        private async void Start()
        {
            if (_joinButton != null) _joinButton.SetActive(!_startNetworked);
            if (_lobbyPasswordPanel != null) UIHelper.SetCanvasGroupActive(_lobbyPasswordPanel, false);
            if (_startNetworked)
            {
                await JoinOrCreateLobbyAsync();
            }
        }

        private void Update()
        {
            bool showMute = IsConnected && _voiceManager != null && _voiceManager.IsInVoice;
            if (_muteButton != null && _muteButton.activeSelf != showMute) _muteButton.SetActive(showMute);

            if (string.IsNullOrEmpty(_lobbyId) || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;

            _heartbeatTimer += Time.deltaTime;
            if (_heartbeatTimer >= 15f)
            {
                _heartbeatTimer = 0f;
                _ = LobbyService.Instance.SendHeartbeatPingAsync(_lobbyId);
            }
        }

        private void EnsureNetworkManagerExists()
        {
            if (NetworkManager.Singleton != null)
            {
                if (!NetworkManager.Singleton.TryGetComponent(out UnityTransport existingTransport))
                {
                    existingTransport = NetworkManager.Singleton.gameObject.AddComponent<UnityTransport>();
                }
                if (NetworkManager.Singleton.NetworkConfig == null)
                {
                    NetworkManager.Singleton.NetworkConfig = new NetworkConfig();
                }
                NetworkManager.Singleton.NetworkConfig.NetworkTransport = existingTransport;
                RegisterNetworkPrefabs(NetworkManager.Singleton);
                return;
            }

            GameObject netManagerObj = new GameObject("NetworkManager");
            netManagerObj.SetActive(false);
            DontDestroyOnLoad(netManagerObj);

            UnityTransport transport = netManagerObj.AddComponent<UnityTransport>();
            NetworkManager netManager = netManagerObj.AddComponent<NetworkManager>();
            netManager.NetworkConfig = new NetworkConfig
            {
                NetworkTransport = transport,
                PlayerPrefab = _networkedPlayerPrefab != null ? _networkedPlayerPrefab.gameObject : null,
                EnableSceneManagement = false
            };

            RegisterNetworkPrefabs(netManager);
            netManagerObj.SetActive(true);

            if (NetworkManager.Singleton == null) netManager.SetSingleton();
        }

        private void RegisterNetworkPrefabs(NetworkManager netManager)
        {
            if (netManager == null || netManager.NetworkConfig == null || netManager.IsListening) return;

            if (_networkedPlayerPrefab != null)
            {
                netManager.NetworkConfig.PlayerPrefab = _networkedPlayerPrefab.gameObject;
                TryAddPrefabToConfig(netManager, _networkedPlayerPrefab.gameObject);
            }

            if (_sceneSyncManagerPrefab != null)
            {
                TryAddPrefabToConfig(netManager, _sceneSyncManagerPrefab.gameObject);
            }
        }

        private static void TryAddPrefabToConfig(NetworkManager netManager, GameObject prefab)
        {
            if (prefab == null || netManager.NetworkConfig.Prefabs == null) return;
            if (!netManager.NetworkConfig.Prefabs.Contains(prefab))
            {
                netManager.NetworkConfig.Prefabs.Add(new NetworkPrefab { Prefab = prefab });
            }
        }

        public void OpenJoinLobbyPanel()
        {
            if (_isConnecting || IsConnected) return;
            if (_joinButton != null) _joinButton.SetActive(false);
            if (_lobbyPasswordErrorText != null) _lobbyPasswordErrorText.text = "";
            if (_lobbyNameInput != null && string.IsNullOrWhiteSpace(_lobbyNameInput.text))
            {
                string savedName = PlayerPrefs.GetString(PlayerSpeakingIndicator.PlayerNamePrefKey, string.Empty);
                if (!string.IsNullOrWhiteSpace(savedName) && !savedName.StartsWith("Guest "))
                {
                    _lobbyNameInput.text = savedName;
                }
            }
            if (_lobbyPasswordInput != null)
            {
                _lobbyPasswordInput.text = "";
                _lobbyPasswordInput.gameObject.SetActive(_requireLobbyPassword);
            }
            UIHelper.SetCanvasGroupActive(_lobbyPasswordPanel, true);
            MetaverseManager.DisableLocalInput();
        }

        public void LobbyPanelCancel()
        {
            MetaverseManager.EnableLocalInput();
            if (_lobbyPasswordPanel != null) UIHelper.SetCanvasGroupActive(_lobbyPasswordPanel, false);
            if (_joinButton != null) _joinButton.SetActive(true);
        }

        public async void LobbyPanelJoin()
        {
            if (_lobbyNameInput != null && string.IsNullOrWhiteSpace(_lobbyNameInput.text))
            {
                if (_lobbyPasswordErrorText != null) _lobbyPasswordErrorText.text = "Please enter your name.";
                return;
            }
            if (_requireLobbyPassword)
            {
                bool correct = string.Equals(_lobbyPassword, _lobbyPasswordInput.text, StringComparison.InvariantCultureIgnoreCase);
                if (!correct)
                {
                    if (_lobbyPasswordErrorText != null) _lobbyPasswordErrorText.text = "Incorrect password. Please try again.";
                    return;
                }
            }
            if (_lobbyNameInput != null)
            {
                PlayerSpeakingIndicator.SetLocalPlayerName(_lobbyNameInput.text);
            }
            MetaverseManager.EnableLocalInput();
            if (_lobbyPasswordPanel != null) UIHelper.SetCanvasGroupActive(_lobbyPasswordPanel, false);
            await JoinOrCreateLobbyAsync();
        }

        public async Task JoinOrCreateLobbyAsync()
        {
            if (_isConnecting || IsConnected) return;
            _isConnecting = true;
            if (_joinButton != null) _joinButton.SetActive(false);

            try
            {
                EnsureNetworkManagerExists();

                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
                {
                    NetworkManager.Singleton.Shutdown();
                    while (NetworkManager.Singleton.ShutdownInProgress)
                    {
                        await Task.Yield();
                    }
                }

                RegisterNetworkPrefabs(NetworkManager.Singleton);
                await InitializeServicesAndAuthAsync();
                CacheLocalPlayerSpawnTransform();

                NetworkManager.Singleton.OnServerStarted -= HandleServerStarted;
                NetworkManager.Singleton.OnServerStarted += HandleServerStarted;
                NetworkManager.Singleton.OnClientDisconnectCallback -= HandleClientDisconnected;
                NetworkManager.Singleton.OnClientDisconnectCallback += HandleClientDisconnected;
                NetworkManager.Singleton.OnClientStopped -= HandleClientOrServerStopped;
                NetworkManager.Singleton.OnClientStopped += HandleClientOrServerStopped;
                NetworkManager.Singleton.OnServerStopped -= HandleClientOrServerStopped;
                NetworkManager.Singleton.OnServerStopped += HandleClientOrServerStopped;

                string baseRoomKey = SanitizeSessionKey($"{_sessionName}_{SceneManager.GetActiveScene().name}");
                await ExecuteMatchmakingAsync(baseRoomKey);

                // One voice channel per lobby, so players in different lobbies of the same scene can't hear each other.
                await GetOrCreateVoiceManager().InitializeAndJoinVoiceAsync($"{baseRoomKey}_{_lobbyId}");
                CreateMuteButton();
            }
            catch (Exception e)
            {
                Debug.LogError($"[SceneNetworkManager] Failed to join lobby: {e}");
                await DisconnectAsync();
                if (_joinButton != null) _joinButton.SetActive(true);
                MetaverseManager.SpawnSingleplayerIfNull();
            }
            finally
            {
                _isConnecting = false;
            }
        }

        // The Voice Manager field can point at the prefab file, which never runs Update (so voice
        // positions were never sent). Make a live copy in the scene before using it.
        private MetaverseVoiceManager GetOrCreateVoiceManager()
        {
            if (_voiceManager != null && !_voiceManager.gameObject.scene.IsValid())
            {
                _voiceManager = Instantiate(_voiceManager);
            }
            if (_voiceManager == null) _voiceManager = FindAnyObjectByType<MetaverseVoiceManager>();
            if (_voiceManager == null) _voiceManager = gameObject.AddComponent<VivoxVoiceManager>();
            return _voiceManager;
        }

        // A copy of the Join button, in the same spot and style. The Join button is hidden while
        // you're connected, and the mute button only shows while you're in voice chat.
        private void CreateMuteButton()
        {
            if (_muteButton != null || _joinButton == null || _voiceManager == null) return;

            _muteButton = Instantiate(_joinButton, _joinButton.transform.parent);
            _muteButton.name = "MuteButton";
            _muteButton.transform.SetSiblingIndex(_joinButton.transform.GetSiblingIndex() + 1);

            Button button = _muteButton.GetComponentInChildren<Button>(true);
            if (button != null)
            {
                // Turn off the copied "join lobby" click from the Inspector, then hook up mute.
                for (int i = 0; i < button.onClick.GetPersistentEventCount(); i++)
                {
                    button.onClick.SetPersistentListenerState(i, UnityEventCallState.Off);
                }
                button.onClick.RemoveAllListeners();
                button.onClick.AddListener(_voiceManager.ToggleMute);
            }

            _muteLabel = _muteButton.GetComponentInChildren<TMP_Text>(true);
            _voiceManager.OnMuteChanged -= UpdateMuteLabel;
            _voiceManager.OnMuteChanged += UpdateMuteLabel;
            UpdateMuteLabel(_voiceManager.IsMuted);
            _muteButton.SetActive(_voiceManager.IsInVoice);
        }

        private void UpdateMuteLabel(bool muted)
        {
            if (_muteLabel != null) _muteLabel.text = muted ? "Unmute Mic (M)" : "Mute Mic (M)";
        }

        private async Task LeaveVoiceAsync()
        {
            if (_voiceManager != null && _voiceManager.gameObject.scene.IsValid())
            {
                await _voiceManager.LeaveVoiceAsync();
            }
        }

        private async Task InitializeServicesAndAuthAsync()
        {
            if (UnityServices.State == ServicesInitializationState.Uninitialized)
            {
                InitializationOptions options = new InitializationOptions();
                options.SetProfile(GetUniqueProfileName());
                await UnityServices.InitializeAsync(options);
            }
            while (UnityServices.State == ServicesInitializationState.Initializing)
            {
                await Task.Yield();
            }
            if (!AuthenticationService.Instance.IsSignedIn)
            {
                await AuthenticationService.Instance.SignInAnonymouslyAsync();
            }
            _servicesInitialized = true;
        }

        private string GetUniqueProfileName()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // On WebGL, PlayerPrefs is shared across browser tabs on the same origin.
            // Use a per-session random profile so multiple tabs don't collide on the same Auth PlayerId.
            return $"Web_{Guid.NewGuid():N}".Substring(0, 20);
#else
            const string prefKey = "VastMetaverse_AuthProfile";
            string savedProfile = PlayerPrefs.GetString(prefKey, "");
            if (string.IsNullOrEmpty(savedProfile))
            {
                savedProfile = $"Player_{Guid.NewGuid():N}".Substring(0, 20);
                PlayerPrefs.SetString(prefKey, savedProfile);
                PlayerPrefs.Save();
            }
#if UNITY_EDITOR
            return $"{savedProfile}_Editor";
#else
            return savedProfile;
#endif
#endif
        }

        private async Task ExecuteMatchmakingAsync(string roomKey)
        {
            QueryLobbiesOptions queryOptions = new QueryLobbiesOptions
            {
                Filters = new List<QueryFilter>
                {
                    new QueryFilter(QueryFilter.FieldOptions.AvailableSlots, "0", QueryFilter.OpOptions.GT),
                    new QueryFilter(QueryFilter.FieldOptions.S1, roomKey, QueryFilter.OpOptions.EQ)
                }
            };

            QueryResponse queryResponse = await LobbyService.Instance.QueryLobbiesAsync(queryOptions);
            foreach (Lobby lobby in queryResponse.Results)
            {
                if (lobby.Players != null && lobby.Players.Count > 0)
                {
                    try
                    {
                        await JoinMatchAsync(lobby);
                        return;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[SceneNetworkManager] Failed to join lobby {lobby.Id} ({e.Message}). Trying next...");
                    }
                }
            }

            await HostMatchAsync(roomKey);
        }

        private async Task HostMatchAsync(string roomKey)
        {
            Allocation allocation = await RelayService.Instance.CreateAllocationAsync(Mathf.Max(1, _maxPlayers - 1));
            string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

            CreateLobbyOptions lobbyOptions = new CreateLobbyOptions
            {
                IsPrivate = false,
                Data = new Dictionary<string, DataObject>
                {
                    { "JoinCode", new DataObject(DataObject.VisibilityOptions.Member, joinCode) },
                    { "RoomKey", new DataObject(DataObject.VisibilityOptions.Public, roomKey, DataObject.IndexOptions.S1) }
                }
            };

            Lobby lobby = await LobbyService.Instance.CreateLobbyAsync(roomKey, _maxPlayers, lobbyOptions);
            _lobbyId = lobby.Id;
            _heartbeatTimer = 0f;

            UnityTransport transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
#if UNITY_WEBGL && !UNITY_EDITOR
			transport.UseWebSockets = true;
			transport.SetRelayServerData(allocation.ToRelayServerData("wss"));
#else
            transport.UseWebSockets = false;
            //var relayServerData = allocation.ToRelayServerData(connectionType: "dtls");
            RelayServerData relayServerData = new RelayServerData(
                allocation.RelayServer.IpV4,
                (ushort)allocation.RelayServer.Port,
                allocation.AllocationIdBytes,
                allocation.ConnectionData,
                allocation.ConnectionData,
                allocation.Key,
                false // set to true if using explicit DTLS/TLS secure endpoints
            );
            transport.SetRelayServerData(relayServerData);
#endif
            NetworkManager.Singleton.NetworkConfig.NetworkTransport = transport;

            if (!NetworkManager.Singleton.StartHost())
            {
                throw new Exception("NetworkManager.StartHost() failed.");
            }
        }

        private async Task JoinMatchAsync(Lobby lobby)
        {
            Lobby joinedLobby = await LobbyService.Instance.JoinLobbyByIdAsync(lobby.Id);
            _lobbyId = joinedLobby.Id;

            if (joinedLobby.Data == null || !joinedLobby.Data.TryGetValue("JoinCode", out DataObject joinCodeObj) || string.IsNullOrEmpty(joinCodeObj.Value))
            {
                await LeaveLobbySilentlyAsync();
                throw new Exception("Lobby is missing a valid Relay JoinCode.");
            }

            JoinAllocation joinAllocation;
            try
            {
                joinAllocation = await RelayService.Instance.JoinAllocationAsync(joinCodeObj.Value);
            }
            catch
            {
                await LeaveLobbySilentlyAsync();
                throw;
            }

            UnityTransport transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
#if UNITY_WEBGL && !UNITY_EDITOR
			transport.UseWebSockets = true;
			transport.SetRelayServerData(joinAllocation.ToRelayServerData("wss"));
#else
            transport.UseWebSockets = false;
            transport.SetRelayServerData(joinAllocation.ToRelayServerData("dtls"));
#endif
            NetworkManager.Singleton.NetworkConfig.NetworkTransport = transport;

            if (!NetworkManager.Singleton.StartClient())
            {
                await LeaveLobbySilentlyAsync();
                throw new Exception("NetworkManager.StartClient() failed.");
            }

            // Wait for the client handshake to succeed so stale/ghost lobbies fail fast and fall through to hosting.
            float connectDeadline = Time.realtimeSinceStartup + 8f;
            while (NetworkManager.Singleton != null &&
                   NetworkManager.Singleton.IsClient &&
                   !NetworkManager.Singleton.IsConnectedClient &&
                   Time.realtimeSinceStartup < connectDeadline)
            {
                await Task.Yield();
            }

            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsConnectedClient)
            {
                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
                {
                    NetworkManager.Singleton.Shutdown();
                    while (NetworkManager.Singleton != null && NetworkManager.Singleton.ShutdownInProgress)
                    {
                        await Task.Yield();
                    }
                }
                await LeaveLobbySilentlyAsync();
                throw new Exception("Timed out connecting to lobby host.");
            }
        }

        private static string SanitizeSessionKey(string rawKey)
        {
            char[] arr = rawKey.ToCharArray();
            for (int i = 0; i < arr.Length; i++)
            {
                if (!char.IsLetterOrDigit(arr[i]) && arr[i] != '_' && arr[i] != '-')
                {
                    arr[i] = '_';
                }
            }
            return new string(arr);
        }

        private void CacheLocalPlayerSpawnTransform()
        {
            if (MetaverseManager.LocalPlayer != null)
            {
                _pendingSpawnPos = GetSafeGroundPosition(MetaverseManager.LocalPlayer.transform.position);
                _pendingSpawnRot = MetaverseManager.LocalPlayer.transform.rotation;
                _hasPendingTransform = true;
            }
            else if (MetaverseManager.Instance != null)
            {
                MetaverseManager.Instance.GetSpawnTransform(out Vector3 rawPos, out _pendingSpawnRot);
                _pendingSpawnPos = GetSafeGroundPosition(rawPos);
                _hasPendingTransform = true;
            }
        }

        private Vector3 GetSafeGroundPosition(Vector3 targetPos)
        {
            Vector3 rayStart = targetPos + Vector3.up * 1.5f;
            if (Physics.Raycast(rayStart, Vector3.down, out RaycastHit hit, 5f, ~0, QueryTriggerInteraction.Ignore))
            {
                return hit.point + Vector3.up * 0.08f;
            }
            return targetPos + Vector3.up * 0.08f;
        }

        private void HandleServerStarted()
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
            if (_sceneSyncManagerPrefab != null && SceneObjectSyncManager.Instance == null)
            {
                SceneObjectSyncManager syncMgr = Instantiate(_sceneSyncManagerPrefab);
                syncMgr.NetworkObject.Spawn();
            }
        }

        private void HandleClientDisconnected(ulong clientId)
        {
            if (_isConnecting || _isDisconnecting) return;
            if (NetworkManager.Singleton != null && clientId == NetworkManager.Singleton.LocalClientId)
            {
                _ = ReturnToSingleplayerAsync();
            }
        }

        private void HandleClientOrServerStopped(bool wasHost)
        {
            if (_isConnecting || _isDisconnecting) return;
            _ = ReturnToSingleplayerAsync();
        }

        private async Task ReturnToSingleplayerAsync()
        {
            if (_isDisconnecting) return;
            _isDisconnecting = true;

            try
            {
                bool hasLastPos = false;
                Vector3 lastPos = Vector3.zero;
                Quaternion lastRot = Quaternion.identity;

                if (MetaverseManager.LocalPlayer != null)
                {
                    lastPos = GetSafeGroundPosition(MetaverseManager.LocalPlayer.transform.position);
                    lastRot = MetaverseManager.LocalPlayer.transform.rotation;
                    hasLastPos = true;
                }

                if (UIManager.Instance != null)
                {
                    UIManager.Instance.SetOverridePrompts(null, null);
                }

                await DisconnectAsync();

                // Wait for NetworkManager shutdown and end-of-frame Destroy() of the networked player
                // so LocalPlayer is actually null before spawning singleplayer.
                while (NetworkManager.Singleton != null && NetworkManager.Singleton.ShutdownInProgress)
                {
                    await Task.Yield();
                }
                await Task.Yield();

                if (MetaverseManager.LocalPlayer == null)
                {
                    if (hasLastPos) MetaverseManager.SpawnSingleplayerAt(lastPos, lastRot);
                    else MetaverseManager.SpawnSingleplayerIfNull();
                }
            }
            finally
            {
                _isDisconnecting = false;
            }
        }

        public void ConfigureSpawnedLocalPlayer(PlayerController netPlayerController)
        {
            if (MetaverseManager.LocalPlayer != null && MetaverseManager.LocalPlayer != netPlayerController)
            {
                if (!_hasPendingTransform)
                {
                    _pendingSpawnPos = GetSafeGroundPosition(MetaverseManager.LocalPlayer.transform.position);
                    _pendingSpawnRot = MetaverseManager.LocalPlayer.transform.rotation;
                    _hasPendingTransform = true;
                }
                Collider[] oldCols = MetaverseManager.LocalPlayer.GetComponentsInChildren<Collider>(true);
                foreach (Collider col in oldCols)
                {
                    col.enabled = false;
                }
            }
            if (_hasPendingTransform)
            {
                netPlayerController.TeleportTo(_pendingSpawnPos, _pendingSpawnRot);
                _hasPendingTransform = false;
            }
            if (MetaverseManager.Instance != null)
            {
                MetaverseManager.Instance.RegisterLocalPlayer(netPlayerController);
            }
        }

        private async Task LeaveLobbySilentlyAsync()
        {
            if (!string.IsNullOrEmpty(_lobbyId) && _servicesInitialized && AuthenticationService.Instance.IsSignedIn)
            {
                string idToLeave = _lobbyId;
                _lobbyId = null;
                try
                {
                    await LobbyService.Instance.RemovePlayerAsync(idToLeave, AuthenticationService.Instance.PlayerId);
                }
                catch { }
            }
        }

        private async Task DisconnectAsync()
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
            {
                NetworkManager.Singleton.Shutdown();
            }
            if (_muteButton != null) _muteButton.SetActive(false);
            await LeaveVoiceAsync();
            await LeaveLobbySilentlyAsync();
            _lobbyId = null;
            if (_joinButton != null) _joinButton.SetActive(true);
        }

        private void OnApplicationQuit()
        {
            if (_servicesInitialized)
            {
                _ = DisconnectAsync();
            }
        }

        private async void OnDestroy()
        {
            if (_voiceManager != null) _voiceManager.OnMuteChanged -= UpdateMuteLabel;
            if (NetworkManager.Singleton != null)
            {
                NetworkManager.Singleton.OnServerStarted -= HandleServerStarted;
                NetworkManager.Singleton.OnServerStopped -= HandleClientOrServerStopped;
                NetworkManager.Singleton.OnClientDisconnectCallback -= HandleClientDisconnected;
                NetworkManager.Singleton.OnClientStopped -= HandleClientOrServerStopped;
            }
            await DisconnectAsync();
        }
    }
}