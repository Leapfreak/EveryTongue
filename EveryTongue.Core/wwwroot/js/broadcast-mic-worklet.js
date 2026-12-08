/* broadcast-mic-worklet.js — AudioWorkletProcessor for the audio broadcast's
   web-microphone source (admin page). Converts the browser's capture rate to
   48 kHz mono int16 and posts 480-sample (10 ms) frames — the block the server's
   sound chain processes, so the server only converts bytes to samples.
   Linear interpolation is enough here: the context is normally opened at 48 kHz,
   which makes this a straight copy.
   Runs in AudioWorkletGlobalScope (modern JS is fine; the ES5 rule is app.js only). */

class BroadcastMic extends AudioWorkletProcessor {
  constructor() {
    super();
    this.step = sampleRate / 48000;   /* input samples per output sample */
    this.pos = 0;                     /* fractional read position in this.buf */
    this.buf = new Float32Array(0);
    this.frame = new Int16Array(480);
    this.fill = 0;
  }

  process(inputs) {
    const ch = inputs[0] && inputs[0][0];
    if (!ch || ch.length === 0) return true;
    const merged = new Float32Array(this.buf.length + ch.length);
    merged.set(this.buf);
    merged.set(ch, this.buf.length);
    this.buf = merged;
    while (this.pos + 1 < this.buf.length) {
      const i = Math.floor(this.pos), f = this.pos - i;
      let s = this.buf[i] * (1 - f) + this.buf[i + 1] * f;
      if (s > 1) s = 1; else if (s < -1) s = -1;
      this.frame[this.fill++] = s < 0 ? s * 0x8000 : s * 0x7FFF;
      if (this.fill === 480) {
        const out = this.frame.slice(0);
        this.port.postMessage(out.buffer, [out.buffer]);
        this.fill = 0;
      }
      this.pos += this.step;
    }
    const keep = Math.floor(this.pos);
    this.buf = this.buf.slice(keep);
    this.pos -= keep;
    return true;
  }
}

registerProcessor('broadcast-mic', BroadcastMic);
