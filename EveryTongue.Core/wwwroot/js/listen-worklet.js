/* listen-worklet.js — AudioWorkletProcessor for the /listen audio broadcast player.
   Receives PCM16 mono frames (10 ms) from the page, keeps them in a ring buffer,
   and plays them through an ADAPTIVE jitter buffer:
     - starts at the server's minimum (e.g. 60 ms), waits until that much is buffered;
     - on an underrun (Wi-Fi gap) it plays silence and grows the target by 20 ms
       (up to the maximum), then refills before playing again;
     - after 10 s with no underrun it shrinks the target by 10 ms (down to the minimum);
     - when it falls far behind (more than the maximum + 200 ms buffered) it skips
       forward to the target: listeners stay live instead of drifting behind.
   Resamples the stream rate (16/24/48 kHz) to the context rate by linear
   interpolation. Posts stats to the page every 250 ms.
   Runs in AudioWorkletGlobalScope (modern JS is fine; the ES5 rule is app.js only). */

class BroadcastPlayer extends AudioWorkletProcessor {
  constructor() {
    super();
    this.rate = 48000;
    this.ring = new Float32Array(48000 * 4);     /* 4 s at 48 kHz */
    this.write = 0;                              /* samples written (absolute) */
    this.read = 0;                               /* fractional read position (absolute) */
    this.minMs = 60;
    this.maxMs = 300;
    this.targetMs = 60;
    this.playing = false;                        /* false = (re)buffering */
    this.underruns = 0;
    this.skips = 0;
    this.consumed = 0;                           /* stream samples played */
    this.stableFrames = 0;                       /* render quanta since the last underrun */
    this.statsCountdown = 0;
    this.port.onmessage = (e) => this.onMessage(e.data);
  }

  onMessage(m) {
    if (m.type === 'frame') {
      const pcm = new Int16Array(m.buf);
      const len = this.ring.length;
      for (let i = 0; i < pcm.length; i++) {
        this.ring[(this.write + i) % len] = pcm[i] / 32768;
      }
      this.write += pcm.length;
      /* Never let the writer lap the reader. */
      if (this.write - this.read > len - 1024) this.read = this.write - this.targetSamples();
    } else if (m.type === 'format') {
      if (m.rate && m.rate !== this.rate) {
        this.rate = m.rate;
        this.flush();
      }
      if (m.minMs) this.minMs = m.minMs;
      if (m.maxMs) this.maxMs = Math.max(m.maxMs, this.minMs);
      this.targetMs = Math.min(Math.max(this.targetMs, this.minMs), this.maxMs);
    } else if (m.type === 'flush') {
      this.flush();
    } else if (m.type === 'live') {
      /* Back to live: drop everything buffered beyond the target. */
      const extra = this.bufferedSamples() - this.targetSamples();
      if (extra > 0) { this.read += extra; this.skips++; }
    }
  }

  flush() {
    this.read = this.write;
    this.playing = false;
  }

  targetSamples() { return Math.round(this.targetMs * this.rate / 1000); }
  bufferedSamples() { return this.write - this.read; }

  process(inputs, outputs) {
    const out = outputs[0];
    const n = out[0].length;
    const step = this.rate / sampleRate;
    const len = this.ring.length;
    const ch0 = out[0];

    if (!this.playing && this.bufferedSamples() >= this.targetSamples()) this.playing = true;
    if (this.playing && this.bufferedSamples() > Math.round((this.maxMs + 200) * this.rate / 1000)) {
      this.read = this.write - this.targetSamples();
      this.skips++;
    }

    for (let i = 0; i < n; i++) {
      if (!this.playing || this.write - this.read < 2) {
        if (this.playing) {
          /* Underrun: silence, grow the target, refill before playing again. */
          this.playing = false;
          this.underruns++;
          this.stableFrames = 0;
          this.targetMs = Math.min(this.maxMs, this.targetMs + 20);
        }
        ch0[i] = 0;
        continue;
      }
      const p = Math.floor(this.read);
      const frac = this.read - p;
      const a = this.ring[p % len], b = this.ring[(p + 1) % len];
      ch0[i] = a + (b - a) * frac;
      this.read += step;
      this.consumed += step;
    }
    for (let c = 1; c < out.length; c++) out[c].set(ch0);

    if (this.playing && ++this.stableFrames > (10 * sampleRate) / n) {
      this.stableFrames = 0;
      this.targetMs = Math.max(this.minMs, this.targetMs - 10);
    }
    if (--this.statsCountdown <= 0) {
      this.statsCountdown = Math.round((0.25 * sampleRate) / n);
      this.port.postMessage({
        bufferedMs: Math.round(this.bufferedSamples() * 1000 / this.rate),
        targetMs: this.targetMs, playing: this.playing,
        underruns: this.underruns, skips: this.skips,
        consumed: Math.round(this.consumed)
      });
    }
    return true;
  }
}

registerProcessor('broadcast-player', BroadcastPlayer);
