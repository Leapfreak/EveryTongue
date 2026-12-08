# Audio broadcast for listeners — plan

Branch: `feature/audio-broadcast` (started 6 Dec 2026 as feature/room-audio). Delete this file when
the feature is complete (convention: the design stays in git history).

## Status (9 Dec 2026)

Built on this branch (not released): phases 1, 2a, 2b, most of 3 and 4.
- Server: `Services/Broadcast/` (`AudioBroadcastService`, `SoundChain`, test-tone source),
  `Server/EndpointRegistration.Broadcast.vb` (`/listen`, `/api/broadcast`, `/ws/listen`,
  `/api/broadcast/admin`, `/api/broadcast/meters`, `/ws/broadcast-source`),
  `AppConfig.AudioBroadcast` (source, device name, phone name, presets), log events 6210–6218.
- Windows head: `Services/Audio/WasapiBroadcastCapture.vb` (WASAPI shared, event-driven, 10 ms,
  any mix format → mono 48 kHz) via `ServerOptions.BroadcastCaptureFactory`.
- Web: `listen.html` + `listen.js` + `listen-worklet.js` (phone page), Audio broadcast card in
  `admin.html` (source, input, name, presets, dials, meters, web microphone via
  `broadcast-mic-worklet.js`), "Listen live" entry in the lobby. Locale keys en/es/ca.
- Sources: sound card (Windows), web microphone (any head, incl. Lite), test tone.
- Help section in `help.en.rtf`; README feature entry.

Measured (all Claude-runnable, synthetic audio):
- `tools/BroadcastChainTest` — 35/35: filter responses, gate, compressor curve, limiter never
  above the ceiling (also the whole chain at +30 dB gain), feedback guard fires on a growing tone
  (1.5 s) and not on speech, music, a held sung note or the test tone (sensitivity 5 and 10),
  decimation, fan-out (slow listener drops only its own frames; server push → send 0.3 ms).
- `tools/verify-broadcast.js` against a running Lite — 24/24: 1 kHz stays 1 kHz with no gaps;
  **server delay median 1.4 ms, max 2.3 ms** (source socket → chain → listener socket);
  a stalled listener does not affect another; subtitle socket and /api/health unchanged with
  11 listeners; 16/24/48 kHz; feedback guard end to end; test tone on demand; source Off.
- `tools/verify-listen-page.js` (headless Edge, real page) — 9/9: Play → context running,
  48 128 samples/s consumed, no underruns, LIVE badge; Stop → silent in the same click.
- `tools/WasapiCaptureTest` — only the "no input" paths: the build PC has no capture input.

Not done / open:
- Field tests (Android + iPhone, wired + Bluetooth hearing aid, clap test, Wi-Fi reach in the
  foyer, children's rooms, corridors; listeners with hearing loss). Needs people.
- Sound-card capture on a real input: run `tools/WasapiCaptureTest` on the church PC.
- Native NDI receive (Phase 3 b): waits for the NDI SDK licence check (owner). NDI Virtual Input
  (step a) works now as a sound-card input.
- Opus / WebRTC: not needed by the measurements so far (server path ~1.5 ms; PCM 48 kHz ≈
  0.77 Mbit/s per listener). Decide after the Wi-Fi field test.
- Optional room-page "Listen" link: not built.
- Intranet buttons to `/listen`: after the release (plan rule).

## Goal

Broadcast live audio (e.g. a service or event) to phones so **deaf and hard-of-hearing** listeners
can listen through **headphones or Bluetooth hearing aids**, amplified and shaped to their hearing.
Target venue has **no hearing loop** — this feature is meant to be its assistive-listening system.

Second audience (owner, 9 Dec 2026): **people who are out of the auditorium but still in Wi-Fi
range** — e.g. a mother or father who has taken a noisy child to another part of the building keeps
listening on their phone. This replaces the "cry room" some churches have, where the audio is routed
to a speaker in that room. So the feature is not only for deaf and hard-of-hearing listeners.
Consequences:
- Reach depends on the venue Wi-Fi: the field test must check the rooms where people go (foyer,
  children's rooms, corridors), not only the auditorium.
- Away from the auditorium the phone speaker is fine (no feedback risk far from the mics) — see
  "Headphones only".
- Being able to listen does NOT mean being in the meeting — see "Presence is not proven".

Requirements (owner decisions, 6 Dec 2026):
- Listeners amplify and shape the sound to their own hearing (headphones / hearing aids).
- Admin dials to tweak the sound quality, to experiment with.
- Source may be the livestream's audio (NDI) as well as a sound card.
- Phone experience like opening a live stream without video.
- Headphones cannot be detected, so a massive Play/Stop button in the middle of the screen.
- No hearing loop planned: this feature covers that need.
- **Standalone feature (like Dictation), NOT tied to rooms or translation — they have different
  timing.**

## Standalone, not a room

An **audio broadcast** is its own thing with its own lifecycle: started/stopped by itself, runs with
or without any conference room, no STT, no translation, no room code touched. (Dictation is a
RoomType; the broadcast is deliberately NOT one — rooms carry STT engine lifecycle, readiness and
caption plumbing the broadcast must never wait on.)

- Server: `AudioBroadcastService` (singleton) — broadcasts (id, name, source, preset, state,
  started-at, listener count), capture + sound chain + fan-out per running broadcast.
- Lobby: a **"Listen"** entry (→ /listen); admin page: broadcast status + dials (no start/stop —
  always on, see "Lifecycle decided").
- **`/listen`** → the one broadcast, always live; waiting page only if the server is unreachable.
- Optional navigation only: the room page may show a "Listen" link to the running broadcast. No
  shared timing, state or code path with rooms.
- Intranet start pages can link straight to `/listen` (a permanent link, like `/join`). Button text
  suggestion: CA **Escolta en directe** / ES **Escucha en directo** / EN **Listen live**, with a hint
  about headphones and volume. Add such buttons only once the broadcast ships.

## Listener (phone) — /listen

YouTube-live style, audio only:
- **Massive Play/Stop toggle in the middle of the screen** (most of the width): green ▶ "Listen" /
  red ■ "Stop" while playing; stop is instant (no fade-out, no confirmation).
- One line above it: "In the auditorium, use headphones or your hearing aids." (Headphones cannot
  be detected — see below. Out of the auditorium the phone speaker is fine.) No tick box.
- **LIVE** badge (red at the live edge), broadcast name, elapsed time.
- Small, below the big button: volume, **"Back to live"** (after a Wi-Fi blip), personal hearing
  controls (Phase 2b).
- Quiet start: 2 s fade-in. Screen kept on (wake lock, as in rooms).
- Languages via the existing locale files (en/es/ca; any added pack).

## Admin — source and sound dials (live, while listening)

**Source**: a sound-card input (WASAPI, 48 kHz) — e.g. the mixer, a dedicated aux bus, or
**NDI Virtual Input** (NDI Tools) carrying the livestream programme mix · later **native NDI**
(audio-only receive) · web mic (a phone as the microphone).

**Sound chain** (server-side, once, before fan-out; input/output meters; admin "monitor" on own device):
1. Input gain
2. High-pass filter (rumble / handling noise; 80–150 Hz)
3. Noise gate (threshold, release)
4. EQ: low shelf · presence (2–4 kHz, speech clarity) · high shelf
5. Compressor (threshold, ratio, attack, release, make-up gain)
6. Limiter (ceiling) — never clips, protects ears
7. **Feedback guard** (sensitivity) — see "Headphones only"
8. Output sample rate 16 / 24 / 48 kHz (quality vs Wi-Fi load); later Opus + bitrate if needed
9. Latency: jitter-buffer min/max on the phones

**Presets**: named ("Sermon — speech", "Worship — music"), one default; the broadcast's preset can be
switched live.

## Architecture

```
 source (sound card @48k │ NDI Virtual Input │ native NDI audio-only │ web mic)
        │
 AudioBroadcastService (.NET) — one capture per running broadcast
        │  sound chain: gain → HPF → gate → EQ → compressor → limiter → feedback guard → resample
        │  fan-out, per-listener bounded queue (drop-oldest)
        ▼
 WS /ws/listen?b=<id>   (own socket; never the subtitle socket)
        │
 phone: /listen — AudioWorklet player, adaptive jitter buffer, personal hearing chain
```

Decisions:
1. **Capture in .NET** (NAudio WASAPI shared mode, 48 kHz). Independent of the live-server/STT,
   which may read the same device at the same time (shared mode allows several readers). Lite/Linux:
   web-mic source only (NAudio is Windows-only).
2. **Own WebSocket**, never the subtitle socket: SubtitleService's single `SendBusy` flag skips
   updates for busy clients, so a 100 frames/s audio stream there would starve captions. One slow
   listener only drops its own frames.
3. **PCM 16-bit first** (48 kHz mono ≈ 0.77 Mbit/s per listener; 20 listeners ≈ 15 Mbit/s — check on
   the church Wi-Fi). Opus (Concentus on the server, WebCodecs on phones) only if Wi-Fi needs it.
4. **NDI in two steps**: (a) no code — NDI Tools' **NDI Virtual Input** turns the livestream's NDI
   source into a Windows audio input; (b) native receive via the NDI runtime in **audio-only
   bandwidth** mode (no video over the network). EveryTongue's NDI code is a placeholder today
   (`AudioStreamService` "TODO: NDI SDK discovery via P/Invoke"); check the NDI SDK licence
   (free, with redistribution/attribution terms) before (b).
5. Capture runs only while a broadcast is running AND (≥1 listener OR admin monitoring) — no idle
   device use.

## Latency target (no hearing loop → main assistive-listening system)

- **≤ 150 ms** mouth-to-ear on good Wi-Fi with wired headphones; ceiling 300 ms.
- Budget: WASAPI event-driven capture 10 ms + chain ~1 ms + 10 ms frames + Wi-Fi 5–30 ms +
  **adaptive jitter buffer from 60 ms** (grows on underruns, shrinks when stable; admin min/max) +
  phone output 20–40 ms.
- Measured in every build (marker end-to-end test) and in the field (clap + two phones).
- Fallback only if measurements demand it: **WebRTC audio** transport (browser-native Opus + jitter
  buffer, ~100 ms) — bigger build (signalling).
- Bluetooth adds 100–200 ms of its own: help text recommends wired headphones for lip-readers.

## Headphones only

Browsers cannot detect headphones (iOS Safari exposes no outputs; Android Chrome lists none on
phones; desktop only after mic permission and never says which one plays; Bluetooth hearing aids
look like any output). Only a native app can read the audio route. So:
1. **Massive central Play/Stop button** — the safety is an instant, obvious stop.
2. **Quiet start** — 2 s fade-in.
3. **Feedback guard (server)** — detect a sustained narrowband tone building up (howl signature) in
   the broadcast → duck/mute the BROADCAST only (PA and livestream untouched) for a few seconds:
   breaks the phone-speaker → mic → broadcast → speaker loop whatever the phones do. Sensitivity
   dial, log event + admin indicator when it fires.
4. Maybe later: acoustic self-check (needs mic permission, fails in noise) or a native app wrapper.
Lower risk with the NDI programme mix as source (pews far from the mics); front rows are the risk.
The risk exists only inside the auditorium: listeners in other rooms (parents with children) can use
the phone speaker.

## Presence is not proven

Anyone in Wi-Fi range can listen — in another room, or outside the building near it. That is wanted
for the broadcast. But it must be recorded for any later feature that needs people to be **in the
meeting** (owner, 9 Dec 2026): e.g. a **voting** feature. People could vote without being in the
auditorium, even from outside the building. If votes must be verified (only members present may
vote), a phone on the Wi-Fi is not proof of presence; the voting design must solve that itself.
Recorded in FUTURE.md ("Voting — presence cannot be assumed") so it survives this file's deletion.

## Phases

### Phase 1 — Broadcast + /listen player (48 kHz, device source)
- `AudioBroadcastService` (always on): source setting (sound-card input; NDI Virtual Input
  selectable), WASAPI capture 48 kHz while ≥1 listener, fan-out with per-listener bounded queues,
  listener count; `GET /api/broadcast` (state: live / listeners), `WS /ws/listen`.
- `/listen` page: massive Play/Stop, LIVE badge, elapsed, volume, back-to-live,
  unreachable-server waiting page, fade-in, wake lock; AudioWorklet player with adaptive jitter buffer.
- Lobby "Listen" entry; admin status line (source, listeners) + source picker.
- Locale keys en/es/ca; audit suite clean; log events (broadcast start/stop, listener join/leave,
  drops per listener rate-limited, capture device errors).
- Field test with hearing-impaired listeners.

### Phase 2a — Admin sound chain + presets
- Chain stages above in .NET (biquads + envelope followers), unit-tested with synthetic signals
  (filter responses, gate/compressor curves, limiter never exceeds ceiling, feedback guard fires on
  a growing tone and NOT on speech/music).
- admin.html "Audio broadcast" panel: live dials, meters, monitor, presets.

### Phase 2b — Personal hearing controls (phone)
- Boost (behind a limiter), clarity (high-shelf) / bass cut, compression, balance or
  same-in-both-ears; remembered per phone; presets.

### Phase 3 — NDI direct, robustness
- Native NDI audio-only receive (after licence check); web-mic source; reconnect without backlog;
  iOS `navigator.audioSession.type = "playback"`; bandwidth limits / Opus if Phase 1 measurements
  require; WebRTC only if latency requires.

### Phase 4 — Polish
- Lite parity, help text, intranet link buttons to `/listen`.

## Testing (Claude-runnable, synthetic audio only)

- **End-to-end tone + marker**: a virtual/synthetic source → chain → `/ws/listen` headless client:
  sample integrity (frequency, no gaps), sequence continuity, **measured delay** per build.
- **Backpressure**: one slow listener does not affect another.
- **Isolation**: subtitle timing unchanged with a broadcast + 10 listeners running.
- **Sound chain**: offline renders of known signals through each stage (see Phase 2a).
- **Phone player**: headless Edge with the real /listen page (render-test.js pattern): Play → audio
  context running → frames consumed; Stop → silence within one frame.
- Field: Android + iPhone, wired headphones + a Bluetooth hearing aid if available; clap test;
  Wi-Fi reach in the rooms where parents go (foyer, children's rooms, corridors).

## Transport decided: live push only (6 Dec 2026)

Owner asked whether the broadcast could be cached as a sound file and served from there (the HLS /
segmented-file model). Answer and decision ("otherwise I think we just go with the best low latency
option (live push)"):
- Segmented files (HLS) = 6–30 s delay (2–4 s low-latency HLS): words heard seconds after the lips
  move, and an echo for anyone with residual hearing — wrong for assistive listening.
- **Live push** (in-memory ring of 10 ms frames, newest frame to each phone, skip forward when a
  phone falls behind) = ~0.1–0.3 s. This is the only transport.
- **No "screen-off" HLS mode, no recording** in the build. Known cost: iPhones must keep the screen
  on (page keeps it on).
- **YouTube subtitles** (the one possible use for a recording): use the existing Transcribe
  "YouTube → Subtitles" mode on the published stream — its timeline matches the YouTube video
  exactly, which a broadcast recording (started at a different moment) would not. A broadcast
  recording stays a possible later extra only (e.g. subtitles before YouTube has processed the
  video).

## Lifecycle decided (owner, 6 Dec 2026)

1. **Source: sound card** ("It comes from a sound card, but it might be able to come from an NDI
   file, which is better?"). Answer given: sound card = lowest delay and fewest failure points; NDI
   adds ~50–200 ms and depends on the livestream PC + network, and only wins if the sound card does
   not carry the right mix. → Default source = the sound-card input; **source is a setting** so NDI
   (Virtual Input, later native) can be tried and the measured delays compared. Suggest a dedicated
   mixer aux (voice + music, balanced for listeners) into that input.
2. **Always on — nobody starts/stops it.** No start/stop UI; the broadcast exists whenever
   EveryTongue runs. Capture still runs only while someone listens (decision 5). Admin dials stay
   admin-PIN protected.
3. **One broadcast.** `/listen` always plays it; no picker.
4. **Not linked to rooms at all — always live** (owner, 9 Dec 2026: "it's just passing through
   the sound the system hears, it's always on"). This replaces the 6 Dec decision to follow the
   Host Control Panel Play/Pause button. The broadcast sends whatever the sound card hears,
   whether or not a conference room is running or paused. No "Paused" state, no room event
   listener.
   Consequence (accepted): the "waiting page" only appears while EveryTongue is not running/
   reachable; the lobby needs no "Audio broadcast" start/stop section — instead a **"Listen" entry**
   to /listen and, for the admin, a status line (live / listeners) + dials.
