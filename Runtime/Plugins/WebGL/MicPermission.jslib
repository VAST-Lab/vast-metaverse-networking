var MicPermissionLib = {
    $ensureVivoxMediaHook: function () {
        if (window._vivoxGetUserMediaHooked) return;
        window._vivoxGetUserMediaHooked = true;
        window._vivoxTrackedStreams = window._vivoxTrackedStreams || [];
        window._vivoxIsMuted = window._vivoxIsMuted || false;

        if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) return;

        var origGetUserMedia = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
        navigator.mediaDevices.getUserMedia = function (constraints) {
            return origGetUserMedia(constraints).then(function (stream) {
                if (constraints && constraints.audio) {
                    window._vivoxTrackedStreams.push(stream);
                    stream.getAudioTracks().forEach(function (track) {
                        track.enabled = !window._vivoxIsMuted;
                    });
                }
                return stream;
            });
        };
    },

    RequestMicrophone__deps: ['$ensureVivoxMediaHook'],
    RequestMicrophone__postset: 'ensureVivoxMediaHook();',
    RequestMicrophone: function (objPtr, methodPtr) {
        ensureVivoxMediaHook();

        var obj = UTF8ToString(objPtr);
        var method = UTF8ToString(methodPtr);

        if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
            SendMessage(obj, method, "unsupported");
            return;
        }

        navigator.mediaDevices.getUserMedia({ audio: true })
            .then(function (stream) {
                window.vivoxIndicatorStream = stream;

                stream.getAudioTracks().forEach(function (track) {
                    track.enabled = !window._vivoxIsMuted;
                });

                var AudioContextClass = window.AudioContext || window.webkitAudioContext;
                if (!AudioContextClass) {
                    SendMessage(obj, method, "unsupported");
                    return;
                }

                var context = new AudioContextClass();
                var source = context.createMediaStreamSource(stream);
                var analyser = context.createAnalyser();

                analyser.fftSize = 512;
                source.connect(analyser);

                window.vivoxIndicatorAnalyser = analyser;
                window.vivoxIndicatorContext = context;

                SendMessage(obj, method, "granted");
            })
            .catch(function (e) {
                SendMessage(obj, method, "error:" + e.name);
            });
    },

    SetMicrophoneMuted__deps: ['$ensureVivoxMediaHook'],
    SetMicrophoneMuted: function (muted) {
        ensureVivoxMediaHook();

        var isMuted = muted !== 0;
        window._vivoxIsMuted = isMuted;

        // 1. Mute/unmute the indicator stream
        if (window.vivoxIndicatorStream) {
            window.vivoxIndicatorStream.getAudioTracks().forEach(function (track) {
                track.enabled = !isMuted;
            });
        }

        // 2. Mute/unmute Vivox's internal WebRTC/WebAudio streams
        if (window._vivoxTrackedStreams) {
            window._vivoxTrackedStreams = window._vivoxTrackedStreams.filter(function (stream) {
                var tracks = stream.getAudioTracks();
                var hasLiveTrack = false;
                tracks.forEach(function (track) {
                    if (track.readyState === "live") {
                        hasLiveTrack = true;
                        track.enabled = !isMuted;
                    }
                });
                return hasLiveTrack;
            });
        }
    },

    GetMicrophoneLevel: function () {
        if (window._vivoxIsMuted) return 0;

        var analyser = window.vivoxIndicatorAnalyser;
        if (!analyser) return 0;

        var samples = new Uint8Array(analyser.fftSize);
        analyser.getByteTimeDomainData(samples);

        var sum = 0;
        for (var i = 0; i < samples.length; i++) {
            var value = (samples[i] - 128) / 128;
            sum += value * value;
        }

        return Math.sqrt(sum / samples.length);
    },

    StopMicrophoneMonitor: function () {
        if (window.vivoxIndicatorStream) {
            window.vivoxIndicatorStream.getTracks().forEach(function (track) {
                track.stop();
            });
        }

        if (window.vivoxIndicatorContext) {
            window.vivoxIndicatorContext.close();
        }

        window.vivoxIndicatorStream = null;
        window.vivoxIndicatorAnalyser = null;
        window.vivoxIndicatorContext = null;
    }
};

mergeInto(LibraryManager.library, MicPermissionLib);