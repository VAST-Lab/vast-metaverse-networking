using System;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace VastMetaverseNetworking
{
    /// <summary>
    /// Base class for pluggable voice chat providers (e.g. VivoxVoiceManager, WebRTCVoiceManager).
    /// Assign any concrete subclass or voice prefab to SceneNetworkManager._voiceManager.
    /// </summary>
    public abstract class MetaverseVoiceManager : MonoBehaviour
    {
        public static MetaverseVoiceManager Instance { get; protected set; }

        [Header("3D Spatial Audio")]
        [SerializeField] protected int _audibleDistance = 32;
        [SerializeField] protected int _conversationalDistance = 2;
        [SerializeField] protected float _audioFadeIntensity = 1.0f;
        [SerializeField] protected float _positionUpdateInterval = 0.05f;

        [Header("Controls & Speech Detection")]
        [Tooltip("Press this key to mute or unmute your mic while in voice chat.")]
        [SerializeField] protected Key _muteKey = Key.M;
        [SerializeField] protected float _speechThreshold = 0.025f;

        protected bool _isChannelJoined;
        protected float _nextPositionUpdate;
        protected const float SpeechHoldSeconds = 0.45f;
        protected float _lastSpeechTime = -10f;

        public bool IsInVoice => _isChannelJoined;
        public bool IsMuted { get; protected set; }
        public bool IsSpeaking { get; protected set; }
        public event Action<bool> OnMuteChanged;

        public void ToggleMute() => SetMuted(!IsMuted);

        protected virtual void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        // Mutes only your mic; you still hear everyone else.
        public void SetMuted(bool muted)
        {
            IsMuted = muted;
            if (muted) IsSpeaking = false;

            ApplyMute();
            OnMuteChanged?.Invoke(muted);
        }

        public abstract Task InitializeAndJoinVoiceAsync(string channelName);
        public abstract Task LeaveVoiceAsync();
        protected abstract void ApplyMute();

        protected virtual void UpdateVoice() { }

        protected virtual void Update()
        {
            if (!_isChannelJoined) return;

            if (Keyboard.current != null && Keyboard.current[_muteKey].wasPressedThisFrame && !IsTyping())
            {
                ToggleMute();
            }

            UpdateVoice();
        }

        // So typing an "m" in a text box doesn't toggle the mic.
        protected static bool IsTyping()
        {
            GameObject selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            return selected != null && (selected.GetComponent<TMP_InputField>() != null || selected.GetComponent<InputField>() != null);
        }

        protected virtual void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }
    }
}
