/* Audio broadcast end-to-end (AUDIO_BROADCAST_PLAN.md "Testing"), synthetic audio only,
   against a RUNNING server (Lite or desktop) — no person needed:
     - /listen link, /api/broadcast, admin PIN gate
     - web-mic source → sound chain → /ws/listen: sample integrity (1 kHz stays 1 kHz,
       no gaps, sequence continuity) and MEASURED delay (marker bursts)
     - backpressure: a listener that stops reading does not affect another listener
     - isolation: subtitle socket (/ws welcome) and /api/health timing with 10 listeners
     - output rates 16/24/48 kHz (format message + frame size)
     - test-tone source (pull capture starts on demand), feedback guard end to end,
       source Off → phones told the broadcast is off
     node tools/verify-broadcast.js [port=5990] [pin=1234]
   Exit code 0 = all checks pass. */
"use strict";
const net = require("net");
const crypto = require("crypto");

const PORT = parseInt(process.argv[2] || "5990", 10);
const PIN = process.argv[3] || "1234";
const BASE = `http://127.0.0.1:${PORT}`;
const WSBASE = `ws://127.0.0.1:${PORT}`;
let fails = 0;
const sleep = ms => new Promise(r => setTimeout(r, ms));
function check(name, ok, detail) {
    console.log(`${ok ? "PASS" : "FAIL"}  ${name} — ${detail}`);
    if (!ok) fails++;
}
const median = a => { const s = [...a].sort((x, y) => x - y); return s.length ? s[Math.floor(s.length / 2)] : NaN; };

async function admin(body, pin = PIN) {
    const r = await fetch(`${BASE}/api/broadcast/admin`, {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin, ...body })
    });
    return { status: r.status, body: await r.json() };
}

// ── Listener (browser-like WebSocket, Node 22+) ──
// This script listens from the SAME computer that sends the web mic, which the server
// blocks as a feedback loop; the admin override (PIN) lets the test listen anyway.
const LISTEN_URL = `${WSBASE}/ws/listen?allowSameDevice=1&pin=${encodeURIComponent(PIN)}`;
function listener() {
    return new Promise((resolve, reject) => {
        const ws = new WebSocket(LISTEN_URL);
        ws.binaryType = "arraybuffer";
        const L = { ws, frames: [], texts: [], hello: null, onFrame: null };
        ws.onmessage = e => {
            if (typeof e.data === "string") {
                const m = JSON.parse(e.data);
                L.texts.push(m);
                if (m.type === "hello") { L.hello = m; resolve(L); }
                return;
            }
            const dv = new DataView(e.data);
            const f = { t: performance.now(), seq: dv.getUint32(0, true), pcm: new Int16Array(e.data.slice(4)) };
            L.frames.push(f);
            if (L.frames.length > 4000) L.frames.shift();
            if (L.onFrame) L.onFrame(f);
        };
        ws.onerror = () => reject(new Error("listener socket error"));
    });
}

// ── Web-mic source: paced 10 ms PCM16 frames at 48 kHz ──
function source(pin = PIN) {
    return new Promise((resolve, reject) => {
        const ws = new WebSocket(`${WSBASE}/ws/broadcast-source?pin=${encodeURIComponent(pin)}`);
        ws.binaryType = "arraybuffer";
        ws.onopen = () => resolve(ws);
        ws.onerror = () => reject(new Error("rejected"));
    });
}
let phase = 0;
function frameOf(gen) {   // gen(i) → float sample
    const pcm = new Int16Array(480);
    for (let i = 0; i < 480; i++) pcm[i] = Math.max(-32768, Math.min(32767, Math.round(gen(i) * 32767)));
    return pcm.buffer;
}
function sine(hz, db) {
    const a = Math.pow(10, db / 20);
    return () => frameOf(() => a * Math.sin(2 * Math.PI * hz * (phase++) / 48000));
}
const silence = () => frameOf(() => 0);
/* Send `frames` frames from make(), paced on the wall clock (10 ms each). */
async function stream(ws, frames, make, onSent) {
    const t0 = performance.now();
    for (let k = 0; k < frames; k++) {
        const buf = make(k);
        ws.send(buf);
        if (onSent) onSent(k, performance.now());
        const wait = t0 + (k + 1) * 10 - performance.now();
        if (wait > 0) await sleep(wait);
    }
}

// ── A listener that handshakes and then stops reading (TCP backpressure) ──
function stalledListener() {
    return new Promise((resolve, reject) => {
        const sock = net.connect(PORT, "127.0.0.1", () => {
            const key = crypto.randomBytes(16).toString("base64");
            sock.write(`GET /ws/listen?allowSameDevice=1&pin=${encodeURIComponent(PIN)} HTTP/1.1\r\nHost: 127.0.0.1:${PORT}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n` +
                `Sec-WebSocket-Key: ${key}\r\nSec-WebSocket-Version: 13\r\n\r\n`);
        });
        sock.once("data", d => {
            if (!String(d).startsWith("HTTP/1.1 101")) return reject(new Error("no upgrade"));
            sock.pause();          // never read again: the server's send buffer fills up
            resolve(sock);
        });
        sock.on("error", reject);
    });
}

async function wsWelcomeMs() {
    const t0 = performance.now();
    return new Promise(resolve => {
        const ws = new WebSocket(`${WSBASE}/ws`);
        ws.onmessage = e => {
            if (typeof e.data === "string" && e.data.includes("welcome")) { const ms = performance.now() - t0; ws.close(); resolve(ms); }
        };
        ws.onerror = () => resolve(NaN);
    });
}
async function healthMs() {
    const t0 = performance.now();
    await (await fetch(`${BASE}/api/health`)).text();
    return performance.now() - t0;
}
const framePeak = f => { let p = 0; for (const s of f.pcm) p = Math.max(p, Math.abs(s)); return p / 32768; };

/* Marker delay: 400 ms silence then a 100 ms 1 kHz burst; delay = first loud frame
   received − burst sent. Uses the listener's frame timestamps. */
async function measureDelays(src, L, count) {
    const delays = [];
    for (let m = 0; m < count; m++) {
        let sentAt = 0, gotAt = 0;
        L.onFrame = f => { if (sentAt && !gotAt && framePeak(f) > 0.05) gotAt = f.t; };
        await stream(src, 40, silence);
        await stream(src, 10, sine(1000, -12), (k, t) => { if (k === 0) sentAt = t; });
        await sleep(60);
        if (gotAt) delays.push(gotAt - sentAt);
    }
    L.onFrame = null;
    return delays;
}

(async function main() {
    // 0. Start from a known state.
    // Guard off until step 7: the steady test tones below (3 s of 1 kHz) are exactly
    // what the guard's sustained-howl rule mutes.
    let r = await admin({ source: "None", settings: { outputSampleRate: 48000, feedbackGuard: 0 } });
    check("admin POST with the PIN", r.status === 200, `HTTP ${r.status}`);
    r = await admin({ source: "WebMic" }, "wrong-pin");
    check("admin POST with a wrong PIN is refused", r.status === 403, `HTTP ${r.status}`);
    let info = await (await fetch(`${BASE}/api/broadcast`)).json();
    check("source Off → broadcast not available", info.available === false, JSON.stringify(info));
    const red = await fetch(`${BASE}/listen`, { redirect: "manual" });
    check("/listen is a permanent link to the phone page", red.status === 302 && (red.headers.get("location") || "").endsWith("/listen.html"),
        `HTTP ${red.status} → ${red.headers.get("location")}`);
    const page = await fetch(`${BASE}/listen.html`);
    check("/listen.html is served", page.status === 200, `HTTP ${page.status}`);

    // 1. Web-mic source.
    r = await admin({ source: "WebMic" });
    info = await (await fetch(`${BASE}/api/broadcast`)).json();
    check("source WebMic → broadcast available", r.status === 200 && info.available === true, `sampleRate ${info.sampleRate}`);
    let refused = false;
    try { const bad = await source("wrong-pin"); bad.close(); } catch (e) { refused = true; }
    check("web-mic socket with a wrong PIN is refused", refused, refused ? "refused" : "accepted");
    const src = await source();
    // Feedback-loop block: a plain listener on the device that sends the mic is refused.
    const blocked = await new Promise(resolve => {
        const ws = new WebSocket(`${WSBASE}/ws/listen`);
        let got = null;
        ws.onmessage = e => { if (typeof e.data === "string") got = JSON.parse(e.data); };
        ws.onclose = e => resolve({ msg: got, code: e.code });
        ws.onerror = () => { };
        setTimeout(() => { try { ws.close(); } catch (x) { } resolve({ msg: got, code: "timeout" }); }, 3000);
    });
    check("listener on the web-mic device is refused (feedback loop)", blocked.msg && blocked.msg.type === "refused", JSON.stringify(blocked.msg));
    check("refused listener gets a proper close (1000, not 1006 abnormal)", blocked.code === 1000, `close code ${blocked.code}`);
    const A = await listener();
    check("listener gets the hello message", A.hello && A.hello.sampleRate === 48000 && A.hello.available === true, JSON.stringify(A.hello));
    // Delay measurement: a ping is answered with a pong through the listener's queue.
    A.ws.send(JSON.stringify({ type: "ping", t: 12345 }));
    await sleep(300);
    const pong = A.texts.find(m => m.type === "pong");
    check("delay ping is answered (pong through the audio queue)", pong && pong.t === 12345 && typeof pong.queued === "number", JSON.stringify(pong));

    // 2. Sample integrity: 3 s of 1 kHz.
    await stream(src, 30, silence);
    A.frames.length = 0;
    await stream(src, 300, sine(1000, -18));
    await sleep(200);
    const got = A.frames.filter(f => framePeak(f) > 0.01);
    let gaps = 0;
    for (let i = 1; i < A.frames.length; i++) if (A.frames[i].seq !== ((A.frames[i - 1].seq + 1) >>> 0)) gaps++;
    const tail = [].concat(...got.slice(50, 250).map(f => Array.from(f.pcm)));
    let cross = 0;
    for (let i = 1; i < tail.length; i++) if ((tail[i - 1] < 0) !== (tail[i] < 0)) cross++;
    const hz = cross / 2 / (tail.length / 48000);
    check("integrity: frames arrive in sequence", gaps === 0 && A.frames.length >= 300, `${A.frames.length} frames, ${gaps} gap(s)`);
    check("integrity: every frame is 10 ms (480 samples at 48 kHz)", A.frames.every(f => f.pcm.length === 480), `sizes ${[...new Set(A.frames.map(f => f.pcm.length))]}`);
    check("integrity: a 1 kHz tone arrives as 1 kHz", Math.abs(hz - 1000) < 5, `${hz.toFixed(1)} Hz`);

    // 3. Delay (server + loopback; Wi-Fi and the phone add their part on top).
    const delays = await measureDelays(src, A, 20);
    const med = median(delays), max = Math.max(...delays);
    check("delay: marker bursts measured", delays.length === 20, `${delays.length}/20 detected`);
    check("delay: server path well inside the 150 ms target", med < 30 && max < 60,
        `median ${med.toFixed(1)} ms, max ${max.toFixed(1)} ms (source socket → chain → listener socket)`);

    // 4. Backpressure: one listener stops reading for 15 s.
    const stalled = await stalledListener();
    const before = A.frames.length;
    const lateDelays = [];
    const t0 = performance.now();
    while (performance.now() - t0 < 15000) {
        lateDelays.push(...await measureDelays(src, A, 3));
    }
    let gaps2 = 0;
    for (let i = before + 1; i < A.frames.length; i++) if (A.frames[i].seq !== ((A.frames[i - 1].seq + 1) >>> 0)) gaps2++;
    const med2 = median(lateDelays);
    check("backpressure: the reading listener has no gaps while another stalls", gaps2 === 0, `${A.frames.length - before} frames, ${gaps2} gap(s)`);
    check("backpressure: its delay does not grow", med2 < med + 10, `median ${med2.toFixed(1)} ms (was ${med.toFixed(1)} ms)`);
    stalled.destroy();

    // 5. Isolation: subtitle socket + health with 0 vs 10 listeners at 48 kHz.
    const quietWs = [], quietHealth = [];
    for (let i = 0; i < 10; i++) { quietWs.push(await wsWelcomeMs()); quietHealth.push(await healthMs()); }
    const crowd = [];
    for (let i = 0; i < 10; i++) crowd.push(await listener());
    const busyWs = [], busyHealth = [];
    const feeding = stream(src, 600, sine(440, -18));
    for (let i = 0; i < 10; i++) { busyWs.push(await wsWelcomeMs()); busyHealth.push(await healthMs()); await sleep(100); }
    await feeding;
    const crowdOk = crowd.every(c => c.frames.length > 400);
    check("isolation: 10 more listeners all receive audio", crowdOk, crowd.map(c => c.frames.length).join(","));
    check("isolation: subtitle socket (/ws welcome) timing unchanged", median(busyWs) < median(quietWs) + 15,
        `median ${median(quietWs).toFixed(1)} ms idle → ${median(busyWs).toFixed(1)} ms with 11 listeners`);
    check("isolation: /api/health timing unchanged", median(busyHealth) < median(quietHealth) + 15,
        `median ${median(quietHealth).toFixed(1)} ms idle → ${median(busyHealth).toFixed(1)} ms with 11 listeners`);
    crowd.forEach(c => c.ws.close());

    // 6. Output rates.
    for (const rate of [16000, 24000, 48000]) {
        A.texts.length = 0;
        await admin({ settings: { outputSampleRate: rate } });
        await sleep(100);
        A.frames.length = 0;
        await stream(src, 50, sine(1000, -18));
        await sleep(100);
        const fmt = A.texts.find(m => m.type === "format" || m.type === "state");
        const sizes = [...new Set(A.frames.slice(5).map(f => f.pcm.length))];
        check(`output rate ${rate} Hz`, fmt && fmt.sampleRate === rate && sizes.length === 1 && sizes[0] === rate / 100,
            `message ${fmt ? fmt.type + " " + fmt.sampleRate : "none"}, frame sizes ${sizes}`);
    }

    // 7. Feedback guard end to end: a growing pure tone through the web mic.
    await admin({ settings: { feedbackGuard: 5 } });
    const m0 = await (await fetch(`${BASE}/api/broadcast/meters?pin=${PIN}`)).json();
    let k = 0;
    await stream(src, 250, () => frameOf(() => {
        const t = (k++) / 48000, db = Math.min(-6, -40 + 34 * t / 1.5);
        return Math.pow(10, db / 20) * Math.sin(2 * Math.PI * 2500 * t);
    }));
    const m1 = await (await fetch(`${BASE}/api/broadcast/meters?pin=${PIN}`)).json();
    A.frames.length = 0;
    await stream(src, 50, sine(2500, -6));
    await sleep(100);
    const mutedPeak = Math.max(...A.frames.slice(5).map(framePeak));
    check("feedback guard fires end to end and mutes the broadcast", m1.feedbackGuardCount === m0.feedbackGuardCount + 1 && mutedPeak < 0.01,
        `count ${m0.feedbackGuardCount} → ${m1.feedbackGuardCount}, output peak while muted ${mutedPeak.toFixed(4)}`);
    await stream(src, 450, silence);   // let the 3 s mute + 1 s fade-in pass

    // 7b. A loop that already saturated: a STEADY pure tone (not growing) is caught too.
    const s0 = await (await fetch(`${BASE}/api/broadcast/meters?pin=${PIN}`)).json();
    await stream(src, 300, sine(2500, -6));
    const s1 = await (await fetch(`${BASE}/api/broadcast/meters?pin=${PIN}`)).json();
    check("feedback guard fires on a steady (saturated) howl end to end", s1.feedbackGuardCount === s0.feedbackGuardCount + 1,
        `count ${s0.feedbackGuardCount} → ${s1.feedbackGuardCount} after 3 s of a steady 2.5 kHz tone`);
    await stream(src, 450, silence);
    await admin({ settings: { feedbackGuard: 0 } });

    // 8. Test-tone source: pull capture starts because someone listens.
    src.close();
    await admin({ source: "TestTone" });
    A.frames.length = 0;
    await sleep(2500);
    const beeps = A.frames.filter(f => framePeak(f) > 0.05).length;
    check("test tone: capture starts on demand and beeps arrive", beeps > 20, `${beeps} loud frames in 2.5 s (of ${A.frames.length})`);

    // 9. Source Off → phones are told.
    A.texts.length = 0;
    await admin({ source: "None" });
    await sleep(300);
    const off = A.texts.find(m => m.type === "state");
    info = await (await fetch(`${BASE}/api/broadcast`)).json();
    check("source Off → listeners get state available=false", off && off.available === false && info.available === false,
        JSON.stringify(off));
    A.ws.close();

    console.log();
    console.log(fails === 0 ? "ALL PASS" : `${fails} FAILED`);
    process.exit(fails === 0 ? 0 : 1);
})().catch(e => { console.error("ERROR", e); process.exit(2); });
