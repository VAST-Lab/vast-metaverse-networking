using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Unity.Netcode;
using UnityEngine;
using VastMetaverseTools.Managers;

namespace VastMetaverseNetworking
{
    public struct WebRTCIceConfig
    {
        public string[] StunUrls;
        public string TurnUrl;
        public string TurnUsername;
        public string TurnCredential;
    }

    /// <summary>
    /// Interface implemented by the optional native com.unity.webrtc backend for
    /// cross-platform PC/Mac/Editor/Android/iOS 3D voice chat.
    /// </summary>
    public interface INativeWebRTCVoiceBackend : IDisposable
    {
        event Action<ulong, string, string> OnSignalGenerated;

        Task<bool> InitializeAsync(MonoBehaviour coroutineHost, WebRTCIceConfig iceConfig, float audibleDistance, float conversationalDistance, float rolloffFactor);
        void CreateOffer(ulong peerClientId);
        void HandleSignal(ulong peerClientId, string signalType, string payload);
        void RemovePeer(ulong peerClientId);
        void SetMuted(bool muted);
        float GetMicLevel();
        void UpdatePeerPositions(IReadOnlyDictionary<ulong, Transform> activePlayers, IEnumerable<ulong> connectedPeers);
        void Shutdown();
    }

    /// <summary>
    /// Peer-to-peer WebRTC voice chat with true 3D spatial audio, using NGO (SceneObjectSyncManager) for signaling.
    /// - WebGL: Browser RTCPeerConnection + Web Audio API HRTF PannerNode (WebRTCVoice.jslib).
    /// - Desktop/Editor/Mobile: Optional com.unity.webrtc backend + Unity 3D AudioSource (cross-platform with WebGL).
    /// </summary>
    public class WebRTCVoiceManager : MetaverseVoiceManager
    {
        private static readonly string[] DefaultStunUrls =
        {
            "stun:stun.l.google.com:19302",
            "stun:stun1.l.google.com:19302"
        };

        private static Func<INativeWebRTCVoiceBackend> _nativeBackendFactory;

        public static void RegisterNativeBackendFactory(Func<INativeWebRTCVoiceBackend> factory)
        {
            _nativeBackendFactory = factory;
        }

        [Header("WebRTC ICE (Optional TURN for strict firewalls)")]
        [Tooltip("Optional TURN server URL (e.g. turn:your-turn-server.com:3478). Leave empty to use default free STUN servers.")]
        [SerializeField] private string _turnServerUrl = "";
        [SerializeField] private string _turnUsername = "";
        [SerializeField] private string _turnCredential = "";

        private readonly HashSet<ulong> _connectedPeers = new HashSet<ulong>();
        private bool _signalingSubscribed;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern void WebRTCVoice_Init(string objName, string iceConfigJson, float audibleDist, float conversationalDist, float rolloffFactor);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_CreateOffer(string peerId);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_HandleSignal(string peerId, string signalType, string payload);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_RemovePeer(string peerId);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_SetMuted(int muted);

        [DllImport("__Internal")]
        private static extern float WebRTCVoice_GetMicLevel();

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_SetListenerPosition(float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_SetPeerPosition(string peerId, float px, float py, float pz);

        [DllImport("__Internal")]
        private static extern void WebRTCVoice_Shutdown();

        [Serializable]
        private struct WebRTCSignalMessage
        {
            public string peerId;
            public string type;
            public string payload;
        }

        private TaskCompletionSource<string> _webrtcInitTcs;

        // Called from WebRTCVoice.jslib via SendMessage.
        public void OnWebRTCInitResult(string result)
        {
            _webrtcInitTcs?.TrySetResult(result);
        }

        // Called from WebRTCVoice.jslib via SendMessage.
        public void OnWebRTCSignal(string json)
        {
            if (!_isChannelJoined || SceneObjectSyncManager.Instance == null) return;
            WebRTCSignalMessage msg = JsonUtility.FromJson<WebRTCSignalMessage>(json);
            if (ulong.TryParse(msg.peerId, out ulong targetClientId))
            {
                SceneObjectSyncManager.Instance.SendVoiceSignal(targetClientId, msg.type, msg.payload);
            }
        }
#else
        private INativeWebRTCVoiceBackend _nativeBackend;
#endif

        protected override void ApplyMute()
        {
            if (!_isChannelJoined) return;
#if UNITY_WEBGL && !UNITY_EDITOR
            WebRTCVoice_SetMuted(IsMuted ? 1 : 0);
#else
            _nativeBackend?.SetMuted(IsMuted);
#endif
        }

        public override async Task InitializeAndJoinVoiceAsync(string channelName)
        {
            await LeaveVoiceAsync();

            try
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                _webrtcInitTcs = new TaskCompletionSource<string>();
                WebRTCVoice_Init(gameObject.name, BuildIceConfigJson(), _audibleDistance, _conversationalDistance, _audioFadeIntensity);

                string initResult = await _webrtcInitTcs.Task;
                if (initResult != "ok")
                {
                    throw new Exception("WebGL WebRTC voice initialization failed: " + initResult);
                }
#else
                if (_nativeBackendFactory == null)
                {
                    Debug.LogWarning("[WebRTCVoiceManager] Native WebRTC backend is not installed. Install 'com.unity.webrtc' to enable cross-platform WebRTC voice in Editor/Desktop/Mobile builds.");
                    return;
                }

                _nativeBackend = _nativeBackendFactory();
                _nativeBackend.OnSignalGenerated += HandleNativeSignalGenerated;

                WebRTCIceConfig iceConfig = new WebRTCIceConfig
                {
                    StunUrls = DefaultStunUrls,
                    TurnUrl = _turnServerUrl?.Trim() ?? string.Empty,
                    TurnUsername = _turnUsername ?? string.Empty,
                    TurnCredential = _turnCredential ?? string.Empty
                };

                bool ok = await _nativeBackend.InitializeAsync(this, iceConfig, _audibleDistance, _conversationalDistance, _audioFadeIntensity);
                if (!ok)
                {
                    throw new Exception("Native WebRTC voice initialization failed (no microphone available).");
                }
#endif

                // Wait briefly for SceneObjectSyncManager to spawn on joining clients.
                float waitDeadline = Time.realtimeSinceStartup + 10f;
                while ((SceneObjectSyncManager.Instance == null || !SceneObjectSyncManager.Instance.IsSpawned) &&
                       Time.realtimeSinceStartup < waitDeadline)
                {
                    await Task.Yield();
                }

                if (SceneObjectSyncManager.Instance == null || !SceneObjectSyncManager.Instance.IsSpawned)
                {
                    throw new Exception("SceneObjectSyncManager is not spawned; cannot start WebRTC signaling.");
                }

                SubscribeSignaling();
                _isChannelJoined = true;
                ApplyMute();
                SceneObjectSyncManager.Instance.AnnounceVoiceReady();
                Debug.Log("[WebRTCVoiceManager] P2P 3D WebRTC voice ready.");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[WebRTCVoiceManager] WebRTC voice setup failed: {e.Message}");
                await LeaveVoiceAsync();
            }
        }

        public override async Task LeaveVoiceAsync()
        {
            UnsubscribeSignaling();

            if (_isChannelJoined)
            {
                _isChannelJoined = false;
                if (SceneObjectSyncManager.Instance != null && SceneObjectSyncManager.Instance.IsSpawned)
                {
                    SceneObjectSyncManager.Instance.AnnounceVoiceLeft();
                }
            }

            _connectedPeers.Clear();
            IsSpeaking = false;

#if UNITY_WEBGL && !UNITY_EDITOR
            WebRTCVoice_Shutdown();
#else
            if (_nativeBackend != null)
            {
                _nativeBackend.OnSignalGenerated -= HandleNativeSignalGenerated;
                _nativeBackend.Shutdown();
                _nativeBackend.Dispose();
                _nativeBackend = null;
            }
#endif
            await Task.CompletedTask;
        }

        protected override void UpdateVoice()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!IsMuted && WebRTCVoice_GetMicLevel() > _speechThreshold)
            {
                _lastSpeechTime = Time.time;
            }
            IsSpeaking = !IsMuted && (Time.time - _lastSpeechTime < SpeechHoldSeconds);

            if (Time.time >= _nextPositionUpdate)
            {
                _nextPositionUpdate = Time.time + _positionUpdateInterval;
                UpdateWebGLSpatialAudio();
            }
#else
            if (_nativeBackend == null) return;

            if (!IsMuted && _nativeBackend.GetMicLevel() > _speechThreshold)
            {
                _lastSpeechTime = Time.time;
            }
            IsSpeaking = !IsMuted && (Time.time - _lastSpeechTime < SpeechHoldSeconds);

            if (Time.time >= _nextPositionUpdate)
            {
                _nextPositionUpdate = Time.time + _positionUpdateInterval;
                _nativeBackend.UpdatePeerPositions(NetworkPlayerSync.ActivePlayers, _connectedPeers);
            }
#endif
        }

        private void SubscribeSignaling()
        {
            if (_signalingSubscribed || SceneObjectSyncManager.Instance == null) return;
            SceneObjectSyncManager.Instance.OnVoicePeerJoined += HandleVoicePeerJoined;
            SceneObjectSyncManager.Instance.OnVoicePeerLeft += HandleVoicePeerLeft;
            SceneObjectSyncManager.Instance.OnVoiceSignalReceived += HandleVoiceSignalReceived;
            _signalingSubscribed = true;
        }

        private void UnsubscribeSignaling()
        {
            if (!_signalingSubscribed) return;
            if (SceneObjectSyncManager.Instance != null)
            {
                SceneObjectSyncManager.Instance.OnVoicePeerJoined -= HandleVoicePeerJoined;
                SceneObjectSyncManager.Instance.OnVoicePeerLeft -= HandleVoicePeerLeft;
                SceneObjectSyncManager.Instance.OnVoiceSignalReceived -= HandleVoiceSignalReceived;
            }
            _signalingSubscribed = false;
        }

        private void HandleVoicePeerJoined(ulong peerClientId)
        {
            if (!_isChannelJoined || NetworkManager.Singleton == null) return;
            ulong localId = NetworkManager.Singleton.LocalClientId;
            if (peerClientId == localId) return;

            if (_connectedPeers.Add(peerClientId))
            {
                // Deterministic initiator rule prevents WebRTC offer glare:
                // the peer with the higher clientId always creates the offer.
                if (localId > peerClientId)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    WebRTCVoice_CreateOffer(peerClientId.ToString());
#else
                    _nativeBackend?.CreateOffer(peerClientId);
#endif
                }
            }
        }

        private void HandleVoicePeerLeft(ulong peerClientId)
        {
            if (_connectedPeers.Remove(peerClientId))
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                WebRTCVoice_RemovePeer(peerClientId.ToString());
#else
                _nativeBackend?.RemovePeer(peerClientId);
#endif
            }
        }

        private void HandleVoiceSignalReceived(ulong fromClientId, string signalType, string payload)
        {
            if (!_isChannelJoined || NetworkManager.Singleton == null) return;
            if (fromClientId == NetworkManager.Singleton.LocalClientId) return;

            _connectedPeers.Add(fromClientId);
#if UNITY_WEBGL && !UNITY_EDITOR
            WebRTCVoice_HandleSignal(fromClientId.ToString(), signalType, payload);
#else
            _nativeBackend?.HandleSignal(fromClientId, signalType, payload);
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private string BuildIceConfigJson()
        {
            string stunServers = "{\"urls\":\"stun:stun.l.google.com:19302\"},{\"urls\":\"stun:stun1.l.google.com:19302\"}";
            if (string.IsNullOrWhiteSpace(_turnServerUrl))
            {
                return "[" + stunServers + "]";
            }

            string url = EscapeJson(_turnServerUrl.Trim());
            string user = EscapeJson(_turnUsername ?? string.Empty);
            string cred = EscapeJson(_turnCredential ?? string.Empty);
            return $"[{stunServers},{{\"urls\":\"{url}\",\"username\":\"{user}\",\"credential\":\"{cred}\"}}]";
        }

        private static string EscapeJson(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private void UpdateWebGLSpatialAudio()
        {
            Camera cam = Camera.main;
            Vector3 listenerPos;
            Vector3 forward;
            Vector3 up;

            if (MetaverseManager.LocalPlayer != null)
            {
                listenerPos = MetaverseManager.LocalPlayer.transform.position + Vector3.up * 1.6f;
                forward = cam != null ? cam.transform.forward : MetaverseManager.LocalPlayer.transform.forward;
                up = cam != null ? cam.transform.up : Vector3.up;
            }
            else if (cam != null)
            {
                listenerPos = cam.transform.position;
                forward = cam.transform.forward;
                up = cam.transform.up;
            }
            else
            {
                return;
            }

            WebRTCVoice_SetListenerPosition(
                listenerPos.x, listenerPos.y, listenerPos.z,
                forward.x, forward.y, forward.z,
                up.x, up.y, up.z);

            var players = NetworkPlayerSync.ActivePlayers;
            foreach (ulong peerId in _connectedPeers)
            {
                if (players.TryGetValue(peerId, out Transform peerTransform) && peerTransform != null)
                {
                    Vector3 pos = peerTransform.position + Vector3.up * 1.6f;
                    WebRTCVoice_SetPeerPosition(peerId.ToString(), pos.x, pos.y, pos.z);
                }
            }
        }
#else
        private void HandleNativeSignalGenerated(ulong targetClientId, string signalType, string payload)
        {
            if (!_isChannelJoined || SceneObjectSyncManager.Instance == null) return;
            SceneObjectSyncManager.Instance.SendVoiceSignal(targetClientId, signalType, payload);
        }
#endif

        protected override void OnDestroy()
        {
            base.OnDestroy();
            UnsubscribeSignaling();
            _connectedPeers.Clear();
            _isChannelJoined = false;

#if UNITY_WEBGL && !UNITY_EDITOR
            WebRTCVoice_Shutdown();
#else
            if (_nativeBackend != null)
            {
                _nativeBackend.OnSignalGenerated -= HandleNativeSignalGenerated;
                _nativeBackend.Shutdown();
                _nativeBackend.Dispose();
                _nativeBackend = null;
            }
#endif
        }
    }
}
