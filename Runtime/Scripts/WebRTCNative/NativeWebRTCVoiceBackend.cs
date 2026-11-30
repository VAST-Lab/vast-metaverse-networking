#if HAS_UNITY_WEBRTC && (!UNITY_WEBGL || UNITY_EDITOR)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.WebRTC;
using UnityEngine;

namespace VastMetaverseNetworking
{
    /// <summary>
    /// Native cross-platform WebRTC backend using com.unity.webrtc + Unity 3D AudioSource.
    /// Automatically registers itself with WebRTCVoiceManager whenever com.unity.webrtc is installed.
    /// Interoperates directly with WebRTCVoice.jslib on WebGL over SceneObjectSyncManager signaling.
    /// </summary>
    public class NativeWebRTCVoiceBackend : INativeWebRTCVoiceBackend
    {
        [Serializable]
        private struct IceCandidateJson
        {
            public string candidate;
            public string sdpMid;
            public int sdpMLineIndex;
        }

        private class PeerState
        {
            public ulong PeerId;
            public RTCPeerConnection Pc;
            public readonly List<RTCIceCandidateInit> PendingIce = new List<RTCIceCandidateInit>();
            public bool HasRemoteDescription;
            public GameObject AudioObject;
            public AudioSource AudioSource;
            public AudioStreamTrack RemoteTrack;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            WebRTCVoiceManager.RegisterNativeBackendFactory(() => new NativeWebRTCVoiceBackend());
        }

        public event Action<ulong, string, string> OnSignalGenerated;

        private MonoBehaviour _host;
        private Coroutine _webrtcUpdateCoroutine;
        private RTCConfiguration _rtcConfig;
        private float _audibleDistance = 32f;
        private float _conversationalDistance = 2f;

        private GameObject _micHostObject;
        private AudioSource _micSource;
        private string _micDevice;
        private AudioStreamTrack _localAudioTrack;
        private bool _isMuted;
        private readonly float[] _micSampleBuffer = new float[256];
        private readonly Dictionary<ulong, PeerState> _peers = new Dictionary<ulong, PeerState>();

        public async Task<bool> InitializeAsync(
            MonoBehaviour coroutineHost,
            WebRTCIceConfig iceConfig,
            float audibleDistance,
            float conversationalDistance,
            float rolloffFactor)
        {
            _host = coroutineHost;
            _audibleDistance = audibleDistance > 0f ? audibleDistance : 32f;
            _conversationalDistance = conversationalDistance > 0f ? conversationalDistance : 2f;

            if (Microphone.devices == null || Microphone.devices.Length == 0)
            {
                Debug.LogWarning("[NativeWebRTCVoiceBackend] No microphone devices found.");
                return false;
            }

            _rtcConfig = BuildRtcConfig(iceConfig);

            _micDevice = Microphone.devices[0];
            _micHostObject = new GameObject("NativeWebRTC_MicCapture");
            UnityEngine.Object.DontDestroyOnLoad(_micHostObject);
            _micSource = _micHostObject.AddComponent<AudioSource>();
            _micSource.loop = true;
            _micSource.mute = true;
            _micSource.clip = Microphone.Start(_micDevice, true, 1, 48000);

            float waitDeadline = Time.realtimeSinceStartup + 3f;
            while (Microphone.GetPosition(_micDevice) <= 0 && Time.realtimeSinceStartup < waitDeadline)
            {
                await Task.Yield();
            }

            if (Microphone.GetPosition(_micDevice) <= 0)
            {
                Debug.LogWarning("[NativeWebRTCVoiceBackend] Microphone failed to start.");
                Shutdown();
                return false;
            }

            _micSource.Play();
            _localAudioTrack = new AudioStreamTrack(_micSource);
            _localAudioTrack.Enabled = !_isMuted;

            if (_host != null)
            {
                _webrtcUpdateCoroutine = _host.StartCoroutine(WebRTC.Update());
            }

            return true;
        }

        public void CreateOffer(ulong peerClientId)
        {
            if (_host == null) return;
            PeerState peer = GetOrCreatePeer(peerClientId);
            _host.StartCoroutine(CreateOfferRoutine(peer));
        }

        public void HandleSignal(ulong peerClientId, string signalType, string payload)
        {
            if (_host == null) return;
            PeerState peer = GetOrCreatePeer(peerClientId);

            if (signalType == "offer")
            {
                _host.StartCoroutine(HandleOfferRoutine(peer, payload));
            }
            else if (signalType == "answer")
            {
                _host.StartCoroutine(HandleAnswerRoutine(peer, payload));
            }
            else if (signalType == "ice")
            {
                try
                {
                    IceCandidateJson data = JsonUtility.FromJson<IceCandidateJson>(payload);
                    RTCIceCandidateInit init = new RTCIceCandidateInit
                    {
                        candidate = data.candidate,
                        sdpMid = data.sdpMid,
                        sdpMLineIndex = data.sdpMLineIndex
                    };

                    if (peer.HasRemoteDescription)
                    {
                        peer.Pc.AddIceCandidate(new RTCIceCandidate(init));
                    }
                    else
                    {
                        peer.PendingIce.Add(init);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[NativeWebRTCVoiceBackend] Failed to parse ICE candidate: {e.Message}");
                }
            }
        }

        public void RemovePeer(ulong peerClientId)
        {
            if (!_peers.TryGetValue(peerClientId, out PeerState peer)) return;
            _peers.Remove(peerClientId);
            DisposePeer(peer);
        }

        public void SetMuted(bool muted)
        {
            _isMuted = muted;
            if (_localAudioTrack != null)
            {
                _localAudioTrack.Enabled = !muted;
            }
        }

        public float GetMicLevel()
        {
            if (_isMuted || _micSource == null || _micSource.clip == null || string.IsNullOrEmpty(_micDevice))
            {
                return 0f;
            }

            int micPos = Microphone.GetPosition(_micDevice);
            int sampleStart = micPos - _micSampleBuffer.Length;
            if (sampleStart < 0) return 0f;

            _micSource.clip.GetData(_micSampleBuffer, sampleStart);
            float sum = 0f;
            for (int i = 0; i < _micSampleBuffer.Length; i++)
            {
                sum += _micSampleBuffer[i] * _micSampleBuffer[i];
            }
            return Mathf.Sqrt(sum / _micSampleBuffer.Length);
        }

        public void UpdatePeerPositions(IReadOnlyDictionary<ulong, Transform> activePlayers, IEnumerable<ulong> connectedPeers)
        {
            foreach (ulong peerId in connectedPeers)
            {
                if (_peers.TryGetValue(peerId, out PeerState peer) &&
                    peer.AudioObject != null &&
                    activePlayers.TryGetValue(peerId, out Transform playerTransform) &&
                    playerTransform != null)
                {
                    peer.AudioObject.transform.position = playerTransform.position + Vector3.up * 1.6f;
                }
            }
        }

        public void Shutdown()
        {
            if (_host != null && _webrtcUpdateCoroutine != null)
            {
                _host.StopCoroutine(_webrtcUpdateCoroutine);
                _webrtcUpdateCoroutine = null;
            }

            foreach (PeerState peer in _peers.Values)
            {
                DisposePeer(peer);
            }
            _peers.Clear();

            if (_localAudioTrack != null)
            {
                _localAudioTrack.Dispose();
                _localAudioTrack = null;
            }

            if (!string.IsNullOrEmpty(_micDevice) && Microphone.IsRecording(_micDevice))
            {
                Microphone.End(_micDevice);
            }
            _micDevice = null;

            if (_micHostObject != null)
            {
                UnityEngine.Object.Destroy(_micHostObject);
                _micHostObject = null;
                _micSource = null;
            }
        }

        public void Dispose()
        {
            Shutdown();
        }

        private static RTCConfiguration BuildRtcConfig(WebRTCIceConfig cfg)
        {
            var servers = new List<RTCIceServer>();
            if (cfg.StunUrls != null && cfg.StunUrls.Length > 0)
            {
                servers.Add(new RTCIceServer { urls = cfg.StunUrls });
            }
            if (!string.IsNullOrWhiteSpace(cfg.TurnUrl))
            {
                servers.Add(new RTCIceServer
                {
                    urls = new[] { cfg.TurnUrl },
                    username = cfg.TurnUsername,
                    credential = cfg.TurnCredential,
                    credentialType = RTCIceCredentialType.Password
                });
            }
            return new RTCConfiguration { iceServers = servers.ToArray() };
        }

        private PeerState GetOrCreatePeer(ulong peerId)
        {
            if (_peers.TryGetValue(peerId, out PeerState existing)) return existing;

            RTCPeerConnection pc = new RTCPeerConnection(ref _rtcConfig);
            PeerState peer = new PeerState
            {
                PeerId = peerId,
                Pc = pc
            };
            _peers[peerId] = peer;

            if (_localAudioTrack != null)
            {
                pc.AddTrack(_localAudioTrack);
            }

            pc.OnIceCandidate = candidate =>
            {
                if (candidate == null) return;
                string json = JsonUtility.ToJson(new IceCandidateJson
                {
                    candidate = candidate.Candidate,
                    sdpMid = candidate.SdpMid,
                    sdpMLineIndex = candidate.SdpMLineIndex ?? 0
                });
                OnSignalGenerated?.Invoke(peerId, "ice", json);
            };

            pc.OnTrack = e =>
            {
                if (e.Track is AudioStreamTrack remoteAudioTrack)
                {
                    AttachRemoteAudioTrack(peer, remoteAudioTrack);
                }
            };

            return peer;
        }

        private void AttachRemoteAudioTrack(PeerState peer, AudioStreamTrack track)
        {
            peer.RemoteTrack = track;
            if (peer.AudioObject == null)
            {
                peer.AudioObject = new GameObject($"WebRTCVoice_Peer_{peer.PeerId}");
                UnityEngine.Object.DontDestroyOnLoad(peer.AudioObject);
                AudioSource src = peer.AudioObject.AddComponent<AudioSource>();
                src.spatialBlend = 1.0f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
                src.minDistance = _conversationalDistance;
                src.maxDistance = _audibleDistance;
                src.loop = true;
                src.playOnAwake = false;
                peer.AudioSource = src;
            }

            peer.AudioSource.SetTrack(track);
            peer.AudioSource.Play();
        }

        private IEnumerator CreateOfferRoutine(PeerState peer)
        {
            RTCSessionDescriptionAsyncOperation op = peer.Pc.CreateOffer();
            yield return op;
            if (op.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] CreateOffer failed: {op.Error.message}");
                yield break;
            }

            RTCSessionDescription desc = op.Desc;
            RTCSetSessionDescriptionAsyncOperation setLocalOp = peer.Pc.SetLocalDescription(ref desc);
            yield return setLocalOp;
            if (setLocalOp.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] SetLocalDescription failed: {setLocalOp.Error.message}");
                yield break;
            }

            OnSignalGenerated?.Invoke(peer.PeerId, "offer", desc.sdp);
        }

        private IEnumerator HandleOfferRoutine(PeerState peer, string sdp)
        {
            RTCSessionDescription remoteDesc = new RTCSessionDescription { type = RTCSdpType.Offer, sdp = sdp };
            RTCSetSessionDescriptionAsyncOperation setRemoteOp = peer.Pc.SetRemoteDescription(ref remoteDesc);
            yield return setRemoteOp;
            if (setRemoteOp.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] SetRemoteDescription(offer) failed: {setRemoteOp.Error.message}");
                yield break;
            }

            FlushPendingIce(peer);

            RTCSessionDescriptionAsyncOperation answerOp = peer.Pc.CreateAnswer();
            yield return answerOp;
            if (answerOp.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] CreateAnswer failed: {answerOp.Error.message}");
                yield break;
            }

            RTCSessionDescription answerDesc = answerOp.Desc;
            RTCSetSessionDescriptionAsyncOperation setLocalOp = peer.Pc.SetLocalDescription(ref answerDesc);
            yield return setLocalOp;
            if (setLocalOp.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] SetLocalDescription(answer) failed: {setLocalOp.Error.message}");
                yield break;
            }

            OnSignalGenerated?.Invoke(peer.PeerId, "answer", answerDesc.sdp);
        }

        private IEnumerator HandleAnswerRoutine(PeerState peer, string sdp)
        {
            RTCSessionDescription remoteDesc = new RTCSessionDescription { type = RTCSdpType.Answer, sdp = sdp };
            RTCSetSessionDescriptionAsyncOperation setRemoteOp = peer.Pc.SetRemoteDescription(ref remoteDesc);
            yield return setRemoteOp;
            if (setRemoteOp.IsError)
            {
                Debug.LogWarning($"[NativeWebRTCVoiceBackend] SetRemoteDescription(answer) failed: {setRemoteOp.Error.message}");
                yield break;
            }

            FlushPendingIce(peer);
        }

        private static void FlushPendingIce(PeerState peer)
        {
            peer.HasRemoteDescription = true;
            for (int i = 0; i < peer.PendingIce.Count; i++)
            {
                peer.Pc.AddIceCandidate(new RTCIceCandidate(peer.PendingIce[i]));
            }
            peer.PendingIce.Clear();
        }

        private static void DisposePeer(PeerState peer)
        {
            if (peer.AudioObject != null)
            {
                UnityEngine.Object.Destroy(peer.AudioObject);
                peer.AudioObject = null;
                peer.AudioSource = null;
            }
            if (peer.RemoteTrack != null)
            {
                peer.RemoteTrack.Dispose();
                peer.RemoteTrack = null;
            }
            if (peer.Pc != null)
            {
                peer.Pc.Close();
                peer.Pc.Dispose();
                peer.Pc = null;
            }
        }
    }
}
#endif
