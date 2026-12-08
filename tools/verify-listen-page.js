/* /listen phone page in headless Edge against a RUNNING server (no person needed):
   a proxy serves the real page with a small driver script injected, the driver
   presses Play, checks that the AudioContext runs and the worklet consumes frames,
   presses Stop and checks for silence at once (fade gain 0, context suspended, no
   more frames consumed), then reports back to the proxy.
   The server's broadcast source is set to the test tone first (admin API).
     node tools/verify-listen-page.js [port=5990] [pin=1234]
   Exit code 0 = all checks pass. */
"use strict";
const http = require("http");
const net = require("net");
const path = require("path");
const fs = require("fs");
const { spawn } = require("child_process");

const PORT = parseInt(process.argv[2] || "5990", 10);
const PIN = process.argv[3] || "1234";
const PROXY_PORT = 5996;
const EDGE = "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const PROFILE = path.join(process.env.TEMP, "et-listen-profile");
let fails = 0;
function check(name, ok, detail) {
    console.log(`${ok ? "PASS" : "FAIL"}  ${name} — ${detail}`);
    if (!ok) fails++;
}

const DRIVER = `<script>
(function(){
  function rep(phase, extra){ fetch('/__report',{method:'POST',body:JSON.stringify(Object.assign({phase:phase},extra||{}))}); }
  function snap(){ var l=window.__listen; return { ctx:l.ctxState, playing:l.playing, connected:l.connected,
    consumed:l.stats.consumed, buffered:l.stats.bufferedMs, target:l.stats.targetMs, underruns:l.stats.underruns,
    gaps:l.gaps, fade:l.fadeGain,
    btn:document.getElementById('playLabel').textContent,
    badgeLive:document.getElementById('liveBadge').classList.contains('live'),
    playerShown:document.getElementById('player').style.display }; }
  window.addEventListener('error',function(e){ rep('jserror',{msg:String(e.message)+' @'+e.lineno}); });
  setTimeout(function(){
    rep('before', snap());
    document.getElementById('playBtn').click();
    setTimeout(function(){
      var a=snap();
      setTimeout(function(){
        var b=snap(); rep('playing',{a:a,b:b});
        document.getElementById('playBtn').click();
        var s0=snap();
        setTimeout(function(){ var s1=snap(); rep('stopped',{s0:s0,s1:s1}); },400);
      },1500);
    },3000);
  },2500);
})();
</script>`;

const reports = [];
const proxy = http.createServer((req, res) => {
    if (req.url === "/__report") {
        let b = ""; req.on("data", c => b += c);
        req.on("end", () => { res.end("ok"); try { reports.push(JSON.parse(b)); } catch (e) { } });
        return;
    }
    const opts = { host: "127.0.0.1", port: PORT, path: req.url, method: req.method,
        headers: { ...req.headers, host: "127.0.0.1:" + PORT } };
    delete opts.headers["accept-encoding"];
    const up = http.request(opts, ur => {
        if (req.url.startsWith("/listen.html")) {
            const body = [];
            ur.on("data", c => body.push(c));
            ur.on("end", () => {
                const html = Buffer.concat(body).toString("utf8").replace("<script src=\"/js/listen.js", DRIVER + "<script src=\"/js/listen.js");
                const h = { ...ur.headers }; delete h["content-length"];
                res.writeHead(ur.statusCode, h); res.end(html);
            });
        } else {
            res.writeHead(ur.statusCode, ur.headers);
            ur.pipe(res);
        }
    });
    req.pipe(up);
});
// WebSocket upgrades (/ws/listen) are piped straight through to the server.
const openSockets = [];
proxy.on("upgrade", (req, sock, head) => {
    const upstream = net.connect(PORT, "127.0.0.1", () => {
        openSockets.push(sock, upstream);
        let raw = `${req.method} ${req.url} HTTP/1.1\r\n`;
        for (let i = 0; i < req.rawHeaders.length; i += 2) {
            const k = req.rawHeaders[i], v = k.toLowerCase() === "host" ? `127.0.0.1:${PORT}` : req.rawHeaders[i + 1];
            raw += `${k}: ${v}\r\n`;
        }
        upstream.write(raw + "\r\n");
        if (head && head.length) upstream.write(head);
        upstream.pipe(sock); sock.pipe(upstream);
    });
    upstream.on("error", () => sock.destroy());
    sock.on("error", () => upstream.destroy());
});

(async function main() {
    const r = await fetch(`http://127.0.0.1:${PORT}/api/broadcast/admin`, {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ pin: PIN, source: "TestTone", settings: { outputSampleRate: 48000 } })
    });
    check("server: source set to the test tone", r.status === 200, `HTTP ${r.status}`);
    await new Promise(res => proxy.listen(PROXY_PORT, "127.0.0.1", res));
    fs.rmSync(PROFILE, { recursive: true, force: true });
    const edge = spawn(EDGE, ["--headless=new", "--disable-gpu", "--no-first-run", "--mute-audio=false",
        "--autoplay-policy=no-user-gesture-required", `--user-data-dir=${PROFILE}`,
        `http://127.0.0.1:${PROXY_PORT}/listen.html`], { stdio: "ignore" });
    const deadline = Date.now() + 20000;
    while (Date.now() < deadline && !reports.some(x => x.phase === "stopped")) await new Promise(res => setTimeout(res, 200));
    edge.kill();
    openSockets.forEach(s => s.destroy());
    proxy.close();

    const errs = reports.filter(x => x.phase === "jserror");
    check("page: no script errors", errs.length === 0, errs.map(e => e.msg).join(" | ") || "none");
    const before = reports.find(x => x.phase === "before");
    check("page: player shown (broadcast available)", before && before.playerShown === "flex", JSON.stringify(before));
    const p = reports.find(x => x.phase === "playing");
    if (!p) { check("page: Play reported", false, "no report within 20 s"); process.exit(1); }
    check("Play: AudioContext running and socket connected", p.b.ctx === "running" && p.b.connected === true,
        `context ${p.b.ctx}, connected ${p.b.connected}, button "${p.b.btn}"`);
    const rate = (p.b.consumed - p.a.consumed) / 1.5;
    check("Play: the worklet consumes frames in real time", rate > 40000 && rate < 56000,
        `${Math.round(rate)} samples/s consumed (48000 expected), buffer ${p.b.buffered} ms, target ${p.b.target} ms`);
    check("Play: fade-in finished, LIVE badge on", p.b.fade > 0.99 && p.b.badgeLive === true, `fade gain ${p.b.fade}, live ${p.b.badgeLive}`);
    check("Play: no gaps and no underruns", p.b.gaps === 0 && p.b.underruns === 0, `gaps ${p.b.gaps}, underruns ${p.b.underruns}`);
    const s = reports.find(x => x.phase === "stopped");
    check("Stop: silent at once (fade gain 0 in the same click)", s && s.s0.fade === 0 && s.s0.playing === false,
        s ? `fade gain ${s.s0.fade} right after the click` : "no report");
    check("Stop: no more frames consumed, context suspended", s && s.s1.consumed === s.s0.consumed && s.s1.ctx === "suspended" && s.s1.connected === false,
        s ? `consumed ${s.s0.consumed} → ${s.s1.consumed}, context ${s.s1.ctx}` : "no report");
    await fetch(`http://127.0.0.1:${PORT}/api/broadcast/admin`, {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin: PIN, source: "None" })
    });
    console.log();
    console.log(fails === 0 ? "ALL PASS" : `${fails} FAILED`);
    // Let the destroyed sockets finish closing first (libuv asserts on an immediate exit).
    setTimeout(() => process.exit(fails === 0 ? 0 : 1), 300);
})().catch(e => { console.error("ERROR", e); process.exit(2); });
