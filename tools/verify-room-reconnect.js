/* A connection that names a closed or unknown room must be refused, never put
   on the default (no-room) stream (field report 18 Oct 2026: after the host
   ended a room, a reconnecting guest showed captions from no room at all).
     EVERYTONGUE_CONFIG_DIR=<scratch> dotnet EveryTongue.Lite.dll
     node tools/verify-room-reconnect.js            (optional: PORT=5080)
   Exit code 0 = every check passed. */
const http = require("http");
const PORT = Number(process.env.PORT || 5080);

function req(method, path, body) {
    return new Promise((resolve, reject) => {
        const r = http.request({ host: "localhost", port: PORT, path, method, headers: { "Content-Type": "application/json" } }, res => {
            let d = "";
            res.on("data", c => d += c);
            res.on("end", () => resolve({ status: res.statusCode, body: d }));
        });
        r.on("error", reject);
        if (body) r.write(JSON.stringify(body));
        r.end();
    });
}

/* Opens /ws (with ?room= when given) and collects messages until the server
   closes the socket or `ms` pass. Returns { messages, closedByServer }. */
function listen(room, ms, onOpen) {
    return new Promise(resolve => {
        const ws = new WebSocket(`ws://localhost:${PORT}/ws` + (room ? "?room=" + encodeURIComponent(room) : ""));
        const messages = [];
        let closedByServer = false;
        const timer = setTimeout(() => { try { ws.close() } catch { } resolve({ messages, closedByServer, ws }) }, ms);
        ws.onopen = () => { if (onOpen) onOpen(ws) };
        ws.onmessage = e => { try { messages.push(JSON.parse(e.data)) } catch { messages.push({ raw: String(e.data) }) } };
        ws.onclose = () => { closedByServer = true; clearTimeout(timer); resolve({ messages, closedByServer, ws }) };
    });
}

let failures = 0;
function check(name, ok, detail) {
    console.log((ok ? "PASS " : "FAIL ") + name + (ok ? "" : "  -> " + detail));
    if (!ok) failures++;
}
const types = r => r.messages.map(m => m.type).join(",");

(async () => {
    const hostId = "verify-host-" + Date.now();
    const create = await req("POST", "/api/rooms", { name: "reconnect-test", type: "dictation", hostClientId: hostId });
    const created = create.status === 200 || create.status === 201;
    check("room created", created, create.status + " " + create.body.slice(0, 200));
    if (!created) process.exit(1);
    const roomId = JSON.parse(create.body).id;

    // 1. A guest in the open room hears the close.
    const guest = listen(roomId, 6000, () => setTimeout(() => req("DELETE", "/api/rooms/" + roomId + "?clientId=" + encodeURIComponent(hostId)), 800));
    const g = await guest;
    check("guest in the open room got welcome", g.messages.some(m => m.type === "welcome"), types(g));
    check("guest in the open room got roomClosed", g.messages.some(m => m.type === "roomClosed"), types(g));

    // 2. Reconnecting to the closed room: told it closed, socket closed, no welcome (not joined to no room).
    const re = await listen(roomId, 4000);
    check("reconnect to closed room gets roomClosed", re.messages.length > 0 && re.messages[0].type === "roomClosed", types(re));
    check("reconnect to closed room gets no welcome", !re.messages.some(m => m.type === "welcome"), types(re));
    check("reconnect to closed room is closed by the server", re.closedByServer, "socket stayed open");

    // 3. An unknown room id: roomNotFound, socket closed, no welcome.
    const unk = await listen("zz" + Date.now().toString(36), 4000);
    check("unknown room gets error roomNotFound", unk.messages.some(m => m.type === "error" && m.errorCode === "roomNotFound"), types(unk));
    check("unknown room gets no welcome", !unk.messages.some(m => m.type === "welcome"), types(unk));
    check("unknown room is closed by the server", unk.closedByServer, "socket stayed open");

    // 4. No room at all: the default stream still connects as before.
    const none = await listen("", 2500);
    check("no room still gets welcome (default stream unchanged)", none.messages.some(m => m.type === "welcome"), types(none));
    check("no room is not closed by the server", !none.closedByServer, "server closed it");

    console.log(failures === 0 ? "ALL CHECKS PASSED" : failures + " CHECK(S) FAILED");
    process.exit(failures === 0 ? 0 : 1);
})().catch(e => { console.error(e); process.exit(1) });
