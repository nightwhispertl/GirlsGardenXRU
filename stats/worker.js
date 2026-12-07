// Online counter for GGX launcher (Cloudflare Worker + Durable Object).
// The launcher POSTs /ping {id, s:"launcher"|"game", v, ed, ch} every 2 min while open or in game,
// and /bye {id} on exit. Someone counts as online for 5 minutes after the last ping.
// Only a random install id is received; nothing is stored on disk except today's peak.

const WINDOW_MS = 5 * 60 * 1000;
const cors = { "access-control-allow-origin": "*", "content-type": "application/json; charset=utf-8", "cache-control": "no-store" };

export default {
  async fetch(req, env) {
    if (req.method === "OPTIONS") return new Response(null, { headers: { ...cors, "access-control-allow-methods": "GET,POST", "access-control-allow-headers": "content-type" } });
    const stub = env.COUNTER.get(env.COUNTER.idFromName("global"));
    return stub.fetch(req);
  },
};

export class Counter {
  constructor(state) {
    this.state = state;
    this.seen = new Map(); // id -> { t, s, ed, ch, v }
  }

  prune(now) {
    for (const [id, x] of this.seen) if (now - x.t > WINDOW_MS) this.seen.delete(id);
  }

  async summary(now) {
    this.prune(now);
    let playing = 0, steam = 0, dev = 0;
    for (const x of this.seen.values()) { if (x.s === "game") playing++; if (x.ed === "steam") steam++; if (x.ch === "dev") dev++; }
    const online = this.seen.size;
    const day = new Date(now).toISOString().slice(0, 10);
    let peak = (await this.state.storage.get("peak")) || { day, n: 0 };
    if (peak.day !== day) peak = { day, n: 0 };
    if (online > peak.n) { peak.n = online; await this.state.storage.put("peak", peak); }
    return { online, playing, steam, dev, peakToday: peak.n };
  }

  async fetch(req) {
    const url = new URL(req.url);
    const now = Date.now();
    if (req.method === "POST" && (url.pathname === "/ping" || url.pathname === "/bye")) {
      let b = {};
      try { b = await req.json(); } catch {}
      const id = typeof b.id === "string" ? b.id.slice(0, 64) : "";
      if (!/^[0-9a-f]{16,64}$/i.test(id)) return new Response('{"error":"bad id"}', { status: 400, headers: cors });
      if (url.pathname === "/bye") this.seen.delete(id);
      else this.seen.set(id, { t: now, s: b.s === "game" ? "game" : "launcher", ed: String(b.ed || "").slice(0, 10), ch: String(b.ch || "").slice(0, 10), v: String(b.v || "").slice(0, 16) });
      const s = await this.summary(now);
      return new Response(JSON.stringify({ online: s.online, playing: s.playing }), { headers: cors });
    }
    if (req.method === "GET" && (url.pathname === "/" || url.pathname === "/stats")) {
      return new Response(JSON.stringify(await this.summary(now)), { headers: cors });
    }
    return new Response('{"error":"not found"}', { status: 404, headers: cors });
  }
}
