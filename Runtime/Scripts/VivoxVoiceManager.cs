using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Unity.Services.Vivox;
using UnityEngine;
using VastMetaverseTools.Managers;

namespace VastMetaverseNetworking
{
    /// <summary>
    /// Vivox-backed voice chat implementation.
    /// Uses 3D positional channels on desktop/mobile and 2D group channels on WebGL.
    /// </summary>
    public class VivoxVoiceManager : MetaverseVoiceManager
    {
        private string _activeChannelName;
        private bool _isVivoxInitialized;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern void RequestMicrophone(string objName, string methodName);

        [DllImport("__Internal")]
        private static extern void SetMicrophoneMuted(int muted);

        [DllImport("__Internal")]
        private static extern float GetMicrophoneLevel();

        [DllImport("__Internal")]
        private static extern void StopMicrophoneMonitor();

        private TaskCompletionSource<string> _micTcs;

        // Called from MicPermission.jslib via SendMessage.
        public void OnMicResult(string result)
        {
            _micTcs?.TrySetResult(result);
        }

        private Task<string> RequestMicAsync()
        {
            _micTcs = new TaskCompletionSource<string>();
            RequestMicrophone(gameObject.name, nameof(OnMicResult));
            return _micTcs.Task;
        }
#else
        private const double DesktopEnergyThreshold = 0.05;
        private VivoxParticipant _localParticipant;
        private bool _selfSpeechEventActive;
        private bool _participantEventsSubscribed;
#endif

        protected override void Awake()
        {
            base.Awake();
        }

        protected override void ApplyMute()
        {
            if (!_isVivoxInitialized || VivoxService.Instance == null) return;

#if UNITY_WEBGL && !UNITY_EDITOR
            SetMicrophoneMuted(IsMuted ? 1 : 0);
#endif

            _ = ApplyMuteAsync(IsMuted);
        }

        private async Task ApplyMuteAsync(bool muted)
        {
            try
            {
                if (muted)
                {
                    VivoxService.Instance.MuteInputDevice();

                    if (!VivoxService.Instance.IsInputDeviceMuted)
                    {
                        VivoxService.Instance.MuteInputDevice();
                    }

                    if (_isChannelJoined)
                    {
                        await VivoxService.Instance.SetChannelTransmissionModeAsync(TransmissionMode.None);
                    }
                }
                else
                {
                    VivoxService.Instance.UnmuteInputDevice();

                    if (_isChannelJoined)
                    {
                        await VivoxService.Instance.SetChannelTransmissionModeAsync(TransmissionMode.All);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VivoxVoiceManager] ApplyMute failed: {e.Message}");
            }
        }

        public override async Task InitializeAndJoinVoiceAsync(string channelName)
        {
            await LeaveVoiceAsync();

#if UNITY_WEBGL && !UNITY_EDITOR
            _activeChannelName = System.Text.RegularExpressions.Regex.Replace(channelName, @"[^a-zA-Z0-9-]", "-");
#else
            _activeChannelName = channelName;
#endif

            try
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                string micResult = await RequestMicAsync();
                if (micResult != "granted")
                {
                    throw new Exception("Microphone not available: " + micResult);
                }
#endif

                if (!_isVivoxInitialized)
                {
                    await VivoxService.Instance.InitializeAsync();
                    _isVivoxInitialized = true;
                }

                if (!VivoxService.Instance.IsLoggedIn)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    await LoginVivoxWebGLAsync();
#else
                    await VivoxService.Instance.LoginAsync();
#endif
                }

#if UNITY_WEBGL && !UNITY_EDITOR
                await VivoxService.Instance.JoinGroupChannelAsync(_activeChannelName, ChatCapability.AudioOnly);
#else
                SubscribeParticipantEvents();
                Channel3DProperties props = new Channel3DProperties(
                    _audibleDistance, _conversationalDistance, _audioFadeIntensity, AudioFadeModel.InverseByDistance);
                await VivoxService.Instance.JoinPositionalChannelAsync(_activeChannelName, ChatCapability.AudioOnly, props);
#endif

                _isChannelJoined = true;
                ApplyMute();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VivoxVoiceManager] Vivox setup failed: {e}");
            }
        }

        public override async Task LeaveVoiceAsync()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            StopMicrophoneMonitor();
#else
            UnsubscribeParticipantEvents();
#endif

            if (!_isChannelJoined) return;
            _isChannelJoined = false;
            IsSpeaking = false;

            try
            {
                if (VivoxService.Instance != null)
                {
                    await VivoxService.Instance.LeaveAllChannelsAsync();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VivoxVoiceManager] Leaving voice failed: {e.Message}");
            }
        }

        protected override void UpdateVoice()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!IsMuted && GetMicrophoneLevel() > _speechThreshold)
            {
                _lastSpeechTime = Time.time;
            }
            IsSpeaking = !IsMuted && (Time.time - _lastSpeechTime < SpeechHoldSeconds);
#else
            if (!IsMuted && (_selfSpeechEventActive || IsSelfSpeechDetected()))
            {
                _lastSpeechTime = Time.time;
            }
            IsSpeaking = !IsMuted && (_selfSpeechEventActive || Time.time - _lastSpeechTime < SpeechHoldSeconds);

            if (MetaverseManager.LocalPlayer != null && Time.time >= _nextPositionUpdate)
            {
                _nextPositionUpdate = Time.time + _positionUpdateInterval;
                Vector3 playerPosition = MetaverseManager.LocalPlayer.transform.position;
                Camera cam = Camera.main;
                if (cam != null)
                {
                    VivoxService.Instance.Set3DPosition(
                        playerPosition,
                        playerPosition,
                        cam.transform.forward,
                        cam.transform.up,
                        _activeChannelName);
                }
                else
                {
                    VivoxService.Instance.Set3DPosition(
                        MetaverseManager.LocalPlayer.gameObject,
                        _activeChannelName);
                }
            }
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        // WebGL workaround: wait for the LoggedIn event instead of hanging indefinitely on LoginAsync().
        private static async Task LoginVivoxWebGLAsync()
        {
            var loginCompletion = new TaskCompletionSource<bool>();
            Action loginHandler = () => loginCompletion.TrySetResult(true);
            VivoxService.Instance.LoggedIn += loginHandler;

            try
            {
                Task loginTask = VivoxService.Instance.LoginAsync();
                if (VivoxService.Instance.IsLoggedIn)
                {
                    loginCompletion.TrySetResult(true);
                }

                Task completed = await Task.WhenAny(loginTask, loginCompletion.Task);
                if (completed == loginTask)
                {
                    await loginTask;
                }
                else
                {
                    _ = loginTask.ContinueWith(t =>
                    {
                        if (t.IsFaulted) Debug.LogException(t.Exception);
                    }, TaskScheduler.Default);
                }

                if (!VivoxService.Instance.IsLoggedIn)
                {
                    throw new Exception("Login event received but Vivox is not logged in.");
                }
            }
            finally
            {
                VivoxService.Instance.LoggedIn -= loginHandler;
            }
        }
#else
        private void SubscribeParticipantEvents()
        {
            if (_participantEventsSubscribed || VivoxService.Instance == null) return;
            VivoxService.Instance.ParticipantAddedToChannel += HandleParticipantAdded;
            VivoxService.Instance.ParticipantRemovedFromChannel += HandleParticipantRemoved;
            _participantEventsSubscribed = true;

            foreach (var channel in VivoxService.Instance.ActiveChannels.Values)
            {
                foreach (VivoxParticipant participant in channel)
                {
                    HandleParticipantAdded(participant);
                }
            }
        }

        private void UnsubscribeParticipantEvents()
        {
            if (_participantEventsSubscribed && VivoxService.Instance != null)
            {
                VivoxService.Instance.ParticipantAddedToChannel -= HandleParticipantAdded;
                VivoxService.Instance.ParticipantRemovedFromChannel -= HandleParticipantRemoved;
                _participantEventsSubscribed = false;
            }

            if (_localParticipant != null)
            {
                _localParticipant.ParticipantSpeechDetected -= HandleLocalSpeechDetected;
                _localParticipant = null;
            }
            _selfSpeechEventActive = false;
        }

        private void HandleParticipantAdded(VivoxParticipant participant)
        {
            if (!participant.IsSelf) return;
            if (_localParticipant != null)
            {
                _localParticipant.ParticipantSpeechDetected -= HandleLocalSpeechDetected;
            }
            _localParticipant = participant;
            _localParticipant.ParticipantSpeechDetected += HandleLocalSpeechDetected;
        }

        private void HandleParticipantRemoved(VivoxParticipant participant)
        {
            if (_localParticipant != participant) return;
            _localParticipant.ParticipantSpeechDetected -= HandleLocalSpeechDetected;
            _localParticipant = null;
            _selfSpeechEventActive = false;
        }

        private void HandleLocalSpeechDetected()
        {
            if (_localParticipant == null) return;
            _selfSpeechEventActive = _localParticipant.SpeechDetected;
            if (_selfSpeechEventActive) _lastSpeechTime = Time.time;
        }

        private static bool IsSelfSpeechDetected()
        {
            if (VivoxService.Instance == null || VivoxService.Instance.ActiveChannels == null) return false;
            foreach (var channel in VivoxService.Instance.ActiveChannels.Values)
            {
                foreach (VivoxParticipant participant in channel)
                {
                    if (participant.IsSelf)
                    {
                        return participant.SpeechDetected || participant.AudioEnergy > DesktopEnergyThreshold;
                    }
                }
            }
            return false;
        }
#endif

        protected override async void OnDestroy()
        {
            base.OnDestroy();
#if UNITY_WEBGL && !UNITY_EDITOR
            StopMicrophoneMonitor();
#else
            UnsubscribeParticipantEvents();
#endif
            if (_isVivoxInitialized && VivoxService.Instance != null)
            {
                try
                {
                    if (_isChannelJoined) await VivoxService.Instance.LeaveAllChannelsAsync();
                    if (VivoxService.Instance.IsLoggedIn) await VivoxService.Instance.LogoutAsync();
                }
                catch
                {
                }
                _isChannelJoined = false;
            }
        }
    }
}