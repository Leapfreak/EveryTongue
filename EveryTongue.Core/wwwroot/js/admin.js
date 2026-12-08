/* Every Tongue — Admin page
   The single home for ALL server administration (engines/keys/PIN/host code,
   conference templates, Bible downloads, raw config, log tail, Live remote).
   Extracted from app.js's settings overlay in the three-page IA restructure:
   admin = this page, volunteers = lobby.html, guests = QR deep links only.
   ES6 is fine here (same rule as lobby.js — app.js stays ES5 for old phones). */

(function () {
    "use strict";

    // ── Localization: inline English defaults + /api/locale overlay,
    //    UI language auto-detected from the browser (no language step). ──
    const LT = {
        admTitle: "Server Administration", admSub: "Every Tongue",
        admNt: "NT", admOt: "OT", admLogEmpty: "(empty)",
        admEnter: "Enter", admRefresh: "Refresh", admLive: "Live session",
        admBootstrap: "No admin PIN is set — anyone can open this page. Set a PIN below now.",
        admDefaultPin: "The admin PIN is still the default (1234) — change it below.",
        admQrPermanent: "Permanent — print this. It always joins the current room made from this template.",
        admQrBtn: "QR", admLoadFail: "Failed to load",
        adminPin: "PIN", adminBad: "Invalid PIN", cancel: "Cancel", checking: "Checking...",
        liveRun: "Live: RUNNING", stopped: "Status: STOPPED", noServer: "Unable to reach server",
        sending: "Sending...", cmdSent: " command sent", cmdFail: "Failed to send command",
        start: "Start", stop: "Stop", restart: "Restart", clear: "Clear", lbClose: "Close",
        autoDetect: "Auto Detect", noTranslation: "No translation",
        setTitle: "Server Settings",
        statTitle: "Status", statConnected: "Connected — server healthy",
        statDegraded: "Connected — service DEGRADED", statOffline: "NOT CONNECTED — server unreachable",
        statUptime: "up", statRooms: "active room(s)",
        setSttEngine: "Speech engine", setTransEngine: "Translation engine",
        setPivotLabel: "Weak-pair English pivot",
        setPivotHint: "Translates weak language pairs (e.g. Catalan→Swedish) via English. Applies immediately.",
        setPivotOff: "Off — always direct",
        setPivotAuto: "Auto — pivot weak pairs via English (recommended)",
        setPivotAlways: "Always — pivot every non-English pair",
        setKeysStt: "Speech API keys", setKeysTrans: "Translation API keys",
        setKeySet: "•••• configured — leave blank to keep", setKeyEmpty: "not set — paste key",
        setPinLabel: "Admin PIN", setPinNew: "choose a PIN",
        setPinRequired: "Set an admin PIN to secure the server first",
        setCreatorLabel: "Host tools code",
        setCreatorHint: "Volunteers enter this in the lobby to create rooms. Empty = anyone can create. Enter \"-\" to clear.",
        setCreatorEmpty: "not set — room creation is open",
        setSave: "Save", setSaved: "Saved ✓", setViewLog: "View server log", setBadPin: "Not authorized",
        setTplsBtn: "Conference templates", setTplsNew: "New template", setTplsNone: "No templates yet.",
        setTplsEdit: "Edit", setTplsDelete: "Delete", setTplsDeleteConfirm: "Delete this template?",
        setTplsName: "Name", setTplsHostCode: "Hosting code (volunteers enter this to start the room)",
        setTplsSourceLang: "Speaker language", setTplsAudio: "Microphone",
        setTplsAudioWeb: "Web mic (browser broadcast)", setTplsAudioWebRaw: "Web mic, raw (PA/line feed)",
        setTplsAudioLocal: "Local device (server machine)",
        setTplsVisibility: "Room visibility", setTplsPublic: "Public (listed in lobby)",
        setTplsPrivate: "Private (QR/link only)", setTplsOffered: "Offered languages",
        setTplsAutoClose: "Close the room automatically after (hours)",
        setTplsAutoCloseHint: "0 = never: the room stays open until the host ends it.",
        setTplsOfferedHint: "Comma-separated FLORES codes, e.g. spa_Latn, eng_Latn, cat_Latn. Empty = listeners can pick any language.",
        setTplsServerDefault: "(server default)", setTplsNameReq: "Name and hosting code are required",
        setBiblesBtn: "Bibles (download)",
        setBiblesHint: "Freely-redistributable Bibles from eBible.org. Copyrighted translations must be copied into the Bibles folder manually.",
        setBiblesSearch: "Search by language or name...", setBiblesInstalled: "installed",
        setBiblesDownload: "Download", setBiblesRetry: "Retry",
        setBiblesDownloading: "downloading", setBiblesConverting: "converting", setBiblesVerifying: "verifying",
        setBiblesTypeToSearch: "Type at least 2 letters to search the catalog. Installed Bibles are listed above.",
        setBiblesMore: "+{0} more — refine your search", setBiblesNone: "No matches.",
        setRawBtn: "Advanced: edit raw config",
        setRawHint: "The full server configuration (config.json). Engine, API key, PIN and host-code changes apply immediately; other changes apply after a restart.",
        setRawSave: "Save raw config", setRawInvalid: "Invalid JSON: ", setRawSaved: "Config saved ✓",
        setRawRestart: "Config saved ✓ — some changes apply after a restart", setRawLoadFail: "Failed to load config",
        setRawPinCleared: "Warning: admin PIN cleared — settings are now open",
        netError: "Network error",
        bcTitle: "Audio broadcast",
        bcHint: "Sends the sound to phones at /listen: for headphones and hearing aids, and for people outside the room. Not linked to rooms.",
        bcSource: "Source", bcSrcNone: "Off — no source", bcSrcSoundCard: "Sound card (this computer)",
        bcSrcWebMic: "Microphone of a phone or browser", bcSrcTestTone: "Test tone (beeps)",
        bcSrcComputerSound: "Sound playing on this computer",
        bcComputerSoundHint: "Sends whatever this computer plays through its Windows default output (a video, a recording). Listening on this computer is blocked: it would feed back and squeal.",
        bcDevice: "Input", bcDeviceDefault: "(Windows default input)",
        bcDeviceHint: "For the livestream mix, install NDI Tools and choose \"NDI Virtual Input\". A mixer aux with voice and music balanced for listeners works best.",
        bcName: "Name shown on phones", bcNamePh: "Live audio",
        bcStatusOff: "Off — choose a source to start the broadcast", bcStatusLive: "On",
        bcListeners: "{0} listening", bcReceiving: "sound received", bcNoSound: "no sound",
        bcCaptureError: "input error: {0}", bcListenLink: "Link for phones and intranet pages:",
        bcMeterIn: "In", bcMeterOut: "Out", bcMeterGr: "Compression",
        bcGuardActive: "Feedback guard: the sound is muted now (a phone speaker is near a microphone)",
        bcGuardFired: "Feedback guard muted the sound {0} time(s) since the server started",
        bcMonitor: "Listen on this device",
        bcPreset: "Preset", bcPresetSpeech: "Speech", bcPresetMusic: "Music",
        bcSavePreset: "Save as new preset", bcSavePresetPrompt: "Name of the new preset",
        bcResetPreset: "Reset to default", bcDeletePreset: "Delete preset", bcDeleteConfirm: "Delete this preset?",
        bcDialsHint: "Dials change the sound at once, for everyone listening. They are saved in the preset.",
        bcInputGain: "Input gain (dB)", bcHighPass: "Low cut (Hz, 0 = off)",
        bcGateThreshold: "Noise gate threshold (dB, -90 = off)", bcGateRelease: "Noise gate release (ms)",
        bcLowShelf: "Bass (dB)", bcPresence: "Presence — speech clarity (dB)", bcPresenceHz: "Presence frequency (Hz)",
        bcHighShelf: "Treble (dB)", bcCompThreshold: "Compressor threshold (dB)", bcCompRatio: "Compressor ratio (1 = off)",
        bcCompAttack: "Compressor attack (ms)", bcCompRelease: "Compressor release (ms)", bcCompMakeup: "Make-up gain (dB)",
        bcLimiter: "Limiter ceiling (dB)", bcFeedbackGuard: "Feedback guard (0 = off, 10 = most sensitive)",
        bcJitterMin: "Phone buffer, minimum (ms)", bcJitterMax: "Phone buffer, maximum (ms)",
        bcOutputRate: "Quality (sample rate)", bcRate16: "16 kHz — least Wi-Fi use", bcRate24: "24 kHz",
        bcRate48: "48 kHz — best sound",
        bcWebMicStart: "Send this device's microphone", bcWebMicStop: "Stop sending",
        bcWebMicSending: "Sending the microphone. Keep this page open.",
        bcWebMicReplaced: "Another device took over the microphone.",
        bcWebMicDenied: "Microphone permission was refused."
    };
    function t(k) { return LT[k] || k; }
    // Server errors carry a stable errorCode; map it to a localized web.err_*
    // key, falling back to the response's English .error text.
    function errT(r, fallbackKey) {
        if (r && r.errorCode && LT["err_" + r.errorCode]) return LT["err_" + r.errorCode];
        if (r && r.error) return r.error;
        return t(fallbackKey || "setBadPin");
    }
    function fmt(k, v) { return t(k).replace("{0}", v); }
    function esc(x) {
        return String(x).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
    }
    function applyI18n() {
        document.querySelectorAll("[data-i18n]").forEach(el => {
            const v = LT[el.getAttribute("data-i18n")];
            if (v) el.textContent = v;
        });
        document.querySelectorAll("[data-i18n-ph]").forEach(el => {
            const v = LT[el.getAttribute("data-i18n-ph")];
            if (v) el.placeholder = v;
        });
    }
    (function () {
        try {
            const nav = navigator.language || navigator.userLanguage || "";
            const lang = nav.split("-")[0].toLowerCase();
            fetch("/api/locale" + (lang ? "?lang=" + encodeURIComponent(lang) : ""))
                .then(r => r.json()).then(data => {
                    for (const k in data) { if (Object.prototype.hasOwnProperty.call(data, k)) LT[k] = data[k]; }
                    applyI18n();
                    document.title = t("admTitle");
                }).catch(() => { });
        } catch (e) { /* English defaults remain */ }
    })();
    applyI18n();
    document.title = t("admTitle");

    // ── State ──
    let pin = sessionStorage.getItem("adminPin") || "";
    let settings = null;           // last GET /api/settings payload
    let sttLanguages = null;       // /api/stt-languages
    const $ = id => document.getElementById(id);
    function msg(id, text, ok) {
        const el = $(id);
        if (!el) return;
        el.style.color = ok ? "#4f4" : "#f44";
        el.textContent = text;
    }
    function jsonOrStatus(r) {
        return r.json().catch(() => ({ ok: r.status >= 200 && r.status < 300 }));
    }
    function qpin() { return "pin=" + encodeURIComponent(pin); }

    // ── Login ──
    function tryLogin(candidate, silent) {
        return fetch("/api/settings?pin=" + encodeURIComponent(candidate))
            .then(r => r.json()).then(s => {
                if (s.error) {
                    if (!silent) msg("loginMsg", t("adminBad"));
                    return false;
                }
                pin = candidate;
                sessionStorage.setItem("adminPin", pin);
                sessionStorage.setItem("isAdmin", "true");
                settings = s;
                enterAdmin();
                return true;
            }).catch(() => { if (!silent) msg("loginMsg", t("netError")); return false; });
    }
    $("btnLogin").addEventListener("click", () => tryLogin($("loginPin").value, false));
    $("loginPin").addEventListener("keydown", e => { if (e.key === "Enter") tryLogin($("loginPin").value, false); });

    // Auto-enter: stored PIN, or bootstrap-open server (no PIN configured).
    tryLogin(pin, true).then(ok => { if (!ok && pin) { pin = ""; sessionStorage.removeItem("adminPin"); } });

    function enterAdmin() {
        $("loginCard").style.display = "none";
        $("adminBody").style.display = "";
        if (!settings.adminPinSet) {
            $("bootstrapWarn").style.display = "";
            $("bootstrapWarn").textContent = t("admBootstrap");
        }
        renderSettings();
        loadLiveCard();
        loadTemplates();
        loadSttLanguages();
    }

    // ── Live session remote (desktop head only) ──
    let livePoll = null;
    // ── Connection status card — the "am I connected" signal, on live plumbing ──
    function pollStatus() {
        fetch("/api/health").then(r => r.json()).then(h => {
            // /api/health reports {status:"healthy"|"degraded"} — h.overall never
            // existed, so the card showed DEGRADED even on a healthy server.
            const ok = h.status === "healthy";
            $("statLine").textContent = ok ? t("statConnected") : t("statDegraded");
            $("statLine").style.color = ok ? "#4f4" : "#fa0";
            // Room list is volunteer-gated; CreatorCodeOk accepts the admin PIN
            // as the code (higher privilege). Without it the 403 error object
            // rendered "undefined active room(s)".
            return fetch("/api/rooms?code=" + encodeURIComponent(pin)).then(r => r.json()).then(rooms => {
                const list = Array.isArray(rooms) ? rooms : (rooms && Array.isArray(rooms.rooms) ? rooms.rooms : null);
                $("statDetail").textContent = "v" + h.version + " · " + t("statUptime") + " " + h.uptime +
                    (list ? " · " + list.length + " " + t("statRooms") : "");
            }).catch(() => { $("statDetail").textContent = "v" + h.version + " · " + h.uptime; });
        }).catch(() => {
            $("statLine").textContent = t("statOffline");
            $("statLine").style.color = "#f44";
            $("statDetail").textContent = "";
        });
    }
    pollStatus();
    setInterval(pollStatus, 3000);

    function loadLiveCard() {
        fetch("/api/config").then(r => r.json()).then(cfg => {
            if (!cfg.hasLiveSession) return;
            const card = $("liveCard");
            card.style.display = "";
            card.addEventListener("toggle", () => {
                if (card.open) { pollLive(); livePoll = setInterval(pollLive, 3000); }
                else if (livePoll) { clearInterval(livePoll); livePoll = null; }
            });
        }).catch(() => { });
    }
    function pollLive() {
        fetch("/api/control?action=status").then(r => r.json()).then(d => {
            const el = $("liveStatus");
            if (d.live) { el.textContent = t("liveRun"); el.style.color = "#4f4"; }
            else { el.textContent = t("stopped"); el.style.color = "#f44"; }
        }).catch(() => { const el = $("liveStatus"); el.textContent = t("noServer"); el.style.color = "#888"; });
    }
    document.querySelectorAll("[data-live]").forEach(btn => {
        btn.addEventListener("click", () => {
            const action = btn.getAttribute("data-live");
            $("liveStatus").textContent = t("sending");
            fetch("/api/control?action=" + action + "&" + qpin()).then(r => r.json()).then(d => {
                $("liveStatus").textContent = d.error ? errT(d, "cmdFail") : (action + t("cmdSent"));
                setTimeout(pollLive, 800);
            }).catch(() => { $("liveStatus").textContent = t("cmdFail"); });
        });
    });

    // ── Server settings ──
    function renderSettings() {
        const s = settings;
        const fill = (selId, engines, current) => {
            const sel = $(selId);
            sel.innerHTML = "";
            engines.forEach(e => {
                const o = document.createElement("option");
                o.value = e.key; o.textContent = e.name;
                sel.appendChild(o);
            });
            sel.value = current;
        };
        fill("setStt", s.sttEngines, s.sttBackend);
        fill("setTrans", s.translationEngines, s.translationBackend);
        if (s.translationPivotMode) $("setPivot").value = s.translationPivotMode;

        const keys = (holderId, engines, attr, label) => {
            const holder = $(holderId);
            holder.innerHTML = "<label>" + esc(t(label)) + "</label>";
            engines.filter(e => e.requiresKey).forEach(e => {
                const l = document.createElement("label");
                l.textContent = e.name;
                l.style.cssText = "font-size:11px;margin-top:6px";
                const inp = document.createElement("input");
                inp.type = "password"; inp.autocomplete = "off";
                inp.setAttribute(attr, e.key);
                inp.placeholder = e.keySet ? t("setKeySet") : t("setKeyEmpty");
                inp.style.borderColor = e.keySet ? "#3a5" : "#444";
                holder.appendChild(l); holder.appendChild(inp);
            });
        };
        keys("keysStt", s.sttEngines, "data-stt-key", "setKeysStt");
        keys("keysTrans", s.translationEngines, "data-trans-key", "setKeysTrans");
        $("setNewPin").placeholder = s.adminPinSet ? t("setKeySet") : t("setPinNew");
        $("setCreatorCode").placeholder = s.creatorCodeSet ? t("setKeySet") : t("setCreatorEmpty");
    }
    $("btnSave").addEventListener("click", () => {
        const body = { pin: pin, sttBackend: $("setStt").value, translationBackend: $("setTrans").value, translationPivotMode: $("setPivot").value, sttKeys: {}, translationKeys: {} };
        document.querySelectorAll("input[data-stt-key]").forEach(i => { if (i.value) body.sttKeys[i.getAttribute("data-stt-key")] = i.value; });
        document.querySelectorAll("input[data-trans-key]").forEach(i => { if (i.value) body.translationKeys[i.getAttribute("data-trans-key")] = i.value; });
        const newPin = $("setNewPin").value;
        if (newPin) body.adminPin = newPin;
        const newCreator = $("setCreatorCode").value;
        if (newCreator) body.creatorCode = newCreator;
        if (!settings.adminPinSet && !newPin) { msg("setMsg", t("setPinRequired")); return; }
        fetch("/api/settings", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
            .then(jsonOrStatus).then(res => {
                if (!res.ok) { msg("setMsg", errT(res)); return; }
                msg("setMsg", t("setSaved"), true);
                if (newPin) { pin = newPin; sessionStorage.setItem("adminPin", pin); }
                // refresh the keySet/pinSet indicators
                fetch("/api/settings?" + qpin()).then(r => r.json()).then(s => {
                    if (!s.error) { settings = s; renderSettings(); $("bootstrapWarn").style.display = s.adminPinSet ? "none" : ""; }
                });
            }).catch(() => msg("setMsg", t("cmdFail")));
    });

    // ── Conference templates ──
    let tplData = null, tplEditingId = "";
    function loadSttLanguages() {
        fetch("/api/stt-languages").then(r => r.json()).then(ls => { sttLanguages = ls || []; fillTplLangs(); }).catch(() => { sttLanguages = []; });
    }
    function fillTplLangs(current) {
        const sel = $("tplLang");
        sel.innerHTML = "";
        const auto = document.createElement("option");
        auto.value = "auto"; auto.textContent = t("autoDetect");
        sel.appendChild(auto);
        (sttLanguages || []).forEach(L => {
            const o = document.createElement("option");
            o.value = L.code; o.textContent = L.name;
            sel.appendChild(o);
        });
        sel.value = current || "auto";
        if (!sel.value) sel.value = "auto";
    }
    function loadTemplates() {
        fetch("/api/settings/templates?" + qpin()).then(r => r.json()).then(res => {
            if (res.error) { $("tplList").innerHTML = '<div class="hint">' + esc(errT(res)) + "</div>"; return; }
            tplData = res.templates || [];
            renderTemplates();
        }).catch(() => { $("tplList").innerHTML = '<div class="hint">' + t("netError") + "</div>"; });
    }
    function renderTemplates() {
        const lst = $("tplList");
        if (!tplData || !tplData.length) { lst.innerHTML = '<div class="hint">' + t("setTplsNone") + "</div>"; return; }
        lst.innerHTML = tplData.map(tp => {
            const audio = tp.audioSource === "local" ? t("setTplsAudioLocal") : (tp.webMicRaw ? t("setTplsAudioWebRaw") : t("setTplsAudioWeb"));
            let sub = tp.sourceLanguage + " · " + audio;
            if (tp.offeredLanguages && tp.offeredLanguages.length) sub += " · " + tp.offeredLanguages.join(", ");
            return '<div class="row">' +
                '<div class="grow"><div class="title">' + esc(tp.name) + '</div><div class="sub">' + esc(sub) + "</div></div>" +
                '<button data-tpl-qr="' + esc(tp.id) + '" data-tpl-qr-name="' + esc(tp.name) + '">' + t("admQrBtn") + "</button>" +
                '<button data-tpl-edit="' + esc(tp.id) + '">' + t("setTplsEdit") + "</button>" +
                '<button class="outline" data-tpl-del="' + esc(tp.id) + '">' + t("setTplsDelete") + "</button>" +
                "</div>";
        }).join("");
    }
    function fillEngineSelect(selId, engines, current, withDefault) {
        const sel = $(selId);
        sel.innerHTML = "";
        if (withDefault) {
            const d = document.createElement("option");
            d.value = ""; d.textContent = t("setTplsServerDefault");
            sel.appendChild(d);
        }
        engines.forEach(e => {
            const o = document.createElement("option");
            o.value = e.key; o.textContent = e.name;
            sel.appendChild(o);
        });
        sel.value = current;
        if (!sel.value && !withDefault && engines.length) sel.selectedIndex = 0;
    }
    function showTplForm(tp) {
        tplEditingId = tp ? tp.id : "";
        $("tplName").value = tp ? tp.name : "";
        $("tplCode").value = tp ? tp.hostingCode : "";
        fillTplLangs(tp ? tp.sourceLanguage : "auto");
        fillEngineSelect("tplStt", settings.sttEngines, tp && tp.sttBackend ? tp.sttBackend : settings.sttBackend, false);
        fillEngineSelect("tplTrans", settings.translationEngines, tp ? (tp.translationBackend || "") : "", true);
        $("tplAudio").value = tp ? (tp.audioSource === "local" ? "local" : (tp.webMicRaw ? "webraw" : "web")) : "web";
        $("tplVis").value = tp ? tp.visibility : "public";
        $("tplAutoClose").value = tp && tp.autoCloseHours ? tp.autoCloseHours : 0;
        $("tplOffered").value = tp && tp.offeredLanguages ? tp.offeredLanguages.join(", ") : "";
        msg("tplMsg", "");
        $("tplForm").style.display = "";
    }
    $("btnTplNew").addEventListener("click", () => showTplForm(null));
    $("btnTplCancel").addEventListener("click", () => { $("tplForm").style.display = "none"; });
    $("tplList").addEventListener("click", ev => {
        const el = ev.target;
        const eid = el.getAttribute && el.getAttribute("data-tpl-edit");
        const did = el.getAttribute && el.getAttribute("data-tpl-del");
        const qid = el.getAttribute && el.getAttribute("data-tpl-qr");
        if (qid) { showTemplateQr(qid, el.getAttribute("data-tpl-qr-name") || ""); return; }
        if (eid) { const tp = tplData.find(x => x.id === eid); if (tp) showTplForm(tp); return; }
        if (did) {
            if (!window.confirm(t("setTplsDeleteConfirm"))) return;
            fetch("/api/settings/templates/delete", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin: pin, id: did }) })
                .then(r => r.json()).then(res => { if (res.ok) loadTemplates(); else msg("tplMsg", errT(res)); });
        }
    });
    $("btnTplSave").addEventListener("click", () => {
        const nm = $("tplName").value.trim(), code = $("tplCode").value.trim();
        if (!nm || !code) { msg("tplMsg", t("setTplsNameReq")); return; }
        const audio = $("tplAudio").value;
        const offered = $("tplOffered").value.split(",").map(x => x.trim()).filter(x => x);
        const body = {
            pin: pin, name: nm, hostingCode: code,
            sourceLanguage: $("tplLang").value,
            sttBackend: $("tplStt").value,
            translationBackend: $("tplTrans").value,
            audioSource: audio === "local" ? "local" : "web",
            webMicRaw: audio === "webraw",
            visibility: $("tplVis").value,
            autoCloseHours: Math.max(0, Math.min(48, parseInt($("tplAutoClose").value, 10) || 0)),
            offeredLanguages: offered
        };
        if (tplEditingId) body.id = tplEditingId;
        fetch("/api/settings/templates", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
            .then(jsonOrStatus).then(res => {
                if (res.ok) { $("tplForm").style.display = "none"; loadTemplates(); }
                else msg("tplMsg", errT(res));
            }).catch(() => msg("tplMsg", t("cmdFail")));
    });

    // Permanent (template-pointer) QR — the one the church prints once.
    function showTemplateQr(id, name) {
        $("qrTitle").textContent = name;
        $("qrImg").src = "/api/templates/" + encodeURIComponent(id) + "/qr";
        $("qrUrl").textContent = location.origin + "/index.html?join=" + id;
        $("qrOverlay").classList.add("visible");
    }
    $("btnQrClose").addEventListener("click", () => $("qrOverlay").classList.remove("visible"));

    // ── Bibles ──
    let bibData = null, bibPoll = null;
    function bibStopPoll() { if (bibPoll) { clearInterval(bibPoll); bibPoll = null; } }
    function bibHasActive() {
        if (!bibData || !bibData.states) return false;
        return Object.values(bibData.states).some(v => v === "downloading" || v === "converting" || v === "verifying");
    }
    $("bibCard").addEventListener("toggle", () => {
        if ($("bibCard").open) { $("bibList").innerHTML = '<div class="hint">' + t("checking") + "</div>"; bibLoad(); }
        else bibStopPoll();
    });
    $("bibSearch").addEventListener("input", renderBibles);
    function bibLoad() {
        fetch("/api/settings/bibles?" + qpin()).then(r => r.json()).then(b => {
            if (b.error) { $("bibList").innerHTML = '<div class="hint" style="color:#f44">' + esc(errT(b)) + "</div>"; bibStopPoll(); return; }
            bibData = b;
            renderBibles();
            if (bibHasActive()) { if (!bibPoll) bibPoll = setInterval(bibPollStates, 2500); }
            else bibStopPoll();
        }).catch(() => { $("bibList").innerHTML = '<div class="hint" style="color:#f44">' + t("netError") + "</div>"; });
    }
    function bibPollStates() {
        if (!$("bibCard").open) { bibStopPoll(); return; }
        fetch("/api/settings/bibles/status?" + qpin()).then(r => r.json()).then(st => {
            if (st.error || !bibData) { bibStopPoll(); return; }
            bibData.states = st.states || {};
            renderBibles();
            if (!bibHasActive()) { bibStopPoll(); bibLoad(); }
        }).catch(() => { });
    }
    function renderBibles() {
        if (!bibData) return;
        const stageTxt = { downloading: t("setBiblesDownloading"), converting: t("setBiblesConverting"), verifying: t("setBiblesVerifying") };
        const q = $("bibSearch").value.toLowerCase().trim();
        const rows = [];
        let total = 0;
        for (const c of bibData.catalog) {
            const st = (bibData.states && bibData.states[c.id]) || "";
            let show;
            if (q.length >= 2) {
                show = c.title.toLowerCase().includes(q) || c.langName.toLowerCase().includes(q) ||
                    c.lang.toLowerCase().includes(q) || c.id.toLowerCase().includes(q);
            } else show = c.installed || !!st;
            if (!show) continue;
            total++;
            if (rows.length >= 50) continue;
            const books = c.ot && c.nt ? "" : (c.nt ? " · " + t("admNt") : (c.ot ? " · " + t("admOt") : ""));
            const err = st.indexOf("error") === 0 ? st : "";
            let right;
            if (c.installed || st === "done") right = '<span style="color:#4f4;font-size:12px;white-space:nowrap">✓ ' + t("setBiblesInstalled") + "</span>";
            else if (stageTxt[st]) right = '<span style="color:#fa4;font-size:11px;white-space:nowrap">' + stageTxt[st] + "…</span>";
            else right = '<button data-bible-dl="' + esc(c.id) + '">' + (err ? t("setBiblesRetry") : t("setBiblesDownload")) + "</button>";
            rows.push('<div class="row"><div class="grow">' +
                '<div class="title">' + esc(c.title) + "</div>" +
                '<div class="sub">' + esc(c.langName) + " (" + esc(c.lang) + ")" + books + "</div>" +
                (err ? '<div class="err">' + esc(err) + "</div>" : "") +
                "</div>" + right + "</div>");
        }
        if (total > rows.length) rows.push('<div class="hint">' + fmt("setBiblesMore", total - rows.length) + "</div>");
        if (total === 0) rows.push('<div class="hint">' + (q.length >= 2 ? t("setBiblesNone") : t("setBiblesTypeToSearch")) + "</div>");
        $("bibList").innerHTML = rows.join("");
    }
    $("bibList").addEventListener("click", ev => {
        const el = ev.target;
        const id = el.getAttribute && el.getAttribute("data-bible-dl");
        if (!id) return;
        el.disabled = true;
        fetch("/api/settings/bibles/download", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin: pin, translationId: id }) })
            .then(r => r.json()).then(res => {
                if (res.error) { el.disabled = false; return; }
                if (!bibData.states) bibData.states = {};
                bibData.states[id] = "downloading";
                renderBibles();
                if (!bibPoll) bibPoll = setInterval(bibPollStates, 2500);
            }).catch(() => { el.disabled = false; });
    });

    // ── Raw config ──
    $("rawCard").addEventListener("toggle", () => {
        if (!$("rawCard").open) return;
        fetch("/api/settings/rawconfig?" + qpin()).then(r => r.json()).then(rc => {
            if (rc.error) { msg("rawMsg", errT(rc)); return; }
            $("rawText").value = rc.json || "";
        }).catch(() => msg("rawMsg", t("setRawLoadFail")));
    });
    $("btnRawSave").addEventListener("click", () => {
        const txt = $("rawText").value;
        try { JSON.parse(txt); } catch (e) { msg("rawMsg", t("setRawInvalid") + e.message); return; }
        fetch("/api/settings/rawconfig", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin: pin, json: txt }) })
            .then(jsonOrStatus).then(res => {
                if (!res.ok) { msg("rawMsg", errT(res)); return; }
                if (res.pinCleared) { msg("rawMsg", t("setRawPinCleared")); $("bootstrapWarn").style.display = ""; }
                else msg("rawMsg", res.needsRestart ? t("setRawRestart") : t("setRawSaved"), true);
            }).catch(() => msg("rawMsg", t("cmdFail")));
    });

    // ── Log tail ──
    function loadLog() {
        fetch("/api/settings/logtail?" + qpin()).then(r => r.json()).then(lg => {
            const pre = $("logView");
            pre.textContent = (lg.lines || []).join("\n") || t("admLogEmpty");
            pre.scrollTop = pre.scrollHeight;
        }).catch(() => { });
    }
    $("logCard").addEventListener("toggle", () => { if ($("logCard").open) loadLog(); });
    $("btnLogRefresh").addEventListener("click", loadLog);

    // ── Audio broadcast (/listen) ──
    // Source + presets + live dials + meters. Every change is POSTed at once and
    // applied live on the server; meters are polled only while the card is open
    // (polling keeps the capture running so the admin sees levels with no listener).
    const BC_DIALS = [
        ["inputGainDb", "bcInputGain", 1], ["highPassHz", "bcHighPass", 10],
        ["gateThresholdDb", "bcGateThreshold", 1], ["gateReleaseMs", "bcGateRelease", 10],
        ["lowShelfDb", "bcLowShelf", 1], ["presenceDb", "bcPresence", 1], ["presenceHz", "bcPresenceHz", 100],
        ["highShelfDb", "bcHighShelf", 1],
        ["compThresholdDb", "bcCompThreshold", 1], ["compRatio", "bcCompRatio", 0.5],
        ["compAttackMs", "bcCompAttack", 1], ["compReleaseMs", "bcCompRelease", 10], ["compMakeupDb", "bcCompMakeup", 1],
        ["limiterCeilingDb", "bcLimiter", 0.5], ["feedbackGuard", "bcFeedbackGuard", 1],
        ["jitterMinMs", "bcJitterMin", 10], ["jitterMaxMs", "bcJitterMax", 10]
    ];
    const BC_SOURCES = { None: "bcSrcNone", SoundCard: "bcSrcSoundCard", ComputerSound: "bcSrcComputerSound", WebMic: "bcSrcWebMic", TestTone: "bcSrcTestTone" };
    let bc = null;                 // last /api/broadcast/admin payload
    let bcMeterTimer = null;
    let bcDialTimer = null;
    const bcPendingDials = {};

    function bcPost(body) {
        body.pin = pin;
        return fetch("/api/broadcast/admin", {
            method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
        }).then(r => r.json().then(j => ({ ok: r.ok, j }))).then(({ ok, j }) => {
            if (!ok) { msg("bcMsg", errT(j, "setBadPin")); return null; }
            msg("bcMsg", t("setSaved"), true);
            bc = j;
            renderBroadcast(false);
            return j;
        }).catch(() => { msg("bcMsg", t("netError")); return null; });
    }

    function bcActivePreset() {
        return bc ? bc.presets.find(p => p.id === bc.activePreset) : null;
    }

    function bcPresetName(p) {
        if (p.builtIn) return p.id === "music" ? t("bcPresetMusic") : t("bcPresetSpeech");
        return p.name;
    }

    function loadBroadcast() {
        fetch("/api/broadcast/admin?" + qpin()).then(r => r.json()).then(j => {
            if (j.error) { msg("bcMsg", errT(j, "setBadPin")); return; }
            bc = j;
            renderBroadcast(true);
        }).catch(() => msg("bcMsg", t("netError")));
    }

    function renderBroadcast(full) {
        if (!bc) return;
        const src = $("bcSource");
        if (full || src.options.length !== bc.sources.length) {
            src.innerHTML = bc.sources.map(s => `<option value="${esc(s)}">${esc(t(BC_SOURCES[s] || s))}</option>`).join("");
        }
        src.value = bc.source;
        $("bcDeviceRow").style.display = bc.source === "SoundCard" ? "" : "none";
        $("bcWebMicRow").style.display = bc.source === "WebMic" ? "" : "none";
        $("bcComputerSoundRow").style.display = bc.source === "ComputerSound" ? "" : "none";
        const dev = $("bcDevice");
        const devices = [""].concat(bc.devices);
        if (bc.deviceName && devices.indexOf(bc.deviceName) < 0) devices.push(bc.deviceName);
        dev.innerHTML = devices.map(d => `<option value="${esc(d)}">${esc(d || t("bcDeviceDefault"))}</option>`).join("");
        dev.value = bc.deviceName;
        if (document.activeElement !== $("bcName")) $("bcName").value = bc.name;
        $("bcPreset").innerHTML = bc.presets.map(p => `<option value="${esc(p.id)}">${esc(bcPresetName(p))}</option>`).join("");
        $("bcPreset").value = bc.activePreset;
        const active = bcActivePreset();
        $("bcDeletePreset").style.display = active && !active.builtIn ? "" : "none";
        $("bcResetPreset").style.display = active && active.builtIn ? "" : "none";
        if (full || !$("bcDials").children.length) buildDials();
        if (active) {
            BC_DIALS.forEach(([key]) => {
                const input = $("bcDial_" + key);
                if (input && document.activeElement !== input && !(key in bcPendingDials)) {
                    input.value = active.settings[key];
                    $("bcDialV_" + key).textContent = active.settings[key];
                }
            });
            $("bcRate").value = String(active.settings.outputSampleRate);
        }
        $("bcLink").textContent = t("bcListenLink") + " " + location.origin + "/listen";
        renderBroadcastStatus(bc);
    }

    function renderBroadcastStatus(s) {
        let line;
        if (!bc || bc.source === "None") line = t("bcStatusOff");
        else line = t("bcStatusLive") + " · " + fmt("bcListeners", s.listeners) + " · " + (s.receiving ? t("bcReceiving") : t("bcNoSound"));
        if (s.captureError) line += " · " + fmt("bcCaptureError", s.captureError);
        $("bcStatus").textContent = line;
        $("bcStatus").style.color = !bc || bc.source === "None" ? "#888" : (s.captureError ? "#f44" : (s.receiving ? "#4f4" : "#fa0"));
    }

    function buildDials() {
        const box = $("bcDials");
        box.innerHTML = "";
        BC_DIALS.forEach(([key, labelKey, step]) => {
            const r = bc.ranges[key];
            const label = document.createElement("label");
            label.textContent = t(labelKey);
            label.htmlFor = "bcDial_" + key;
            const row = document.createElement("div");
            row.className = "bc-dial";
            const input = document.createElement("input");
            input.type = "range"; input.id = "bcDial_" + key;
            input.min = r[0]; input.max = r[1]; input.step = step;
            const v = document.createElement("span");
            v.className = "v"; v.id = "bcDialV_" + key;
            input.addEventListener("input", () => {
                v.textContent = input.value;
                bcPendingDials[key] = parseFloat(input.value);
                clearTimeout(bcDialTimer);
                bcDialTimer = setTimeout(() => {
                    const settings = Object.assign({}, bcPendingDials);
                    Object.keys(bcPendingDials).forEach(k => delete bcPendingDials[k]);
                    bcPost({ settings });
                }, 250);
            });
            row.appendChild(input); row.appendChild(v);
            box.appendChild(label); box.appendChild(row);
        });
    }

    function meterWidth(db) { return Math.max(0, Math.min(100, (db + 60) / 60 * 100)) + "%"; }

    function pollMeters() {
        if (!$("bcCard").open || document.visibilityState !== "visible" || !bc || bc.source === "None") return;
        fetch("/api/broadcast/meters?" + qpin(), { cache: "no-store" }).then(r => r.json()).then(m => {
            if (m.error) return;
            $("bcMIn").style.width = meterWidth(m.inputPeakDb);
            $("bcMInV").textContent = m.inputPeakDb <= -119 ? "−∞" : m.inputPeakDb.toFixed(1);
            $("bcMOut").style.width = meterWidth(m.outputPeakDb);
            $("bcMOutV").textContent = m.outputPeakDb <= -119 ? "−∞" : m.outputPeakDb.toFixed(1);
            $("bcMGr").style.width = Math.min(100, m.gainReductionDb / 20 * 100) + "%";
            $("bcMGrV").textContent = m.gainReductionDb.toFixed(1);
            $("bcGuard").textContent = m.feedbackGuardActive ? t("bcGuardActive")
                : (m.feedbackGuardCount > 0 ? fmt("bcGuardFired", m.feedbackGuardCount) : "");
            $("bcGuard").style.color = m.feedbackGuardActive ? "#f44" : "#fa0";
            renderBroadcastStatus(m);
        }).catch(() => { });
    }

    $("bcCard").addEventListener("toggle", () => {
        clearInterval(bcMeterTimer);
        if ($("bcCard").open) {
            loadBroadcast();
            bcMeterTimer = setInterval(pollMeters, 300);
        }
    });
    $("bcSource").addEventListener("change", () => {
        if ($("bcSource").value !== "WebMic") stopWebMic();
        bcPost({ source: $("bcSource").value });
    });
    $("bcDevice").addEventListener("change", () => bcPost({ deviceName: $("bcDevice").value }));
    $("bcName").addEventListener("change", () => bcPost({ name: $("bcName").value }));
    $("bcPreset").addEventListener("change", () => bcPost({ activePreset: $("bcPreset").value }));
    $("bcRate").addEventListener("change", () => bcPost({ settings: { outputSampleRate: parseInt($("bcRate").value, 10) } }));
    $("bcSavePreset").addEventListener("click", () => {
        const name = prompt(t("bcSavePresetPrompt"));
        if (name && name.trim()) bcPost({ savePresetAs: name.trim() });
    });
    $("bcResetPreset").addEventListener("click", () => bcPost({ resetPreset: bc.activePreset }));
    $("bcDeletePreset").addEventListener("click", () => {
        if (confirm(t("bcDeleteConfirm"))) bcPost({ deletePreset: bc.activePreset });
    });

    // Web microphone source: this browser sends its microphone (raw: no echo
    // cancellation / noise suppression / auto gain — the server chain does that).
    let micCtx = null, micStream = null, micWs = null, micWake = null;
    function stopWebMic() {
        if (micWs) { const s = micWs; micWs = null; try { s.close(); } catch (e) { /* closed */ } }
        if (micStream) { micStream.getTracks().forEach(tr => tr.stop()); micStream = null; }
        if (micCtx) { micCtx.close().catch(() => { }); micCtx = null; }
        if (micWake) { micWake.release().catch(() => { }); micWake = null; }
        $("bcWebMicBtn").textContent = t("bcWebMicStart");
    }
    async function startWebMic() {
        try {
            micStream = await navigator.mediaDevices.getUserMedia({
                audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false, channelCount: 1 }
            });
        } catch (e) {
            $("bcWebMicMsg").textContent = t("bcWebMicDenied");
            return;
        }
        try { micCtx = new AudioContext({ sampleRate: 48000 }); } catch (e) { micCtx = new AudioContext(); }
        await micCtx.audioWorklet.addModule("/js/broadcast-mic-worklet.js");
        const node = new AudioWorkletNode(micCtx, "broadcast-mic");
        micCtx.createMediaStreamSource(micStream).connect(node);
        const proto = location.protocol === "https:" ? "wss:" : "ws:";
        const sock = new WebSocket(proto + "//" + location.host + "/ws/broadcast-source?" + qpin());
        sock.binaryType = "arraybuffer";
        micWs = sock;
        node.port.onmessage = e => { if (sock.readyState === 1) sock.send(e.data); };
        sock.onmessage = e => {
            try {
                if (JSON.parse(e.data).type === "replaced") { $("bcWebMicMsg").textContent = t("bcWebMicReplaced"); stopWebMic(); }
            } catch (x) { /* not JSON */ }
        };
        sock.onclose = () => { if (micWs === sock) { stopWebMic(); } };
        $("bcWebMicBtn").textContent = t("bcWebMicStop");
        $("bcWebMicMsg").textContent = t("bcWebMicSending");
        try { if ("wakeLock" in navigator) micWake = await navigator.wakeLock.request("screen"); } catch (e) { /* not allowed */ }
    }
    $("bcWebMicBtn").addEventListener("click", () => {
        if (micWs) { stopWebMic(); $("bcWebMicMsg").textContent = ""; } else startWebMic();
    });

})();
