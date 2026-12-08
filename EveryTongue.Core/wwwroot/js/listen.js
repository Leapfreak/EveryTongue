/* Every Tongue — /listen: the audio broadcast for listeners (AUDIO_BROADCAST_PLAN.md).
   Live audio only, like opening a live stream with no video: one very large
   Play/Stop button (headphones cannot be detected, so the safety is an instant,
   obvious stop), a 2 s fade-in, the screen kept on, LIVE badge + "Back to live",
   and personal hearing controls kept on the phone.
   Audio path: WS /ws/listen (PCM16 frames) → listen-worklet.js (adaptive jitter
   buffer) → boost → bass cut → clarity → compression → balance → volume → fade
   → limiter → speakers. The limiter keeps a boost from ever clipping.
   ES6 is fine here (AudioWorklet needs a modern browser anyway). */

(function () {
    "use strict";

    // ── Localization: inline English + /api/locale overlay (web.* keys) ──
    const LT = {
        lsnTitle: "Listen live", lsnDefaultName: "Live audio", lsnLive: "LIVE",
        lsnHint: "In the auditorium, use headphones or your hearing aids.",
        lsnListen: "Listen", lsnStop: "Stop", lsnVolume: "Volume", lsnBackToLive: "Back to live",
        lsnHearing: "Hearing settings", lsnPresetNormal: "Normal", lsnPresetClear: "Clearer speech",
        lsnPresetLoud: "More volume", lsnBoost: "Boost", lsnClarity: "Clarity", lsnBassCut: "Bass cut",
        lsnBalance: "Balance", lsnCompression: "Even out loud and soft sounds",
        lsnHearingSaved: "These settings are kept on this phone.",
        lsnWiredHint: "Bluetooth adds a short delay. If you lip-read, wired headphones are best.",
        lsnLobby: "Subtitles and translation", lsnOff: "Off", lsnLeft: "L", lsnRight: "R",
        lsnUnreachable: "Cannot reach the server. Trying again…",
        lsnNotOn: "The audio broadcast is not on at the moment.",
        lsnReconnecting: "Connection lost. Reconnecting…",
        lsnNoSound: "Connected — no sound is being sent at the moment.",
        lsnUnsupported: "This browser cannot play the broadcast. Please update it or use another browser.",
        lsnSameDevice: "The broadcast sound comes from this device, so it cannot play here: it would feed back into the broadcast and squeal. Please listen on another phone."
    };
    function t(k) { return LT[k] || k; }
    function applyI18n() {
        document.querySelectorAll("[data-i18n]").forEach(el => {
            const v = LT[el.getAttribute("data-i18n")];
            if (v) el.textContent = v;
        });
        document.title = t("lsnTitle");
    }
    try {
        const lang = (navigator.language || "").split("-")[0].toLowerCase();
        fetch("/api/locale" + (lang ? "?lang=" + encodeURIComponent(lang) : ""))
            .then(r => r.json()).then(data => {
                for (const k in data) { if (Object.prototype.hasOwnProperty.call(data, k)) LT[k] = data[k]; }
                applyI18n();
                renderAll();
            }).catch(() => { });
    } catch (e) { /* English defaults remain */ }
    applyI18n();

    const $ = id => document.getElementById(id);

    // ── State ──
    let info = null;              // last /api/broadcast
    let reachable = true;
    let ctx = null, worklet = null, nodes = null, ws = null;
    let playing = false, connected = false, reconnectDelay = 500, reconnectTimer = null;
    let startedAt = 0, lastFrameAt = 0, lastSeq = -1, gaps = 0;
    let stats = { bufferedMs: 0, targetMs: 0, playing: false, underruns: 0, skips: 0, consumed: 0 };
    let wakeLock = null;
    let errorText = "";           // shown until the next Play (renderAll must not wipe it)
    let rxFrames = 0, rxPeak = 0; // this listening session (reported once, at Stop)
    // Delay measurement: pings answered by the server THROUGH this phone's audio queue,
    // so half the round trip = network + any server-side backlog.
    let pingTimer = null, delayReportTimer = null, rtts = [], lastQueued = 0;
    function median(a) { const b = a.slice().sort((x, y) => x - y); return b.length ? b[b.length >> 1] : NaN; }
    function delayReport(label) {
        const rtt = median(rtts), rttMin = rtts.length ? Math.min.apply(null, rtts) : NaN;
        const net = rtt / 2;
        const outMs = ctx ? ((ctx.baseLatency || 0) + (ctx.outputLatency || 0)) * 1000 : NaN;
        const total = net + stats.bufferedMs + outMs;
        slog("delay (" + label + "): network+server ≈ " + Math.round(net) + " ms (round trip median " + Math.round(rtt) +
             " ms, min " + Math.round(rttMin) + " ms, " + rtts.length + " pings; server backlog at last ping " + lastQueued * 10 + " ms)" +
             ", phone buffer " + stats.bufferedMs + " ms (target " + stats.targetMs + " ms, min setting " + (info ? info.jitterMinMs : "?") + " ms)" +
             ", phone audio output ≈ " + Math.round(outMs) + " ms (base " + (ctx ? ctx.baseLatency : "?") + " s + output " + (ctx ? ctx.outputLatency : "?") + " s)" +
             ", total ≈ " + Math.round(total) + " ms; underruns=" + stats.underruns + " skips=" + stats.skips);
    }
    function startPings() {
        if (pingTimer) return;
        pingTimer = setInterval(() => {
            if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type: "ping", t: performance.now() }));
        }, 2000);
    }
    function stopPings() {
        clearInterval(pingTimer); pingTimer = null;
        clearTimeout(delayReportTimer); delayReportTimer = null;
    }
    // Diagnostics into the SERVER log (SLOG pattern — never ask for browser dev tools).
    function slog(msg) {
        try { fetch("/api/broadcast/client-log", { method: "POST", headers: { "Content-Type": "text/plain" }, body: String(msg).slice(0, 400) }).catch(() => { }); }
        catch (e) { /* diagnostics only */ }
    }
    // Test hook (tools/verify-listen-page.js): read-only view of the player state.
    window.__listen = { get stats() { return stats; }, get playing() { return playing; },
                        get connected() { return connected; }, get gaps() { return gaps; },
                        get ctxState() { return ctx ? ctx.state : "none"; },
                        get fadeGain() { return nodes ? nodes.fade.gain.value : -1; } };

    // ── Hearing settings (per phone) ──
    const PRESETS = {
        normal: { boost: 0, clarity: 0, bass: 0, balance: 0, compress: false },
        clear: { boost: 3, clarity: 6, bass: 200, balance: 0, compress: true },
        loud: { boost: 9, clarity: 3, bass: 100, balance: 0, compress: true }
    };
    let hearing = Object.assign({}, PRESETS.normal);
    let volume = 1;
    try {
        const saved = JSON.parse(localStorage.getItem("listenHearing") || "null");
        if (saved) hearing = Object.assign(hearing, saved);
        const v = parseFloat(localStorage.getItem("listenVolume"));
        if (!isNaN(v)) volume = Math.min(1, Math.max(0, v));
    } catch (e) { /* defaults */ }

    function saveHearing() {
        try {
            localStorage.setItem("listenHearing", JSON.stringify(hearing));
            localStorage.setItem("listenVolume", String(volume));
        } catch (e) { /* private mode: not kept */ }
    }

    function renderHearing() {
        $("hBoost").value = hearing.boost;
        $("hClarity").value = hearing.clarity;
        $("hBass").value = hearing.bass;
        $("hBalance").value = Math.round(hearing.balance * 100);
        $("hCompress").checked = !!hearing.compress;
        $("hBoostVal").textContent = "+" + hearing.boost + " dB";
        $("hClarityVal").textContent = "+" + hearing.clarity + " dB";
        $("hBassVal").textContent = hearing.bass > 0 ? hearing.bass + " Hz" : t("lsnOff");
        const b = Math.round(hearing.balance * 100);
        $("hBalanceVal").textContent = b === 0 ? "0" : (b < 0 ? t("lsnLeft") + " " + (-b) : t("lsnRight") + " " + b);
        $("volume").value = Math.round(volume * 100);
    }

    function applyHearing() {
        if (!nodes) return;
        const now = ctx.currentTime;
        nodes.boost.gain.setTargetAtTime(Math.pow(10, hearing.boost / 20), now, 0.02);
        nodes.bass.frequency.setTargetAtTime(hearing.bass > 0 ? hearing.bass : 10, now, 0.02);
        nodes.clarity.gain.setTargetAtTime(hearing.clarity, now, 0.02);
        nodes.comp.ratio.setTargetAtTime(hearing.compress ? 4 : 1, now, 0.02);
        if (nodes.pan) nodes.pan.pan.setTargetAtTime(hearing.balance, now, 0.02);
        nodes.volume.gain.setTargetAtTime(volume, now, 0.02);
    }

    function onHearingInput() {
        hearing.boost = parseInt($("hBoost").value, 10) || 0;
        hearing.clarity = parseInt($("hClarity").value, 10) || 0;
        hearing.bass = parseInt($("hBass").value, 10) || 0;
        hearing.balance = (parseInt($("hBalance").value, 10) || 0) / 100;
        hearing.compress = $("hCompress").checked;
        saveHearing(); renderHearing(); applyHearing();
    }
    ["hBoost", "hClarity", "hBass", "hBalance", "hCompress"].forEach(id => $(id).addEventListener("input", onHearingInput));
    $("hCompress").addEventListener("change", onHearingInput);
    document.querySelectorAll("[data-preset]").forEach(b => b.addEventListener("click", () => {
        hearing = Object.assign({}, PRESETS[b.getAttribute("data-preset")]);
        saveHearing(); renderHearing(); applyHearing();
    }));
    $("volume").addEventListener("input", () => {
        volume = (parseInt($("volume").value, 10) || 0) / 100;
        saveHearing(); applyHearing();
    });

    // ── Broadcast info / availability ──
    function loadInfo() {
        return fetch("/api/broadcast", { cache: "no-store" })
            .then(r => r.json())
            .then(j => { info = j; reachable = true; renderAll(); })
            .catch(() => { reachable = false; renderAll(); });
    }
    function pollInfo() {
        // Waiting page: retry until the server answers / the broadcast is on.
        loadInfo().then(() => setTimeout(pollInfo, (!reachable || !info || !info.available) ? 3000 : 15000));
    }

    function renderAll() {
        const notice = $("notice"), player = $("player");
        if (!reachable && !playing) {
            notice.textContent = t("lsnUnreachable");
            notice.style.display = ""; player.style.display = "none";
        } else if (info && !info.available && !playing) {
            notice.textContent = t("lsnNotOn");
            notice.style.display = ""; player.style.display = "none";
        } else if (info) {
            notice.style.display = "none"; player.style.display = "flex";
        }
        $("bcName").textContent = (info && info.name) ? info.name : t("lsnDefaultName");
        const btn = $("playBtn");
        btn.classList.toggle("playing", playing);
        $("playIcon").textContent = playing ? "■" : "▶";
        $("playLabel").textContent = playing ? t("lsnStop") : t("lsnListen");
        renderHearing();
        renderStatus();
    }

    function atLiveEdge() {
        return playing && connected && stats.playing && stats.bufferedMs <= stats.targetMs + 80;
    }

    function renderStatus() {
        $("liveBadge").classList.toggle("live", atLiveEdge());
        let s = playing ? "" : errorText;
        if (playing && !connected) s = t("lsnReconnecting");
        else if (playing && connected && Date.now() - lastFrameAt > 2000) s = t("lsnNoSound");
        $("status").textContent = s;
        $("liveBtn").style.display = (playing && connected && stats.playing && !atLiveEdge()) ? "block" : "none";
        if (playing && startedAt) {
            const sec = Math.floor((Date.now() - startedAt) / 1000);
            const h = Math.floor(sec / 3600), m = Math.floor(sec / 60) % 60, ss = sec % 60;
            $("elapsed").textContent = (h ? h + ":" + String(m).padStart(2, "0") : m) + ":" + String(ss).padStart(2, "0");
        } else {
            $("elapsed").textContent = "";
        }
    }
    setInterval(renderStatus, 500);

    // ── Wake lock: keep the screen on while listening (iPhones stop audio otherwise) ──
    function acquireWakeLock() {
        if (!playing || !window.isSecureContext || !("wakeLock" in navigator) || wakeLock) return;
        navigator.wakeLock.request("screen").then(lock => {
            wakeLock = lock;
            lock.addEventListener("release", () => { wakeLock = null; });
        }).catch(() => { /* not allowed: normal auto-lock stays */ });
    }
    document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible") acquireWakeLock();
    });

    // ── Audio graph ──
    async function buildAudio() {
        const AC = window.AudioContext || window.webkitAudioContext;
        if (!AC || !window.AudioWorkletNode) throw new Error("unsupported");
        try { ctx = new AC({ latencyHint: "interactive", sampleRate: 48000 }); }
        catch (e) { ctx = new AC({ latencyHint: "interactive" }); }
        // iOS 17+: play as media (ignores the silent switch, keeps playing with the screen dimmed).
        try { if (navigator.audioSession) navigator.audioSession.type = "playback"; } catch (e) { /* older iOS */ }
        await ctx.audioWorklet.addModule("/js/listen-worklet.js?v=2.19.0");
        worklet = new AudioWorkletNode(ctx, "broadcast-player", { numberOfInputs: 0, outputChannelCount: [2] });
        worklet.port.onmessage = e => { stats = e.data; };
        const boost = ctx.createGain();
        const bass = ctx.createBiquadFilter(); bass.type = "highpass"; bass.Q.value = 0.707;
        const clarity = ctx.createBiquadFilter(); clarity.type = "highshelf"; clarity.frequency.value = 3000;
        const comp = ctx.createDynamicsCompressor();
        comp.threshold.value = -30; comp.knee.value = 6; comp.attack.value = 0.005; comp.release.value = 0.2;
        const pan = ctx.createStereoPanner ? ctx.createStereoPanner() : null;
        const vol = ctx.createGain();
        const fade = ctx.createGain(); fade.gain.value = 0;
        const limiter = ctx.createDynamicsCompressor();
        limiter.threshold.value = -1; limiter.knee.value = 0; limiter.ratio.value = 20;
        limiter.attack.value = 0.001; limiter.release.value = 0.1;
        let chain = [worklet, boost, bass, clarity, comp];
        if (pan) chain.push(pan);
        chain = chain.concat([vol, fade, limiter, ctx.destination]);
        for (let i = 0; i < chain.length - 1; i++) chain[i].connect(chain[i + 1]);
        nodes = { boost, bass, clarity, comp, pan, volume: vol, fade };
        applyHearing();
        if (info) sendFormat(info);
    }

    function sendFormat(m) {
        if (worklet) worklet.port.postMessage({ type: "format", rate: m.sampleRate, minMs: m.jitterMinMs, maxMs: m.jitterMaxMs });
    }

    // ── Socket ──
    function connect() {
        clearTimeout(reconnectTimer);
        const proto = location.protocol === "https:" ? "wss:" : "ws:";
        const sock = new WebSocket(proto + "//" + location.host + "/ws/listen");
        sock.binaryType = "arraybuffer";
        ws = sock;
        sock.onopen = () => {
            slog("socket open (" + proto + ")");
            // Backoff is reset on the server's hello, not here: a socket that opens and is
            // closed straight away must keep backing off (500 ms → 5 s), not retry 2×/s.
            connected = true; lastSeq = -1;
            // No backlog after a reconnect: start from the live edge.
            if (worklet) worklet.port.postMessage({ type: "flush" });
            renderStatus();
        };
        sock.onmessage = e => {
            if (typeof e.data === "string") {
                let m; try { m = JSON.parse(e.data); } catch (x) { return; }
                if (m.type === "refused") {
                    // The server blocks a feedback loop: this device is the sound source.
                    slog("refused by the server: " + m.reason);
                    stop();
                    errorText = t("lsnSameDevice");
                    renderStatus();
                    return;
                }
                if (m.type === "pong") {
                    rtts.push(performance.now() - m.t);
                    if (rtts.length > 30) rtts.shift();
                    lastQueued = m.queued || 0;
                    return;
                }
                if (m.type === "hello") { reconnectDelay = 500; startPings(); }
                if (m.type === "hello" || m.type === "format" || m.type === "state") {
                    info = Object.assign(info || {}, m);
                    sendFormat(m);
                    renderAll();
                }
                return;
            }
            const buf = e.data;
            if (buf.byteLength < 6) return;
            const seq = new DataView(buf).getUint32(0, true);
            if (lastSeq >= 0 && seq !== ((lastSeq + 1) >>> 0)) gaps++;
            lastSeq = seq;
            lastFrameAt = Date.now();
            rxFrames++;
            const pcm = new Int16Array(buf, 4, (buf.byteLength - 4) >> 1);
            for (let i = 0; i < pcm.length; i++) { const a = pcm[i] < 0 ? -pcm[i] : pcm[i]; if (a > rxPeak) rxPeak = a; }
            if (worklet) worklet.port.postMessage({ type: "frame", buf: buf.slice(4) });
        };
        sock.onclose = ev => {
            if (ws !== sock) return;
            slog("socket closed code=" + ev.code + (ev.reason ? " reason=" + ev.reason : "") + (playing ? " (reconnecting)" : ""));
            connected = false; ws = null;
            if (playing) {
                reconnectTimer = setTimeout(connect, reconnectDelay);
                reconnectDelay = Math.min(5000, reconnectDelay * 2);
            }
            renderStatus();
        };
        sock.onerror = () => { /* onclose follows */ };
    }

    // ── Play / Stop ──
    async function play() {
        playing = true; startedAt = Date.now(); lastFrameAt = Date.now(); gaps = 0; errorText = "";
        rxFrames = 0; rxPeak = 0; rtts = [];
        renderAll();
        slog("Play pressed: secure=" + window.isSecureContext + " AudioContext=" + !!(window.AudioContext || window.webkitAudioContext) +
             " AudioWorkletNode=" + !!window.AudioWorkletNode + " ua=" + navigator.userAgent);
        try {
            if (!ctx) await buildAudio();
            if (ctx.state !== "running") await ctx.resume();
        } catch (e) {
            playing = false;
            slog("audio start FAILED: " + (e && e.name) + ": " + (e && e.message) + " ctxState=" + (ctx ? ctx.state : "none"));
            errorText = t("lsnUnsupported");
            renderAll();
            return;
        }
        slog("audio started: ctxState=" + ctx.state + " ctxRate=" + ctx.sampleRate + " baseLatency=" + ctx.baseLatency);
        // Quiet start: 2 s fade-in.
        const g = nodes.fade.gain, now = ctx.currentTime;
        g.cancelScheduledValues(now); g.setValueAtTime(0, now); g.linearRampToValueAtTime(1, now + 2);
        connect();
        acquireWakeLock();
        delayReportTimer = setTimeout(() => { if (playing) delayReport("15 s after Play"); }, 15000);
    }

    function stop() {
        // Instant: silence first, then tear down. No fade-out, no confirmation.
        if (playing) {
            // One summary line per listening session (never a periodic report: many phones).
            const peakDb = rxPeak > 0 ? (20 * Math.log10(rxPeak / 32768)).toFixed(1) : "-inf";
            slog("stopped after " + Math.round((Date.now() - startedAt) / 1000) + " s: framesReceived=" + rxFrames +
                 " receivedPeak=" + peakDb + " dBFS gaps=" + gaps + " underruns=" + stats.underruns +
                 " ctxState=" + (ctx ? ctx.state : "none") + " vol=" + volume);
            delayReport("at Stop");
        }
        stopPings();
        playing = false;
        if (nodes) { const g = nodes.fade.gain; g.cancelScheduledValues(ctx.currentTime); g.value = 0; }
        clearTimeout(reconnectTimer);
        if (ws) { const s = ws; ws = null; try { s.close(); } catch (e) { /* closed */ } }
        connected = false;
        if (worklet) worklet.port.postMessage({ type: "flush" });
        if (ctx) ctx.suspend().catch(() => { });
        if (wakeLock) { wakeLock.release().catch(() => { }); wakeLock = null; }
        renderAll();
    }

    $("playBtn").addEventListener("click", () => { if (playing) stop(); else play(); });
    $("liveBtn").addEventListener("click", () => { if (worklet) worklet.port.postMessage({ type: "live" }); });

    renderAll();
    pollInfo();
})();
