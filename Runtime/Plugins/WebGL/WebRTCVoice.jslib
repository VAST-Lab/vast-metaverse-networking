mergeInto(LibraryManager.library, {
    WebRTCVoice_Init: function (objNamePtr, iceConfigJsonPtr, audibleDist, conversationalDist, rolloffFactor) {
        var objName = UTF8ToString(objNamePtr);
        var iceConfigJson = UTF8ToString(iceConfigJsonPtr);

        if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia || typeof RTCPeerConnection === "undefined") {
            SendMessage(objName, "OnWebRTCInitResult", "error:unsupported");
            return;
        }

        var AudioContextClass = window.AudioContext || window.webkitAudioContext;
        if (!AudioContextClass) {
            SendMessage(objName, "OnWebRTCInitResult", "error:no_audiocontext");
            return;
        }

        var iceServers = [
            { urls: "stun:stun.l.google.com:19302" },
            { urls: "stun:stun1.l.google.com:19302" }
        ];
        if (iceConfigJson && iceConfigJson.length > 2) {
            try {
                var parsed = JSON.parse(iceConfigJson);
                if (Array.isArray(parsed) && parsed.length > 0) {
                    iceServers = parsed;
                }
            } catch (e) {
                console.warn("[WebRTCVoice] Failed to parse ICE config JSON, using defaults:", e);
            }
        }

        var state = window._vastWebRTCVoice;
        if (state && state.initialized) {
            state.objName = objName;
            state.iceServers = iceServers;
            state.audibleDist = audibleDist;
            state.conversationalDist = conversationalDist;
            state.rolloffFactor = rolloffFactor;
            if (state.audioCtx && state.audioCtx.state === "suspended") {
                state.audioCtx.resume();
            }
            SendMessage(objName, "OnWebRTCInitResult", "ok");
            return;
        }

        var preferredConstraints = {
            video: false,
            audio: {
                echoCancellation: true,
                noiseSuppression: true,
                autoGainControl: true,
                sampleRate: 48000,
                channelCount: 1
            }
        };

        var onStreamReady = function (stream) {
            var audioCtx = new AudioContextClass();
            if (audioCtx.state === "suspended") {
                audioCtx.resume();
            }

            var micSource = audioCtx.createMediaStreamSource(stream);
            var analyser = audioCtx.createAnalyser();
            analyser.fftSize = 512;
            micSource.connect(analyser);

            window._vastWebRTCVoice = {
                initialized: true,
                objName: objName,
                iceServers: iceServers,
                audibleDist: audibleDist > 0 ? audibleDist : 32,
                conversationalDist: conversationalDist > 0 ? conversationalDist : 2,
                rolloffFactor: rolloffFactor > 0 ? rolloffFactor : 1,
                audioCtx: audioCtx,
                localStream: stream,
                analyser: analyser,
                muted: false,
                listenerPos: { x: 0, y: 0, z: 0 },
                peers: {}
            };

            SendMessage(objName, "OnWebRTCInitResult", "ok");
        };

        navigator.mediaDevices.getUserMedia(preferredConstraints)
            .then(onStreamReady)
            .catch(function () {
                navigator.mediaDevices.getUserMedia({ video: false, audio: true })
                    .then(onStreamReady)
                    .catch(function (err) {
                        SendMessage(objName, "OnWebRTCInitResult", "error:" + (err && err.name ? err.name : "mic_denied"));
                    });
            });
    },

    WebRTCVoice_CreateOffer: function (peerIdPtr) {
        var state = window._vastWebRTCVoice;
        if (!state || !state.initialized) return;

        var peerId = UTF8ToString(peerIdPtr);
        var tuneOpusSdp = function (sdp) {
            if (!sdp) return sdp;
            return sdp.replace(/(a=fmtp:\d+\s+[^\r\n]*)/g, function (match) {
                var updated = match;
                if (updated.indexOf("useinbandfec=") === -1) {
                    updated += ";useinbandfec=1";
                }
                if (updated.indexOf("maxaveragebitrate=") === -1) {
                    updated += ";maxaveragebitrate=64000";
                }
                return updated;
            });
        };

        var getOrCreatePeer = function (id) {
            if (state.peers[id]) return state.peers[id];

            var pc = new RTCPeerConnection({ iceServers: state.iceServers });
            var peer = {
                id: id,
                pc: pc,
                pendingCandidates: [],
                audioEl: null,
                sourceNode: null,
                pannerNode: null,
                gainNode: null,
                lastPos: { x: 0, y: 0, z: 0 }
            };
            state.peers[id] = peer;

            if (state.localStream) {
                var tracks = state.localStream.getAudioTracks();
                for (var i = 0; i < tracks.length; i++) {
                    pc.addTrack(tracks[i], state.localStream);
                }
            }

            pc.onicecandidate = function (event) {
                if (event.candidate) {
                    var msg = JSON.stringify({
                        peerId: id,
                        type: "ice",
                        payload: JSON.stringify(event.candidate)
                    });
                    SendMessage(state.objName, "OnWebRTCSignal", msg);
                }
            };

            pc.ontrack = function (event) {
                var remoteStream = (event.streams && event.streams[0]) ? event.streams[0] : new MediaStream([event.track]);
                if (state.audioCtx && state.audioCtx.state === "suspended") {
                    state.audioCtx.resume();
                }

                // Chromium requires attaching remote WebRTC MediaStreams to a muted <audio> element
                // before MediaStreamAudioSourceNode will output audio to Web Audio API.
                if (!peer.audioEl) {
                    var audioEl = document.createElement("audio");
                    audioEl.autoplay = true;
                    audioEl.muted = true;
                    audioEl.playsInline = true;
                    audioEl.srcObject = remoteStream;
                    audioEl.style.display = "none";
                    document.body.appendChild(audioEl);
                    var playPromise = audioEl.play();
                    if (playPromise && typeof playPromise.catch === "function") {
                        playPromise.catch(function () {});
                    }
                    peer.audioEl = audioEl;
                } else {
                    peer.audioEl.srcObject = remoteStream;
                }

                if (peer.sourceNode) {
                    try { peer.sourceNode.disconnect(); } catch (e) {}
                }
                if (peer.pannerNode) {
                    try { peer.pannerNode.disconnect(); } catch (e) {}
                }
                if (peer.gainNode) {
                    try { peer.gainNode.disconnect(); } catch (e) {}
                }

                var ctx = state.audioCtx;
                var source = ctx.createMediaStreamSource(remoteStream);
                var panner = ctx.createPanner();
                panner.panningModel = "HRTF";
                panner.distanceModel = "inverse";
                panner.refDistance = state.conversationalDist;
                panner.maxDistance = state.audibleDist;
                panner.rolloffFactor = state.rolloffFactor;
                panner.coneInnerAngle = 360;
                panner.coneOuterAngle = 360;
                panner.coneOuterGain = 0;

                var gain = ctx.createGain();
                gain.gain.value = 1.0;

                source.connect(panner);
                panner.connect(gain);
                gain.connect(ctx.destination);

                peer.sourceNode = source;
                peer.pannerNode = panner;
                peer.gainNode = gain;
            };

            pc.onconnectionstatechange = function () {
                if (pc.connectionState === "failed") {
                    console.warn("[WebRTCVoice] Peer connection failed for peer " + id);
                }
            };

            return peer;
        };

        // Store factory helper on state so HandleSignal can share it cleanly.
        state.getOrCreatePeer = getOrCreatePeer;
        state.tuneOpusSdp = tuneOpusSdp;

        var peer = getOrCreatePeer(peerId);
        peer.pc.createOffer({ offerToReceiveAudio: true, offerToReceiveVideo: false })
            .then(function (offer) {
                offer.sdp = tuneOpusSdp(offer.sdp);
                return peer.pc.setLocalDescription(offer);
            })
            .then(function () {
                var msg = JSON.stringify({
                    peerId: peerId,
                    type: "offer",
                    payload: peer.pc.localDescription.sdp
                });
                SendMessage(state.objName, "OnWebRTCSignal", msg);
            })
            .catch(function (err) {
                console.warn("[WebRTCVoice] createOffer error for peer " + peerId + ":", err);
            });
    },

    WebRTCVoice_HandleSignal: function (peerIdPtr, typePtr, payloadPtr) {
        var state = window._vastWebRTCVoice;
        if (!state || !state.initialized) return;

        var peerId = UTF8ToString(peerIdPtr);
        var signalType = UTF8ToString(typePtr);
        var payload = UTF8ToString(payloadPtr);

        var tuneOpusSdp = state.tuneOpusSdp || function (sdp) {
            if (!sdp) return sdp;
            return sdp.replace(/(a=fmtp:\d+\s+[^\r\n]*)/g, function (match) {
                var updated = match;
                if (updated.indexOf("useinbandfec=") === -1) {
                    updated += ";useinbandfec=1";
                }
                if (updated.indexOf("maxaveragebitrate=") === -1) {
                    updated += ";maxaveragebitrate=64000";
                }
                return updated;
            });
        };

        var getOrCreatePeer = state.getOrCreatePeer || function (id) {
            if (state.peers[id]) return state.peers[id];

            var pc = new RTCPeerConnection({ iceServers: state.iceServers });
            var peer = {
                id: id,
                pc: pc,
                pendingCandidates: [],
                audioEl: null,
                sourceNode: null,
                pannerNode: null,
                gainNode: null,
                lastPos: { x: 0, y: 0, z: 0 }
            };
            state.peers[id] = peer;

            if (state.localStream) {
                var tracks = state.localStream.getAudioTracks();
                for (var i = 0; i < tracks.length; i++) {
                    pc.addTrack(tracks[i], state.localStream);
                }
            }

            pc.onicecandidate = function (event) {
                if (event.candidate) {
                    var msg = JSON.stringify({
                        peerId: id,
                        type: "ice",
                        payload: JSON.stringify(event.candidate)
                    });
                    SendMessage(state.objName, "OnWebRTCSignal", msg);
                }
            };

            pc.ontrack = function (event) {
                var remoteStream = (event.streams && event.streams[0]) ? event.streams[0] : new MediaStream([event.track]);
                if (state.audioCtx && state.audioCtx.state === "suspended") {
                    state.audioCtx.resume();
                }

                if (!peer.audioEl) {
                    var audioEl = document.createElement("audio");
                    audioEl.autoplay = true;
                    audioEl.muted = true;
                    audioEl.playsInline = true;
                    audioEl.srcObject = remoteStream;
                    audioEl.style.display = "none";
                    document.body.appendChild(audioEl);
                    var playPromise = audioEl.play();
                    if (playPromise && typeof playPromise.catch === "function") {
                        playPromise.catch(function () {});
                    }
                    peer.audioEl = audioEl;
                } else {
                    peer.audioEl.srcObject = remoteStream;
                }

                if (peer.sourceNode) {
                    try { peer.sourceNode.disconnect(); } catch (e) {}
                }
                if (peer.pannerNode) {
                    try { peer.pannerNode.disconnect(); } catch (e) {}
                }
                if (peer.gainNode) {
                    try { peer.gainNode.disconnect(); } catch (e) {}
                }

                var ctx = state.audioCtx;
                var source = ctx.createMediaStreamSource(remoteStream);
                var panner = ctx.createPanner();
                panner.panningModel = "HRTF";
                panner.distanceModel = "inverse";
                panner.refDistance = state.conversationalDist;
                panner.maxDistance = state.audibleDist;
                panner.rolloffFactor = state.rolloffFactor;
                panner.coneInnerAngle = 360;
                panner.coneOuterAngle = 360;
                panner.coneOuterGain = 0;

                var gain = ctx.createGain();
                gain.gain.value = 1.0;

                source.connect(panner);
                panner.connect(gain);
                gain.connect(ctx.destination);

                peer.sourceNode = source;
                peer.pannerNode = panner;
                peer.gainNode = gain;
            };

            return peer;
        };

        var flushPendingIce = function (peer) {
            if (!peer.pendingCandidates || peer.pendingCandidates.length === 0) return;
            var list = peer.pendingCandidates;
            peer.pendingCandidates = [];
            for (var i = 0; i < list.length; i++) {
                peer.pc.addIceCandidate(list[i]).catch(function () {});
            }
        };

        var peer = getOrCreatePeer(peerId);

        if (signalType === "offer") {
            peer.pc.setRemoteDescription(new RTCSessionDescription({ type: "offer", sdp: payload }))
                .then(function () {
                    flushPendingIce(peer);
                    return peer.pc.createAnswer();
                })
                .then(function (answer) {
                    answer.sdp = tuneOpusSdp(answer.sdp);
                    return peer.pc.setLocalDescription(answer);
                })
                .then(function () {
                    var msg = JSON.stringify({
                        peerId: peerId,
                        type: "answer",
                        payload: peer.pc.localDescription.sdp
                    });
                    SendMessage(state.objName, "OnWebRTCSignal", msg);
                })
                .catch(function (err) {
                    console.warn("[WebRTCVoice] handle offer error for peer " + peerId + ":", err);
                });
        } else if (signalType === "answer") {
            peer.pc.setRemoteDescription(new RTCSessionDescription({ type: "answer", sdp: payload }))
                .then(function () {
                    flushPendingIce(peer);
                })
                .catch(function (err) {
                    console.warn("[WebRTCVoice] handle answer error for peer " + peerId + ":", err);
                });
        } else if (signalType === "ice") {
            try {
                var candidate = new RTCIceCandidate(JSON.parse(payload));
                if (peer.pc.remoteDescription && peer.pc.remoteDescription.type) {
                    peer.pc.addIceCandidate(candidate).catch(function () {});
                } else {
                    peer.pendingCandidates.push(candidate);
                }
            } catch (err) {
                console.warn("[WebRTCVoice] handle ICE error for peer " + peerId + ":", err);
            }
        }
    },

    WebRTCVoice_RemovePeer: function (peerIdPtr) {
        var state = window._vastWebRTCVoice;
        if (!state || !state.peers) return;

        var peerId = UTF8ToString(peerIdPtr);
        var peer = state.peers[peerId];
        if (!peer) return;

        try { if (peer.sourceNode) peer.sourceNode.disconnect(); } catch (e) {}
        try { if (peer.pannerNode) peer.pannerNode.disconnect(); } catch (e) {}
        try { if (peer.gainNode) peer.gainNode.disconnect(); } catch (e) {}
        try {
            if (peer.audioEl) {
                peer.audioEl.pause();
                peer.audioEl.srcObject = null;
                if (peer.audioEl.parentNode) peer.audioEl.parentNode.removeChild(peer.audioEl);
            }
        } catch (e) {}
        try { if (peer.pc) peer.pc.close(); } catch (e) {}

        delete state.peers[peerId];
    },

    WebRTCVoice_SetMuted: function (mutedInt) {
        var state = window._vastWebRTCVoice;
        if (!state) return;

        state.muted = mutedInt !== 0;
        if (state.localStream) {
            var tracks = state.localStream.getAudioTracks();
            for (var i = 0; i < tracks.length; i++) {
                tracks[i].enabled = !state.muted;
            }
        }
    },

    WebRTCVoice_GetMicLevel: function () {
        var state = window._vastWebRTCVoice;
        if (!state || !state.initialized || state.muted || !state.analyser) return 0;

        var analyser = state.analyser;
        var samples = new Uint8Array(analyser.fftSize);
        analyser.getByteTimeDomainData(samples);

        var sum = 0;
        for (var i = 0; i < samples.length; i++) {
            var value = (samples[i] - 128) / 128;
            sum += value * value;
        }
        return Math.sqrt(sum / samples.length);
    },

    WebRTCVoice_SetListenerPosition: function (px, py, pz, fx, fy, fz, ux, uy, uz) {
        var state = window._vastWebRTCVoice;
        if (!state || !state.initialized || !state.audioCtx) return;

        state.listenerPos.x = px;
        state.listenerPos.y = py;
        state.listenerPos.z = pz;

        var ctx = state.audioCtx;
        var listener = ctx.listener;
        var now = ctx.currentTime;
        var tau = 0.05;

        // Convert Unity left-handed (X right, Y up, Z forward) to Web Audio right-handed (Z negated).
        if (listener.positionX) {
            listener.positionX.setTargetAtTime(px, now, tau);
            listener.positionY.setTargetAtTime(py, now, tau);
            listener.positionZ.setTargetAtTime(-pz, now, tau);
            listener.forwardX.setTargetAtTime(fx, now, tau);
            listener.forwardY.setTargetAtTime(fy, now, tau);
            listener.forwardZ.setTargetAtTime(-fz, now, tau);
            listener.upX.setTargetAtTime(ux, now, tau);
            listener.upY.setTargetAtTime(uy, now, tau);
            listener.upZ.setTargetAtTime(-uz, now, tau);
        } else if (listener.setPosition) {
            listener.setPosition(px, py, -pz);
            listener.setOrientation(fx, fy, -fz, ux, uy, -uz);
        }
    },

    WebRTCVoice_SetPeerPosition: function (peerIdPtr, px, py, pz) {
        var state = window._vastWebRTCVoice;
        if (!state || !state.initialized || !state.audioCtx || !state.peers) return;

        var peerId = UTF8ToString(peerIdPtr);
        var peer = state.peers[peerId];
        if (!peer || !peer.pannerNode) return;

        var ctx = state.audioCtx;
        var now = ctx.currentTime;
        var tau = 0.05;

        if (peer.pannerNode.positionX) {
            peer.pannerNode.positionX.setTargetAtTime(px, now, tau);
            peer.pannerNode.positionY.setTargetAtTime(py, now, tau);
            peer.pannerNode.positionZ.setTargetAtTime(-pz, now, tau);
        } else if (peer.pannerNode.setPosition) {
            peer.pannerNode.setPosition(px, py, -pz);
        }

        // Smoothly fade to true silence near audibleDist since Web Audio's 'inverse' model never reaches 0.
        if (peer.gainNode) {
            var dx = px - state.listenerPos.x;
            var dy = py - state.listenerPos.y;
            var dz = pz - state.listenerPos.z;
            var dist = Math.sqrt(dx * dx + dy * dy + dz * dz);
            var maxDist = state.audibleDist;
            var fadeStart = maxDist * 0.85;
            var gainVal = 1.0;
            if (dist >= maxDist) {
                gainVal = 0.0;
            } else if (dist > fadeStart && maxDist > fadeStart) {
                gainVal = 1.0 - (dist - fadeStart) / (maxDist - fadeStart);
            }
            peer.gainNode.gain.setTargetAtTime(gainVal, now, tau);
        }
    },

    WebRTCVoice_Shutdown: function () {
        var state = window._vastWebRTCVoice;
        if (!state) return;

        if (state.peers) {
            var ids = Object.keys(state.peers);
            for (var i = 0; i < ids.length; i++) {
                var peer = state.peers[ids[i]];
                if (!peer) continue;
                try { if (peer.sourceNode) peer.sourceNode.disconnect(); } catch (e) {}
                try { if (peer.pannerNode) peer.pannerNode.disconnect(); } catch (e) {}
                try { if (peer.gainNode) peer.gainNode.disconnect(); } catch (e) {}
                try {
                    if (peer.audioEl) {
                        peer.audioEl.pause();
                        peer.audioEl.srcObject = null;
                        if (peer.audioEl.parentNode) peer.audioEl.parentNode.removeChild(peer.audioEl);
                    }
                } catch (e) {}
                try { if (peer.pc) peer.pc.close(); } catch (e) {}
            }
        }

        if (state.localStream) {
            var tracks = state.localStream.getTracks();
            for (var j = 0; j < tracks.length; j++) {
                try { tracks[j].stop(); } catch (e) {}
            }
        }

        if (state.audioCtx) {
            try { state.audioCtx.close(); } catch (e) {}
        }

        window._vastWebRTCVoice = null;
    }
});
